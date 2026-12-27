using ES.Engine.Service;
using ES.Proto.Agents;
using ES.Proto.Chat;
using ES.Proto.LLM;
using Fe.LLM.Shared.Interfaces;
using Fe.Proto.Clients;
using Fe.Proto.Config;
using Google.Protobuf;
using System.Reflection;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The image tool's configuration boundary, explicit grant, flat inputs and byte-free result.
    /// Private worker methods are reached by reflection, as the production visibility stays private.
    /// </summary>
    public class EngineImageGenerationTests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(),
            "image-generation-" + Guid.NewGuid().ToString("N"));

        public EngineImageGenerationTests() => Directory.CreateDirectory(_directory);

        public void Dispose()
        {
            try { Directory.Delete(_directory, true); }
            catch { // A fixture that cannot tidy up is not a failed test.
            }
        }

        [Fact]
        public void The_declared_inputs_are_prompt_size_and_n_and_never_a_connection_id()
        {
            Tool tool = AgentWorkerThread.LocalToolBindings(false, false)[EngineImageGeneration.TOOL_NAME].Tool;

            Assert.Equal(
                new[] { EngineImageGeneration.PROMPT_PARAM, EngineImageGeneration.SIZE_PARAM, EngineImageGeneration.COUNT_PARAM },
                tool.Inputs.Pairs.Select(pair => pair.Key).ToArray());
            Assert.DoesNotContain(tool.Inputs.Pairs, pair =>
                pair.Key.IndexOf("connection", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        [Fact]
        public void An_empty_tool_list_does_not_grant_image_generation_but_ticking_it_does()
        {
            Dictionary<string, AgentWorkerThread.ToolBinding> table = AgentWorkerThread.LocalToolBindings(true, true);

            Dictionary<string, AgentWorkerThread.ToolBinding> defaulted = Permit(new Agent(), table);
            Assert.False(defaulted.ContainsKey(EngineImageGeneration.TOOL_NAME));
            Assert.True(defaulted.ContainsKey(AgentWorkerThread.LOAD_SKILL_TOOL)); // ordinary tools retain the default

            Agent granted = new Agent();
            granted.ToolIds.Add(EngineImageGeneration.TOOL_NAME);
            Dictionary<string, AgentWorkerThread.ToolBinding> ticked = Permit(granted, table);

            Assert.True(ticked.ContainsKey(EngineImageGeneration.TOOL_NAME));
            Assert.False(ticked.ContainsKey(AgentWorkerThread.RUN_COMMAND_TOOL));
        }

        [Fact]
        public void No_agent_or_engine_connection_refuses_and_names_both_configuration_places()
        {
            bool resolved = EngineImageGeneration.TryResolveClient(new Agent(), string.Empty, null,
                out ILLMProxyClient client, out string connectionId, out string refusal);

            Assert.False(resolved);
            Assert.Null(client);
            Assert.Null(connectionId);
            Assert.Equal(EngineImageGeneration.NO_CONNECTION_REFUSAL, refusal);
            Assert.Contains("agent's image connection field on the agent page", refusal);
            Assert.Contains("AGENTIMAGEFALLBACK on the Engine page", refusal);
            Assert.Contains("chat connection is never used", refusal);
        }

        [Fact]
        public void The_agent_connection_wins_and_the_engine_setting_is_the_fallback()
        {
            ProxyCatalog catalog = Catalog("proxy-one", "proxy-two");
            FakeProxy one = new FakeProxy();
            FakeProxy two = new FakeProxy();
            one.KnownConnections.Add("agent-connection");
            two.KnownConnections.Add("agent-connection");
            two.KnownConnections.Add("engine-connection");
            int calls = 0;
            Func<LLMConnection, string, ILLMProxyClient> factory = (entry, tag) =>
            {
                calls++;
                return entry.Id == "proxy-one" ? one : two;
            };

            Agent agent = new Agent { ImageProxyConnectionId = "agent-connection" };
            Assert.True(EngineImageGeneration.TryResolveClient(agent, "engine-connection", catalog,
                out ILLMProxyClient client, out string connectionId, out string refusal, factory), refusal);
            Assert.Same(one, client); // the agent's id wins even when both services know it
            Assert.Equal("agent-connection", connectionId);
            Assert.Equal(1, calls);

            agent.ImageProxyConnectionId = string.Empty;
            Assert.True(EngineImageGeneration.TryResolveClient(agent, "engine-connection", catalog,
                out client, out connectionId, out refusal, factory), refusal);
            Assert.Same(two, client); // one does not know the fallback, so resolution continues at runtime
            Assert.Equal("engine-connection", connectionId);
            Assert.Equal(3, calls);
        }

        [Fact]
        public void A_configured_id_missing_from_the_catalogued_proxies_is_refused_by_name()
        {
            FakeProxy proxy = new FakeProxy();
            Func<LLMConnection, string, ILLMProxyClient> factory = (entry, tag) => proxy;

            bool resolved = EngineImageGeneration.TryResolveClient(
                new Agent { ImageProxyConnectionId = "missing-image" }, string.Empty,
                Catalog("proxy-one"), out ILLMProxyClient client, out string connectionId, out string refusal, factory);

            Assert.False(resolved);
            Assert.Null(client);
            Assert.Null(connectionId);
            Assert.Contains("missing-image", refusal);
            Assert.Contains("this engine does not have that connection", refusal);
            Assert.Equal("missing-image", proxy.LastConnectionLookup);
        }

        private ProxyCatalog Catalog(params string[] ids)
        {
            ProxyCatalog catalog = new ProxyCatalog(_directory);

            foreach (string id in ids)
                Assert.True(catalog.TryAdd(new LLMConnection { Id = id, Url = "http://127.0.0.1:1" }, out string error), error);

            return catalog;
        }

        [Theory]
        [InlineData("0")]
        [InlineData("11")]
        [InlineData("1.5")]
        [InlineData("many")]
        public void A_bad_image_count_is_refused_with_the_accepted_range(string value)
        {
            bool parsed = EngineImageGeneration.TryParseInputs(Inputs(("prompt", "a fox"), ("n", value)),
                out string _, out string _, out int _, out string refusal);

            Assert.False(parsed);
            Assert.Contains(value, refusal);
            Assert.Contains("1 to 10", refusal);
        }

        [Theory]
        [InlineData("wide")]
        [InlineData("1024")]
        [InlineData("0x1024")]
        [InlineData("1024x8193")]
        [InlineData("1024*1024")]
        public void A_bad_size_is_refused_with_the_accepted_shape_and_range(string value)
        {
            bool parsed = EngineImageGeneration.TryParseInputs(Inputs(("prompt", "a fox"), ("size", value)),
                out string _, out string _, out int _, out string refusal);

            Assert.False(parsed);
            Assert.Contains(value, refusal);
            Assert.Contains("WIDTHxHEIGHT", refusal);
            Assert.Contains("1 to 8192", refusal);
        }

        [Fact]
        public void The_private_dispatch_uses_the_supplied_image_client_and_returns_no_bytes()
        {
            AgentWorkerThread worker = new AgentWorkerThread(new Agent(), null, null);
            FakeProxy image = new FakeProxy();
            image.Reply.Images.Add(new GeneratedImage
            {
                Data = ByteString.CopyFrom(new byte[] { 1, 2, 3, 4 }),
                Revisedprompt = "a red fox in snow"
            });
            image.Reply.Images.Add(new GeneratedImage { Data = ByteString.CopyFrom(new byte[] { 5, 6 }) });

            object[] arguments = { image, EngineImageGeneration.TOOL_NAME,
                Inputs(("prompt", "a fox"), ("size", "1024x1024"), ("n", "2")),
                CancellationToken.None, null, "image-connection" };
            MethodInfo dispatch = typeof(AgentWorkerThread).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
                .Single(method => method.Name == "ExecuteLocalTool" && method.GetParameters().Length == 6);

            bool ok = (bool)dispatch.Invoke(worker, arguments);
            string output = (string)arguments[4];

            Assert.True(ok, output);
            Assert.Equal("a fox", image.Prompt);
            Assert.Equal("1024x1024", image.Size);
            Assert.Equal(2, image.Count);
            Assert.Equal("image-connection", image.ConnectionId);
            Assert.Contains("Generated 2 image(s), 6 bytes in total.", output);
            Assert.Contains("a red fox in snow", output);
            Assert.DoesNotContain(Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }), output);
        }

        [Fact]
        public void A_provider_failure_is_returned_as_a_refusal()
        {
            FakeProxy image = new FakeProxy();
            image.Reply.Status = new Status { Success = false, Messages = { "provider refused the size" } };

            bool ok = EngineImageGeneration.Run(image, "image-connection", Inputs(("prompt", "a fox")), out string output);

            Assert.False(ok);
            Assert.Equal("Image generation failed: provider refused the size", output);
        }

        private static Dictionary<string, AgentWorkerThread.ToolBinding> Permit(Agent agent,
            Dictionary<string, AgentWorkerThread.ToolBinding> table)
        {
            AgentWorkerThread worker = new AgentWorkerThread(agent, null, null);
            MethodInfo permitted = typeof(AgentWorkerThread).GetMethod("PermittedTools",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(permitted);
            return (Dictionary<string, AgentWorkerThread.ToolBinding>)permitted.Invoke(worker, new object[] { table });
        }

        private static Configuration Inputs(params (string Key, string Value)[] values)
        {
            Configuration configuration = new Configuration();

            foreach ((string key, string value) in values)
                configuration.Pairs.Add(new ConfigPair { Key = key, Value = value });

            return configuration;
        }

        /// <summary>Only GenerateImage is implemented; any chat call would fail this test double loudly.</summary>
        private sealed class FakeProxy : ILLMProxyClient
        {
            public GenerateImageReply Reply { get; } = new GenerateImageReply
            {
                Status = new Status { Success = true }
            };

            public string Prompt { get; private set; }
            public string Size { get; private set; }
            public int Count { get; private set; }
            public string ConnectionId { get; private set; }
            public string LastConnectionLookup { get; private set; }
            public HashSet<string> KnownConnections { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public GenerateImageReply GenerateImage(string prompt, string size, int n, string imageConnectionId)
            {
                Prompt = prompt;
                Size = size;
                Count = n;
                ConnectionId = imageConnectionId;
                return Reply;
            }

            public PingReply Ping() => throw new NotSupportedException();
            public MCPInfo GetMCPInfo(string mcpId) => throw new NotSupportedException();
            public IList<string> GetMCPList() => throw new NotSupportedException();
            public bool AddMCPInfo(string url, string name, IEnumerable<Tool> tools) => throw new NotSupportedException();
            public bool RemoveMCPInfo(string mcpId) => throw new NotSupportedException();
            public bool CallMCP(string mcpId, string mcpToolName, Configuration config, out string output) => throw new NotSupportedException();
            public LLMConnection GetLLMConnection(string connectionId)
            {
                LastConnectionLookup = connectionId;
                return KnownConnections.Contains(connectionId)
                    ? new LLMConnection { Id = connectionId, Url = "http://provider.invalid/v1/images/generations" }
                    : null;
            }
            public bool AddLLMConnection(string url, string model, string apiKey, Configuration config) => throw new NotSupportedException();
            public bool RemoveLLMConnection(string connectionId) => throw new NotSupportedException();
            public IList<string> GetLLMConnectionList() => throw new NotSupportedException();
            public ChatReply Chat(Prompt prompt, string llmConnectionId) => throw new NotSupportedException();
            public ChatReply Chat(ChatHistory primer, string llmConnectionId, Prompt prompt) => throw new NotSupportedException();
        }
    }
}
