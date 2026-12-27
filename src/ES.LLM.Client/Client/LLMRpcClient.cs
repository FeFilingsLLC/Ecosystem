using ES.Proto.Agents;
using ES.Proto.Chat;
using ES.Proto.LLM;
using ES.LLM.Shared;
using Fe.Core;
using Fe.LLM.Shared.Interfaces;
using Fe.Proto.Clients;
using Fe.Proto.Config;
using Grpc.Core;
using Grpc.Net.Client;
using System;
using System.ClientModel.Primitives;
using System.Collections.Generic;
using System.Net;

namespace ES.LLM.Client
{
    public partial class LLMRpcClient : IdentifiableBase, ILLMProxyClient
    {
        #region Members
        string _url = string.Empty;
        private LLMRPC.LLMRPCClient _client;
        ClientId _clientId = new ClientId() { };
        #endregion

        #region Properties
        /// <summary>
        /// Current client instance
        /// </summary>
        private LLMRPC.LLMRPCClient OpenClient
        {
            get
            {
                if (_client == null)
                {
                    string address = _url.Contains("http") ? _url : $"http://{_url}";
                    GrpcChannel rpcChannel = GrpcChannel.ForAddress(address, new GrpcChannelOptions()
                    {
                        MaxReceiveMessageSize = 32 * 1024 * 1024,
                        MaxSendMessageSize = 32 * 1024 * 1024
                    });

                    _client = new LLMRPC.LLMRPCClient(rpcChannel);
                }

                return _client;
            }
        }
        #endregion

        #region Constructor
        public LLMRpcClient(string host, int port)
        {
            _url = $"{host}:{port}";
        }
        public LLMRpcClient(LLMProxyConnection connection)
        {
            _url = connection.Url;
            _clientId.Id = $"LLMRpcClient-{connection.Id}-{connection.Model}";
        }
        #endregion

        #region Methods
        /// <summary>
        /// Ping the server
        /// </summary>
        public PingReply Ping()
        {
            try
            {
                PingRequest request = new PingRequest()
                {
                    Clientid = _clientId,
                };
                return OpenClient.Ping(request);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to ping the LLM server", exc);

                return new PingReply() { Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { exc.Message } } };
            }
        }

        /// <summary>
        /// Meant for quick prompting with no context
        /// </summary>
        public ChatReply Chat(Prompt prompt, string LLMConnectionId)
        {
            try
            {
                ChatRequest request = new ChatRequest()
                {
                    Clientid = _clientId,
                    Connectionid = LLMConnectionId,
                };

                request.ChatInput = new ChatHistory();
                WireFormat.AppendPromptTurn(request.ChatInput, prompt.Text);
                return OpenClient.Chat(request);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to chat with the LLM server", exc);
                return new ChatReply()
                {
                    Status = new Fe.Proto.Clients.Status()
                    {
                        Success = false, Messages = { exc.Message }
                    }
                };
            }
        }

        public ChatReply Chat(ChatHistory primer, string lLMConnectionId, Prompt prompt)
        {
            try
            {
                ChatRequest request = new ChatRequest()
                {
                    Clientid = _clientId,
                    Connectionid = lLMConnectionId,
                    ChatInput = primer.Clone()
                };

                // ⚠️ The prompt joins the turn that is already last when that turn is the user's ask —
                // see AppendPromptTurn. Appending a second `user` message is legal for OpenRouter and
                // fatal for a strict Mistral chat template (HTTP 500, "roles must alternate"), which
                // reads downstream as "the proxy returned no response".
                WireFormat.AppendPromptTurn(request.ChatInput, prompt.Text);

                return OpenClient.Chat(request);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to chat with the LLM server", exc);
                return new ChatReply()
                {
                    Status = new Fe.Proto.Clients.Status()
                    {
                        Success = false,
                        Messages = { exc.Message }
                    }
                };
            }
        }

        /// <summary>
        /// Generate images through the explicitly selected image connection.
        /// </summary>
        public GenerateImageReply GenerateImage(string prompt, string size, int n, string imageConnectionId)
        {
            try
            {
                GenerateImageRequest request = new GenerateImageRequest()
                {
                    Clientid = _clientId,
                    Timestamp = ES.Proto.Utilities.Now(),
                    Connectionid = imageConnectionId,
                    Prompt = prompt ?? string.Empty,
                    Size = size ?? string.Empty,
                    N = n
                };

                return OpenClient.GenerateImage(request);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to generate an image with the LLM server", exc);
                return new GenerateImageReply()
                {
                    Status = new Fe.Proto.Clients.Status()
                    {
                        Success = false,
                        Messages = { exc.Message }
                    }
                };
            }
        }

        /// <summary>
        /// Get MCP info for an id
        /// </summary>
        public MCPInfo GetMCPInfo(string mcpId)
        {
            try
            {
                MCPInfoRequest request = new MCPInfoRequest()
                {
                    Clientid = _clientId,
                    Id = mcpId
                };

                var response = OpenClient.GetMCPInfo(request);

                if (response.Status.Success)
                    return response.Info;

                return null;
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to get MCP info from the LLM server", exc);

                return null;
            }
        }

        public bool AddMCPInfo(string url, string name, IEnumerable<Tool> tools)
        {
            try
            {
                AddMCPInfoRequest request = new AddMCPInfoRequest()
                {
                    Clientid = _clientId,
                    Url = url,
                    Name = name,
                    Tools = { tools }
                };

                var response = OpenClient.AddMCPInfo(request);

                return response.Status.Success;
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to add MCP info to the LLM server", exc);
                return false;
            }
        }

        public bool RemoveMCPInfo(string mcpId)
        {
            try
            {
                RemoveMCPInfoRequest request = new RemoveMCPInfoRequest()
                {
                    Clientid = _clientId,
                    Id = mcpId
                };

                var response = OpenClient.RemoveMCPInfo(request);

                return response.Status.Success;
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to remove MCP info from the LLM server", exc);
                return false;
            }
        }

        /// <summary>
        /// Get list of MCP server ids
        /// </summary>
        public IList<string> GetMCPList()
        {
            try
            {
                MCPListRequest request = new MCPListRequest()
                {
                    Clientid = _clientId,
                };

                var response = OpenClient.GetMCPList(request);

                if (response.Status.Success)
                    return response.Ids;

                return new List<string>();
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to get MCP list from the LLM server", exc);

                return new List<string>();
            }
        }

        public bool CallMCP(string mcpId, string mcpToolName, Configuration config, out string output)
        {
            try
            {
                ToolCallRequest request = new ToolCallRequest()
                {
                    Clientid = _clientId,
                    Inputs = config,
                    Mcpid = mcpId,
                    Toolname = mcpToolName
                };

                var response = OpenClient.ToolCall(request);

                if (response.Status.Success)
                {
                    output = response.Output;
                    return true;
                }
                else
                {
                    output = response.Status.Messages.Count > 0 ? response.Status.Messages[0] : "Unknown error";
                    return false;
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to call MCP on the LLM server", exc);

                output = exc.Message;

                return false;
            }
        }

        /// <summary>
        /// Get VLLM connection info for an id
        /// </summary>
        public LLMConnection GetLLMConnection(string connectionId)
        {
            try
            {
                LLMConnectionRequest request = new LLMConnectionRequest()
                {
                    Clientid = _clientId,
                    Connectionid = connectionId,
                    Timestamp = new Fe.Proto.TimeKeeping.TimeStamp() { Unixtime = (ulong)DateTimeOffset.UtcNow.Ticks }
                };

                var response = OpenClient.GetLLMConnection(request);

                if (response.Status.Success)
                    return response.Connection;

                Logging.Warn("Failed to get LLM connection info from the LLM server. Server responded with: " + 
                    string.Join(", ", response.Status.Messages));

                return null;
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to get LLM connection info from the LLM server", exc);

                return null;
            }
        }

        public bool AddLLMConnection(string url, string model, string apiKey, Configuration config)
        {
            try
            {
                AddLLMConnectionRequest request = new AddLLMConnectionRequest()
                {
                    Clientid = _clientId,
                    Url = url,
                    Model = model,
                    Apikey = apiKey,
                    Config = config
                };

                var response = OpenClient.AddLLMConnection(request);

                return response.Status.Success;
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to add LLM connection to the LLM server", exc);
                return false;
            }
        }

        public bool RemoveLLMConnection(string connectionId)
        {
            try
            {
                RemoveLLMConnectionRequest request = new RemoveLLMConnectionRequest()
                {
                    Clientid = _clientId,
                    Id = connectionId
                };

                var response = OpenClient.RemoveLLMConnection(request);

                return response.Status.Success;
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to remove LLM connection from the LLM server", exc);
                return false;
            }
        }

        /// <summary>
        /// Get list of LLM connection ids
        /// </summary>
        public IList<string> GetLLMConnectionList()
        {
            try
            {
                LLMConnectionListRequest request = new LLMConnectionListRequest()
                {
                    Clientid = _clientId,
                    Timestamp = new Fe.Proto.TimeKeeping.TimeStamp() { Unixtime = (ulong)DateTimeOffset.UtcNow.Ticks }
                };

                var response = OpenClient.GetLLMConnectionList(request);

                if (response.Status.Success)
                    return response.Ids;

                Logging.Warn("Failed to get LLM connection list from the LLM server. Server responded with: " +
                    string.Join(", ", response.Status.Messages));

                return new List<string>();
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to get LLM connection list from the LLM server", exc);
                return new List<string>();
            }
        }
        #endregion
    }
}
