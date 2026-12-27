using Fe.Core;
using Fe.Proto.Config;
using Grpc.Core;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FPC = Fe.Proto.Clients;
using ES.Proto.LLM;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.ClassFactory;
using System.IO;
using ES.Proto.Agents;
using System.Diagnostics;

namespace ES.LLM.RpcWrapper.Service
{
    public partial class LLMProxyImpl : LLMRPC.LLMRPCBase
    {
        #region Constants
        // Cache file names
        const string MCP_CACHE_FILE_NAME = "mcp_cache.cfg";
        const string LLM_CONNECTION_CACHE_FILE_NAME = "llm_connection_cache.cfg";

        // Config file name
        const string LLM_PROXY_CONFIG_FILE_NAME = "llm_proxy_config.cfg";
        #endregion

        #region Members
        private Dictionary<string, string> _serviceConfig = new Dictionary<string, string>();
        private IDictionary<string, MCPInfo> _mcpInfoCache = new Dictionary<string, MCPInfo>();
        private IDictionary<string, LLMConnection> _llmConnectionCache = new Dictionary<string, LLMConnection>();
        #endregion

        #region Properties

        #endregion

        #region Constructor
        public LLMProxyImpl()
        {
            LoadMCPCache();

            LoadLLMCache();

            LoadConfiguration();
        }
        #endregion

        #region Methods

        #region Config Loading
        /// <summary>
        /// What this proxy calls itself. Configured as PROXYNAME in llm_proxy_config.cfg, otherwise the machine's
        /// own name. Deliberately not an address: the address differs per caller, which is exactly why a caller
        /// that has one wants to hear a name.
        /// </summary>
        private string ProxyName()
        {
            const string key = "PROXYNAME";

            try
            {
                string configured;

                if (_serviceConfig.TryGetValue(key, out configured) && !string.IsNullOrWhiteSpace(configured))
                    return configured.Trim();
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to read the {key} configuration value", exc);
            }

            try { return Environment.MachineName; }
            catch (Exception) { return "llmproxy"; }
        }

        /// <summary>
        /// The build a caller is talking to, so "reachable" is not the only thing a ping establishes.
        ///
        /// The entry assembly carries no version of its own (GenerateAssemblyInfo is off and nothing sets one, so
        /// it would say 0.0.0.0 — noise dressed as information). FeCore does carry one, and it is the thing that
        /// changes when the protocol changes, so that is what a caller is told.
        /// </summary>
        private static string ProxyVersion()
        {
            try
            {
                return typeof(FPC.PingReply).Assembly.GetName().Version?.ToString() ?? string.Empty;
            }
            catch (Exception) { return string.Empty; }
        }

        /// <summary>
        /// How long to let one completion run. Defaults to a value that suits a
        /// self-hosted model rather than HttpClient's 100 seconds, which is short
        /// enough to cancel ordinary runs.
        /// </summary>
        private TimeSpan QueryTimeout()
        {
            const string key = "LLMQUERYTIMEOUTSECONDS";

            int seconds = OpenAIClient.DEFAULT_QUERY_TIMEOUT_SECONDS;

            try
            {
                string configured;

                if (_serviceConfig.TryGetValue(key, out configured))
                {
                    int parsed;

                    if (int.TryParse(configured, out parsed) && parsed > 0)
                        seconds = parsed;
                }
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to read the {key} configuration value", exc);
            }

            return TimeSpan.FromSeconds(seconds);
        }

        /// <summary>
        /// How many times one completion is attempted before it is declared failed.
        /// </summary>
        private int QueryAttempts() => Setting("LLMMAXATTEMPTS", OpenAIClient.DEFAULT_ATTEMPTS, 1);

        /// <summary>
        /// How long to wait before a retry, doubled for each attempt after the second.
        /// </summary>
        private int QueryBackoffSeconds() => Setting("LLMQUERYBACKOFFSECONDS", OpenAIClient.DEFAULT_BACKOFF_SECONDS, 0);

        /// <summary>
        /// One integer from the service configuration, or the default when it is absent or nonsense.
        ///
        /// Kept separate from the timeout on purpose: "wait longer" and "try again" are different answers to a
        /// struggling model, and either should be changeable without the other.
        /// </summary>
        private int Setting(string key, int fallback, int minimum)
        {
            try
            {
                string configured;

                if (_serviceConfig.TryGetValue(key, out configured)
                    && int.TryParse(configured, out int parsed)
                    && parsed >= minimum)
                {
                    return parsed;
                }
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to read the {key} configuration value", exc);
            }

            return fallback;
        }

        /// <summary>
        /// Load config from disk
        /// </summary>
        private void LoadConfiguration()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                string configPath = Path.Combine(fs.LocalAppData, LLM_PROXY_CONFIG_FILE_NAME);

                if (!File.Exists(configPath))
                {
                    Logging.Warn($"Configuration file not found at {configPath}. Using default configuration.");

                    SaveDefaultConfiguration();

                    return;
                }

                string json = File.ReadAllText(configPath);

                Configuration config = Configuration.Parser.ParseJson(json);

                foreach (var pair in config.Pairs)
                    _serviceConfig[pair.Key] = pair.Value;

            }
            catch (Exception exc)
            {
                Logging.Error($"Error loading configuration", exc);
            }
        }

        /// <summary>
        /// Save a default configuration file with example data
        /// </summary>
        private void SaveDefaultConfiguration()
        {
            try
            {
                Configuration config = new Configuration();

                config.Pairs.Add(new ConfigPair() { Key = "example_key", Value = "example_value" });

                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                string configPath = Path.Combine(fs.LocalAppData, LLM_PROXY_CONFIG_FILE_NAME);

                File.WriteAllText(configPath, config.ToString());
            }
            catch (Exception exc)
            {
                Logging.Error($"Error saving default configuration", exc);
            }
        }
        #endregion

        #region Cache Loading
        /// <summary>
        /// Load the cached MCP info
        /// </summary>
        private void LoadMCPCache()
        {
            try
            {
                // File system
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                // Path to cache file
                string fullPath = Path.Combine(fs.LocalAppData, MCP_CACHE_FILE_NAME);

                // Check if file exists
                if (!File.Exists(fullPath))
                {
                    Logging.Warn($"MCP cache file not found at {fullPath}");

                    // Save example cache file
                    SaveDefaultMCPCache();

                    return;
                }

                string json = File.ReadAllText(fullPath);

                MCPInfoCache cache = MCPInfoCache.Parser.ParseJson(json);
                foreach (var mcp in cache.Cache)
                    _mcpInfoCache[mcp.Id] = mcp;

            }
            catch (Exception exc)
            {
                // Log the exception
                Logging.Error($"Error loading MCP cache", exc);
            }
        }

        /// <summary>
        /// Load the cached llm connections
        /// </summary>
        private void LoadLLMCache()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                string fullPath = Path.Combine(fs.LocalAppData, LLM_CONNECTION_CACHE_FILE_NAME);

                if (!File.Exists(fullPath))
                {
                    Logging.Warn($"LLM connection cache file not found at {fullPath}");

                    SaveDefaultLLMConnectionCache();

                    return;
                }

                string json = File.ReadAllText(fullPath);

                LLMConnectionList cache = LLMConnectionList.Parser.ParseJson(json);

                foreach (var llm in cache.Cache)
                    _llmConnectionCache[llm.Id] = llm;
            }
            catch (Exception exc)
            {
                // Log the exception
                Logging.Error($"Error loading LLM connection cache", exc);
            }
        }

        /// <summary>
        /// Save a default MCP cache with example data
        /// </summary>
        private void SaveDefaultMCPCache()
        {
            try
            {
                MCPInfoCache cache = new MCPInfoCache();
                Configuration inputs = new Configuration();
                inputs.Pairs.Add(new ConfigPair()
                {
                    Key = "input",
                    Value = "description of input"
                });

                // Example mcp info
                MCPInfo exampleInfo = new MCPInfo
                {
                    Id = "default-mcp",
                    Name = "Default MCP",
                    Url = "http://localhost:5000/mcp"
                };

                // Example tool for the MCP
                Tool exampleTool = new Tool
                {
                    Name = "example_tool",
                    Description = "This is an example tool",
                    Inputs = inputs
                };

                // Add the example tool to the example MCP info
                exampleInfo.Tools.Add(exampleTool);

                // Add the example MCP info to the cache
                cache.Cache.Add(exampleInfo);

                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();
                string fullPath = Path.Combine(fs.LocalAppData, MCP_CACHE_FILE_NAME);
                File.WriteAllText(fullPath, cache.ToString());
            }
            catch (Exception exc)
            {
                Logging.Error($"Error saving default MCP cache", exc);
            }
        }

        private void SaveMCPInfoCache()
        {
            try
            {
                MCPInfoCache cache = new MCPInfoCache();

                foreach (var info in _mcpInfoCache.Values)
                    cache.Cache.Add(info);

                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                string fullPath = Path.Combine(fs.LocalAppData, MCP_CACHE_FILE_NAME);

                File.WriteAllText(fullPath, cache.ToString());
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to save mcp info cache", exc);
            }
        }

        /// <summary>
        /// Save a default LLM connection cache with example data
        /// </summary>
        private void SaveDefaultLLMConnectionCache()
        {
            try
            {
                LLMConnectionList cache = new LLMConnectionList();

                Configuration config = new Configuration();
                config.Pairs.Add(new ConfigPair()
                {
                    Key = "description",
                    Value = "description of the LLM connection configuration"
                });
                cache.Cache.Add(new LLMConnection
                {
                    Id = "default-llm",
                    Config = config,
                    Model = "model name",
                    Url = "http://127.0.0.1:11434/v1"
                });
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();
                string fullPath = Path.Combine(fs.LocalAppData, LLM_CONNECTION_CACHE_FILE_NAME);
                File.WriteAllText(fullPath, cache.ToString());
            }
            catch (Exception exc)
            {
                Logging.Error($"Error saving default LLM connection cache", exc);
            }
        }

        private void SaveLlmConnections()
        {
            try
            {
                LLMConnectionList cache = new LLMConnectionList();

                foreach (var conn in _llmConnectionCache.Values)
                    cache.Cache.Add(conn);

                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                string fullPath = Path.Combine(fs.LocalAppData, LLM_CONNECTION_CACHE_FILE_NAME);

                File.WriteAllText(fullPath, cache.ToString());
            }
            catch (Exception exc)
            {
                Logging.Error($"Error saving LLM connection cache", exc);
            }
        }
        #endregion

        #region Service Implementation

        #region MCP
        /// <summary>
        /// Get mcp info by id
        /// </summary>
        public override async Task<MCPInfoReply> GetMCPInfo(MCPInfoRequest request, ServerCallContext context)
        {
            try
            {
                if (!_mcpInfoCache.ContainsKey(request.Id))
                {
                    return new MCPInfoReply
                    {
                        Status = new FPC.Status() { Messages = { $"MCP ID {request.Id} not found" }, Success = false }
                    };
                }

                MCPInfoReply reply = new MCPInfoReply
                {
                    Status = new FPC.Status() { Success = true },
                    Info = _mcpInfoCache[request.Id]
                };

                return reply;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to get mcp info", exc);

                return new MCPInfoReply
                {
                    Status = new FPC.Status() { Messages = { $"Exception: {exc.Message}" }, Success = false }
                };
            }
        }

        public override async Task<AddMCPInfoReply> AddMCPInfo(AddMCPInfoRequest request, ServerCallContext context)
        {
            
            try
            {
                MCPInfo newInfo = new MCPInfo
                {
                    Id = Guid.NewGuid().ToString(),
                    Name = request.Name,
                    Url = request.Url,
                    Tools = { request.Tools }
                };

                lock (_mcpInfoCache)
                {
                    _mcpInfoCache[newInfo.Id] = newInfo;

                    SaveMCPInfoCache();
                }

                return new AddMCPInfoReply
                {
                    Status = new FPC.Status() { Success = true },
                    Id = newInfo.Id
                };
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to add mcp info", exc);

                return new AddMCPInfoReply
                {
                    Status = new FPC.Status() { Messages = { $"Exception: {exc.Message}" }, Success = false }
                };
            }
        }

        public override async Task<RemoveMCPInfoReply> RemoveMCPInfo(RemoveMCPInfoRequest request, ServerCallContext context)
        {
            try
            {
                // No key found
                if (!_mcpInfoCache.ContainsKey(request.Id))
                {
                    return new RemoveMCPInfoReply
                    {
                        Status = new FPC.Status() { Messages = { $"MCP ID {request.Id} not found" }, Success = false }
                    };
                }

                // Remove from cache and save
                lock(_mcpInfoCache)
                {
                    _mcpInfoCache.Remove(request.Id);

                    SaveMCPInfoCache();
                }

                // Return success
                return new RemoveMCPInfoReply
                {
                    Status = new FPC.Status() { Success = true }
                };
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to remove mcp info", exc);

                return new RemoveMCPInfoReply
                {
                    Status = new FPC.Status() { Messages = { $"Exception: {exc.Message}" }, Success = false }
                };
            }
        }

        /// <summary>
        /// Get id list of all mcp info
        /// </summary>
        public override async Task<MCPListReply> GetMCPList(MCPListRequest request, ServerCallContext context)
        {
            try
            {
                MCPListReply reply = new MCPListReply
                {
                    Status = new FPC.Status() { Success = true }
                };

                lock (_mcpInfoCache)
                    reply.Ids.AddRange(_mcpInfoCache.Keys);

                return reply;
            }
            catch (Exception exc)
            {
                Logging.Error($"Error in GetMCPList", exc);

                return new MCPListReply
                {
                    Status = new FPC.Status() { Messages = { $"Exception: {exc.Message}" }, Success = false }
                };
            }
        }

        public override async Task<ToolCallReply> ToolCall(ToolCallRequest request, ServerCallContext context)
        {
            try
            {
                if (!_mcpInfoCache.ContainsKey(request.Mcpid))
                {
                    return new ToolCallReply
                    {
                        Status = new FPC.Status() { Messages = { $"MCP ID {request.Mcpid} not found" }, Success = false }
                    };
                }

                // Verify the request inputs match the expected inputs for the MCP
                foreach (var tool in _mcpInfoCache[request.Mcpid].Tools)
                {
                    if (tool.Name == request.Toolname)
                    {
                        // Found the tool, now check inputs
                        foreach (var expectedInput in tool.Inputs.Pairs)
                        {
                            bool found = false;
                            foreach (var providedInput in request.Inputs.Pairs)
                            {
                                if (providedInput.Key == expectedInput.Key)
                                {
                                    found = true;
                                    break;
                                }
                            }
                            if (!found)
                            {
                                return new ToolCallReply
                                {
                                    Status = new FPC.Status() { Messages = { $"Missing required input: {expectedInput.Key}" }, Success = false }
                                };
                            }
                        }

                        break;
                    }
                }

                var mcpInfo = _mcpInfoCache[request.Mcpid];
                McpWrapperClient client = new McpWrapperClient(mcpInfo);
                if (!client.Call(request.Toolname, request.Inputs, out string toolCallResponse))
                {
                    return new ToolCallReply
                    {
                        Status = new FPC.Status() { Messages = { $"Failed to call MCP" }, Success = false }
                    };
                }
                ToolCallReply reply = new ToolCallReply
                {
                    Status = new FPC.Status() { Success = true },
                    Mcpid = request.Mcpid,
                    Output = toolCallResponse
                };
                return reply;
            }
            catch (Exception exc)
            {
                Logging.Error($"Error in CallTool", exc);
                return new ToolCallReply
                {
                    Status = new FPC.Status() { Messages = { $"Exception: {exc.Message}" }, Success = false }
                };
            }
        }
        #endregion

        #region Chat
        /// <summary>
        /// Chat with an LLM via connection
        /// </summary>
        public override async Task<ChatReply> Chat(ChatRequest request, ServerCallContext context)
        {
            try
            {
                if (!_llmConnectionCache.ContainsKey(request.Connectionid))
                {
                    return new ChatReply
                    {
                        Status = new FPC.Status() { Messages = { $"Connection ID {request.Connectionid} not found" }, Success = false }
                    };
                }

                var connInfo = _llmConnectionCache[request.Connectionid];

                // ⚠️ The connection's own settings decide how the call is authenticated and shaped. A connection
                // pointed at an Azure host gets its api-key header and api-version from here; one that
                // configures nothing is sent exactly what it was sent before.
                LlmRequestOptions options = LlmRequestOptions.From(connInfo.Url, connInfo);

                // A slow self-hosted model needs a longer deadline than a hosted one; the connection
                // says how long, and the service default is what it falls back to.
                TimeSpan timeout = options.TimeoutSeconds.HasValue
                    ? TimeSpan.FromSeconds(options.TimeoutSeconds.Value)
                    : QueryTimeout();

                int attempts = QueryAttempts();
                int backoffSeconds = QueryBackoffSeconds();

                // Say the EFFECTIVE numbers, and which layer chose the timeout: the connection's override and the
                // service-wide Call behaviour setting can differ, and only the override appeared in the shaped line.
                Logging.Info($"LLM call connection [{request.Connectionid}]: per-attempt timeout={timeout.TotalSeconds:0}s "
                    + $"({(options.TimeoutSeconds.HasValue ? "connection override" : "service default")}), "
                    + $"attempts={attempts}, backoff={backoffSeconds}s");

                OpenAIClient client = new OpenAIClient(connInfo.Url, connInfo.Apikey, options,
                                                       timeout, attempts, backoffSeconds);

                if (!client.SendLLMQuery(request.ChatInput, connInfo.Model, out string llmResponse,
                                         out int promptTokens, out int cachedTokens,
                                         out List<Proto.Chat.ToolCall> toolCalls))
                {
                    return new ChatReply
                    {
                        Status = new FPC.Status() { Messages = { $"Failed to send LLM query" }, Success = false }
                    };
                }

                // Add the reply to the chat history — the words AND any native tool calls. A turn that
                // called a native tool has EMPTY content, so passing only the content is what would make
                // the engine unable to see the call it just made.
                Proto.Chat.ChatMessage assistant = new Proto.Chat.ChatMessage()
                {
                    Role = "assistant",
                    Content = llmResponse
                };

                assistant.ToolCalls.AddRange(toolCalls);

                request.ChatInput.Messages.Add(assistant);

                // Save model name used
                request.ChatInput.Model = connInfo.Model;

                // Ensure the chat input has an id for tracking purposes
                if (string.IsNullOrEmpty(request.ChatInput.Id))
                    request.ChatInput.Id = Guid.NewGuid().ToString();

                ChatReply reply = new ChatReply
                {
                    Status = new FPC.Status() { Success = true },
                    ChatResponse = request.ChatInput,

                    // ⚠️ Passed on so the engine can measure its context against what the model actually
                    // charged it, rather than against a character count that under-reads it by 2-3x.
                    PromptTokens = promptTokens,

                    // And how much of that the server did not have to read. A run that keeps
                    // re-prefilling its own history shows up here as "0 cached" on every step.
                    CachedTokens = cachedTokens
                };

                return reply;
            }
            catch (Exception exc)
            {
                Logging.Error($"Error in Chat", exc);

                return new ChatReply
                {
                    Status = new FPC.Status() { Messages = { $"Exception: {exc.Message}" }, Success = false }
                };
            }
        }
        #endregion

        #region Image generation
        /// <summary>
        /// Generate images through the connection's configured OpenAI-compatible image endpoint.
        /// </summary>
        public override async Task<GenerateImageReply> GenerateImage(GenerateImageRequest request, ServerCallContext context)
        {
            try
            {
                if (!_llmConnectionCache.ContainsKey(request.Connectionid))
                {
                    return new GenerateImageReply
                    {
                        Status = new FPC.Status() { Messages = { $"Connection ID {request.Connectionid} not found" }, Success = false }
                    };
                }

                var connInfo = _llmConnectionCache[request.Connectionid];
                LlmRequestOptions options = LlmRequestOptions.From(connInfo.Url, connInfo);

                // Image generation has its own deliberately slower default. The connection override has
                // exactly the same precedence as Chat; chat's service-wide timeout/attempt settings do not
                // silently turn one image request into several expensive generations.
                TimeSpan timeout = options.TimeoutSeconds.HasValue
                    ? TimeSpan.FromSeconds(options.TimeoutSeconds.Value)
                    : TimeSpan.FromSeconds(ImageClient.DEFAULT_QUERY_TIMEOUT_SECONDS);

                int attempts = ImageClient.DEFAULT_ATTEMPTS;
                int backoffSeconds = ImageClient.DEFAULT_BACKOFF_SECONDS;

                // State the EFFECTIVE numbers and which layer chose the timeout, just as Chat does.
                Logging.Info($"LLM image call connection [{request.Connectionid}]: per-attempt timeout={timeout.TotalSeconds:0}s "
                    + $"({(options.TimeoutSeconds.HasValue ? "connection override" : "image service default")}), "
                    + $"attempts={attempts}, backoff={backoffSeconds}s");

                ImageClient client = new ImageClient(connInfo.Url, connInfo.Apikey, options,
                                                     timeout, attempts, backoffSeconds);

                if (!client.GenerateImage(request.Prompt, connInfo.Model, request.Size, request.N,
                                          out List<GeneratedImage> images, out string failure))
                {
                    return new GenerateImageReply
                    {
                        // Keep the provider/guard's own words: "Failed to generate image" alone would hide
                        // a refused scheme, an exceeded ceiling, or the provider's actionable error body.
                        Status = new FPC.Status() { Messages = { $"Failed to generate image: {failure}" }, Success = false }
                    };
                }

                GenerateImageReply reply = new GenerateImageReply
                {
                    Status = new FPC.Status() { Success = true }
                };

                reply.Images.AddRange(images);
                return reply;
            }
            catch (Exception exc)
            {
                Logging.Error($"Error in GenerateImage", exc);

                return new GenerateImageReply
                {
                    Status = new FPC.Status() { Messages = { $"Exception: {exc.Message}" }, Success = false }
                };
            }
        }
        #endregion

        #region LLM
        /// <summary>
        /// Get connection info for LLM by id
        /// </summary>
        public override async Task<LLMConnectionReply> GetLLMConnection(LLMConnectionRequest request, ServerCallContext context)
        {
            try
            {
                if (!_llmConnectionCache.ContainsKey(request.Connectionid))
                {
                    return new LLMConnectionReply
                    {
                        Status = new FPC.Status() { Messages = { $"Connection ID {request.Connectionid} not found" }, Success = false }
                    };
                }

                LLMConnectionReply reply = new LLMConnectionReply
                {
                    Status = new FPC.Status() { Success = true },
                    Connection = _llmConnectionCache[request.Connectionid]
                };

                return reply;
            }
            catch (Exception exc)
            {
                Logging.Error($"Error in GetLLMConnection", exc);
                return new LLMConnectionReply
                {
                    Status = new FPC.Status() { Messages = { $"Exception: {exc.Message}" }, Success = false }
                };
            }
        }

        public override async Task<AddLLMConnectionReply> AddLLMConnection(AddLLMConnectionRequest request, ServerCallContext context)
        {
            try
            {
                // ⚠️ Card #28: an image connection gets no probe. Its window was never a real question — the
                // derived models list answers with a number that means nothing for a model that emits images
                // — so nothing is asked, and Contextwindow holds only what the console typed (0 when it typed
                // nothing, which already means "not told"). The console's import button reaches the store
                // through this same handler, which is why an imported image model is gated too.
                bool imageConnection = ModelProbeEligibility.Declines(request.Capabilities, request.Url);

                // The model's own API is asked what its window is, so nobody has to remember a number and a
                // model swap cannot leave a stale one behind. 0 means the endpoint did not say, and the manual
                // value (if the console set one) stands.
                long detected = imageConnection ? 0 : ContextWindowProbe.Detect(request.Url, request.Apikey, request.Model);

                LLMConnection newConn = new LLMConnection()
                {
                    Id = Guid.NewGuid().ToString(),
                    Url = request.Url,
                    Apikey = request.Apikey,
                    Model = request.Model,
                    Config = request.Config,

                    // What the caller typed wins; otherwise the endpoint is asked. 0 from both means
                    // "not told", which the engine already understands.
                    Contextwindow = request.Contextwindow > 0 ? request.Contextwindow : (detected > 0 ? (int)detected : 0),

                    // ⚠️ Normalised to a non-null message, so a consumer has ONE rule to read:
                    // `Declared`. Left null when the caller did not set them, a consumer would have
                    // to check both "no message" and "message with Declared=false" for the same
                    // meaning, and the case anyone forgets is the one that reads as "cannot see".
                    Capabilities = request.Capabilities ?? new Capabilities(),
                    Pricing = request.Pricing ?? new Pricing()
                };

                lock (_llmConnectionCache)
                {
                    _llmConnectionCache[newConn.Id] = newConn;

                    SaveLlmConnections();
                }

                return new AddLLMConnectionReply
                {
                    Status = new FPC.Status() { Success = true },
                    Id = newConn.Id
                };
            }
            catch (Exception exc)
            {
                Logging.Error($"Error in AddLLMConnection", exc);

                return new AddLLMConnectionReply
                {
                    Status = new FPC.Status() { Messages = { $"Exception: {exc.Message}" }, Success = false }
                };
            }
        }

        /// <summary>
        /// Change an existing connection in place.
        ///
        /// ⚠️ **An empty `apikey` KEEPS the stored one.** The console cannot render a secret back into
        /// a form, so a blank key field carries no intent — and reading it as "clear the key" would
        /// silently break a working connection the operator was only renaming.
        ///
        /// ⚠️ The capabilities arrive normalised non-null, the same as on add, so a consumer has ONE
        /// rule to read (`Declared`) rather than two: "there is no message" and "there is a message
        /// saying false" must not both be states this record can be in.
        /// </summary>
        /// <summary>
        /// Take only the REQUEST-SHAPING pairs from an edit, leaving the rest of the connection's
        /// configuration alone.
        ///
        /// ⚠️ Replace-instead-of-merge is the trap this avoids: the console's form knows about auth, the
        /// api-version and reasoning_effort, and nothing about a description somebody wrote into the cache
        /// by hand. Assigning `existing.Config = request.Config` would silently delete those every time a
        /// person pressed Save.
        /// </summary>
        static void MergeTransport(LLMConnection connection, Configuration incoming)
        {
            if (connection == null || incoming == null || incoming.Pairs == null || incoming.Pairs.Count == 0)
                return;

            if (connection.Config == null)
                connection.Config = new Configuration();

            foreach (ConfigPair pair in incoming.Pairs)
            {
                if (pair == null || !LlmRequestOptions.IsTransportKey(pair.Key))
                    continue;

                string value = pair.Value ?? string.Empty;

                for (int index = connection.Config.Pairs.Count - 1; index >= 0; index--)
                {
                    if (string.Equals(connection.Config.Pairs[index].Key, pair.Key, StringComparison.OrdinalIgnoreCase))
                        connection.Config.Pairs.RemoveAt(index);
                }

                // An empty value is how the console says "unset this" — a blank api-version must remove the
                // parameter rather than send `api-version=`.
                if (value.Length > 0)
                    connection.Config.Pairs.Add(new ConfigPair() { Key = pair.Key, Value = value });
            }
        }

        public override Task<AddLLMConnectionReply> UpdateLLMConnection(UpdateLLMConnectionRequest request, ServerCallContext context)
        {
            AddLLMConnectionReply reply = new AddLLMConnectionReply() { Status = new FPC.Status() };

            try
            {
                lock (_llmConnectionCache)
                {
                    LLMConnection existing;

                    if (!_llmConnectionCache.TryGetValue(request.Id, out existing))
                    {
                        reply.Status.Success = false;
                        reply.Status.Messages.Add($"Connection ID {request.Id} not found");

                        return Task.FromResult(reply);
                    }

                    existing.Url = request.Url;
                    existing.Model = request.Model;

                    if (!string.IsNullOrWhiteSpace(request.Apikey))
                        existing.Apikey = request.Apikey;

                    existing.Contextwindow = request.Contextwindow;

                    existing.Capabilities = request.Capabilities ?? new Capabilities();
                    existing.Pricing = request.Pricing ?? new Pricing();

                    MergeTransport(existing, request.Config);

                    SaveLlmConnections();
                }

                reply.Id = request.Id;
                reply.Status.Success = true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Error in UpdateLLMConnection", exc);

                reply.Status.Success = false;
                reply.Status.Messages.Add($"Exception: {exc.Message}");
            }

            return Task.FromResult(reply);
        }

        /// <summary>
        /// The service's own settings, for a console to read.
        ///
        /// ⚠️ `Status` and `Config` are built explicitly: a sub-message is not created for you in this
        /// protobuf version, and the catch below would throw again trying to add its message to a null Status.
        /// </summary>
        public override Task<ProxyConfigReply> GetConfig(ProxyConfigRequest request, ServerCallContext context)
        {
            ProxyConfigReply reply = new ProxyConfigReply() { Status = new FPC.Status(), Config = new Configuration() };

            try
            {
                foreach (ConfigPair wanted in request.Config.Pairs)
                {
                    string value;

                    if (_serviceConfig.TryGetValue(wanted.Key, out value))
                        reply.Config.Pairs.Add(new ConfigPair() { Key = wanted.Key, Value = value });
                }

                reply.Status.Success = true;
            }
            catch (Exception exc)
            {
                Logging.Error("Error in GetConfig", exc);

                reply.Status.Success = false;
                reply.Status.Messages.Add($"Exception: {exc.Message}");
            }

            return Task.FromResult(reply);
        }

        /// <summary>
        /// Set the service's settings, and write them down.
        ///
        /// ⚠️ Written to the file as well as remembered: a value that lives only in this process is gone at the
        /// next restart, and a service restarted by a deploy would silently revert a setting the console
        /// reported as saved. When the file cannot be written the reply says so rather than claiming success.
        /// </summary>
        public override Task<ProxyConfigReply> SetConfig(ProxyConfigRequest request, ServerCallContext context)
        {
            ProxyConfigReply reply = new ProxyConfigReply() { Status = new FPC.Status(), Config = new Configuration() };

            if (request.Config == null || request.Config.Pairs.Count == 0)
            {
                reply.Status.Success = false;
                reply.Status.Messages.Add("Nothing to set: the request carried no configuration pairs.");

                return Task.FromResult(reply);
            }

            try
            {
                lock (_serviceConfig)
                {
                    foreach (ConfigPair pair in request.Config.Pairs)
                        _serviceConfig[pair.Key] = pair.Value;
                }

                if (!SaveServiceConfiguration(out string writeError))
                {
                    reply.Status.Success = false;
                    reply.Status.Messages.Add(
                        $"Set, but only for this process: the configuration file could not be written "
                        + $"({writeError}). It will be lost when the service restarts.");

                    return Task.FromResult(reply);
                }

                reply.Status.Success = true;
            }
            catch (Exception exc)
            {
                Logging.Error("Error in SetConfig", exc);

                reply.Status.Success = false;
                reply.Status.Messages.Add($"Exception: {exc.Message}");
            }

            return Task.FromResult(reply);
        }

        /// <summary>
        /// Write the service configuration back to its own file, beside it and moved over it, so a crash
        /// part-way cannot leave a half-written configuration for the next start to read.
        /// </summary>
        private bool SaveServiceConfiguration(out string error)
        {
            error = null;

            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();
                string path = Path.Combine(fs.LocalAppData, LLM_PROXY_CONFIG_FILE_NAME);

                Configuration config = new Configuration();

                lock (_serviceConfig)
                {
                    foreach (KeyValuePair<string, string> pair in _serviceConfig)
                        config.Pairs.Add(new ConfigPair() { Key = pair.Key, Value = pair.Value });
                }

                string staging = path + ".tmp";

                File.WriteAllText(staging, config.ToString());

                if (File.Exists(path))
                    File.Delete(path);

                File.Move(staging, path);

                return true;
            }
            catch (Exception exc)
            {
                error = exc.Message;

                Logging.Error("Failed to write the LLM proxy configuration file", exc);

                return false;
            }
        }

        /// <summary>
        /// Ask the model's endpoint for its context window again, and store the answer.
        ///
        /// Its own RPC rather than something done quietly on every use: it costs a network call to the model's
        /// endpoint, so a console can offer it as a button. Nothing else about the connection is touched, so a
        /// refresh cannot disturb one that is in use.
        /// </summary>
        public override Task<LLMConnectionReply> RefreshContextWindow(LLMConnectionRequest request, ServerCallContext context)
        {
            try
            {
                if (!_llmConnectionCache.ContainsKey(request.Connectionid))
                {
                    return Task.FromResult(new LLMConnectionReply
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"Connection ID {request.Connectionid} not found" }
                        }
                    });
                }

                LLMConnection connection = _llmConnectionCache[request.Connectionid];

                // ⚠️ Card #28: refuse BEFORE asking. The probe derives sibling URLs from this address, reads
                // whatever catalogue answers and SUCCEEDS with a context window for an image model — a
                // successful lie the engine would then measure every run against. Nothing is stored, and the
                // connection comes back attached so the console can refresh what it shows.
                if (ModelProbeEligibility.Declines(connection.Capabilities, connection.Url))
                {
                    return Task.FromResult(new LLMConnectionReply
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { ModelProbeEligibility.NotApplicable("A context window") }
                        },
                        Connection = connection
                    });
                }

                long detected = ContextWindowProbe.Detect(connection.Url, connection.Apikey, connection.Model);

                if (detected <= 0)
                {
                    // Said plainly, and nothing changed: the endpoint did not report one, so whatever is stored
                    // stays stored.
                    return Task.FromResult(new LLMConnectionReply
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"The model's endpoint did not report a context window for [{connection.Model}]." }
                        },
                        Connection = connection
                    });
                }

                connection.Contextwindow = (int)detected;

                lock (_llmConnectionCache)
                    SaveLlmConnections();

                return Task.FromResult(new LLMConnectionReply
                {
                    Status = new FPC.Status()
                    {
                        Success = true,
                        Messages = { $"{connection.Model}: {detected} tokens" }
                    },
                    Connection = connection
                });
            }
            catch (Exception exc)
            {
                Logging.Error("Error in RefreshContextWindow", exc);

                return Task.FromResult(new LLMConnectionReply
                {
                    Status = new FPC.Status() { Messages = { $"Exception: {exc.Message}" }, Success = false }
                });
            }
        }

        public override Task<RemoveLLMConnectionReply> RemoveLLMConnection(RemoveLLMConnectionRequest request, ServerCallContext context)
        {
            try
            {
                if (!_llmConnectionCache.ContainsKey(request.Id))
                {
                    return Task.FromResult(new RemoveLLMConnectionReply
                    {
                        Status = new FPC.Status() { Messages = { $"Connection ID {request.Id} not found" }, Success = false }
                    });
                }

                lock (_llmConnectionCache)
                {
                    _llmConnectionCache.Remove(request.Id);

                    SaveLlmConnections();
                }

                return Task.FromResult(new RemoveLLMConnectionReply
                {
                    Status = new FPC.Status() { Success = true }
                });
            }
            catch (Exception exc)
            {
                Logging.Error($"Error in RemoveLLMConnection", exc);
             
                return Task.FromResult(new RemoveLLMConnectionReply
                {
                    Status = new FPC.Status() { Messages = { $"Exception: {exc.Message}" }, Success = false }
                });
            }
        }
    
        /// <summary>
        /// Get a list of ids for all LLM connections in the cache
        /// </summary>
        public override async Task<LLMConnectionListReply> GetLLMConnectionList(LLMConnectionListRequest request, ServerCallContext context)
        {
            try
            {
                LLMConnectionListReply reply = new LLMConnectionListReply
                {
                    Status = new FPC.Status() { Success = true }
                };

                lock (_llmConnectionCache)
                    reply.Ids.AddRange(_llmConnectionCache.Keys);

                return reply;
            }
            catch (Exception exc)
            {
                Logging.Error($"Error in GetLLMConnectionList", exc);

                return new LLMConnectionListReply
                {
                    Status = new FPC.Status() { Messages = { $"Exception: {exc.Message}" }, Success = false }
                };
            }
        }
        #endregion

        #region Connection
        /// <summary>
        /// The models a provider offers, so a console can import a batch in one go instead of a
        /// person typing one connection per model.
        ///
        /// The list is whatever the endpoint published — see RemoteModelProbe for what each kind of
        /// provider does and does not say. An endpoint that offers no list is an ordinary answer,
        /// not an error, so the message names every address that was tried.
        /// </summary>
        public override Task<RemoteModelsReply> ListRemoteModels(RemoteModelsRequest request, ServerCallContext context)
        {
            RemoteModelsReply reply = new RemoteModelsReply() { Status = new FPC.Status() };

            try
            {
                // ⚠️ Card #28: an image endpoint declines the listing before any HTTP happens. There is NO
                // connection record on this path — RemoteModelsRequest carries url + apikey only — so the
                // decision is taken from the URL alone (ModelProbeEligibility.IsImageEndpoint): the only
                // signal available, and weaker evidence than a capability record. A console that normalises
                // the pasted address into a chat URL first hides that form from us entirely; closing that gap
                // needs a field on the request, which is reported on card #28 rather than added here.
                if (ModelProbeEligibility.Declines(null, request.Url))
                {
                    reply.Status.Success = false;
                    reply.Status.Messages.Add(ModelProbeEligibility.NotApplicable("The provider's model list"));

                    return Task.FromResult(reply);
                }

                string source;
                string error;

                List<RemoteModel> models = RemoteModelProbe.List(request.Url, request.Apikey, out source, out error);

                if (models.Count == 0)
                {
                    reply.Status.Success = false;
                    reply.Status.Messages.Add(error ?? "That endpoint published no model list");

                    return Task.FromResult(reply);
                }

                reply.Models.AddRange(models);
                reply.Source = source;
                reply.Status.Success = true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Error in ListRemoteModels", exc);

                reply.Status.Success = false;
                reply.Status.Messages.Add($"Exception: {exc.Message}");
            }

            return Task.FromResult(reply);
        }

        public override async Task<FPC.PingReply> Ping(FPC.PingRequest request, ServerCallContext context)
        {
            FPC.PingReply reply = new FPC.PingReply
            {
                Status = new FPC.Status() { Success = true },

                // A caller holding only an address cannot tell which proxy answered — the same proxy is
                // 127.0.0.1 to the console and a LAN address to the knowledge base. Name it, so a picker can
                // prove it picked the right one, and version it, so "reachable" is not the only thing known.
                Name = ProxyName(),
                Version = ProxyVersion()
            };

            context.ResponseTrailers.Add("x-ping", "pong");

            return reply;
        }
        #endregion

        #endregion

        #endregion
    }
}
