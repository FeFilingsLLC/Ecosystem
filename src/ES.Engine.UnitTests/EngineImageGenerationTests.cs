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
    /// The image tool's configuration boundary, explicit grant, flat inputs and byte-free file result.
    /// Private worker methods are reached by reflection, as the production visibility stays private.
    /// </summary>
    [Collection("engine")] // TERMINALROOTS is process-wide; never mutate it beside another test class.
    public class EngineImageGenerationTests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(),
            "image-generation-" + Guid.NewGuid().ToString("N"));
        private readonly string _imagesDirectory;

        // A minimal, valid 1x1 RGBA PNG, hand-written so the tests need no fixture file.
        private static readonly byte[] PngBytes =
        {
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D,
            0x49, 0x48, 0x44, 0x52, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4, 0x89, 0x00, 0x00, 0x00,
            0x0B, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0x60, 0x00, 0x02, 0x00,
            0x00, 0x05, 0x00, 0x01, 0x7A, 0x5E, 0xAB, 0x3F, 0x00, 0x00, 0x00, 0x00,
            0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82
        };

        // JPEG SOI, a minimal APP0 marker, then EOI: enough real structure to sniff as JPEG.
        private static readonly byte[] JpegBytes =
        {
            0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01,
            0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0xFF, 0xD9
        };

        public EngineImageGenerationTests()
        {
            Directory.CreateDirectory(_directory);
            _imagesDirectory = Path.Combine(_directory, EngineImageGeneration.GENERATED_IMAGES_DIR);
        }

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

        [Fact]
        public void A_direct_call_with_a_blank_connection_uses_the_engine_fallback_and_writes_the_collection()
        {
            ProxyCatalog catalog = Catalog("proxy-one");
            FakeProxy image = ReplyWith(PngBytes);
            image.KnownConnections.Add("engine-connection");
            Func<LLMConnection, string, ILLMProxyClient> factory = (entry, tag) => image;

            WithTerminalRoots(_directory, () =>
            {
                EngineImageGeneration.DirectImageResult result = EngineImageGeneration.RunDirect(
                    string.Empty, "engine-connection", Inputs(("prompt", "a fox")), catalog,
                    clientFactory: factory);

                Assert.True(result.Run.Success, result.Run.Output);
                Assert.Equal("engine-connection", result.ConnectionId);
                Assert.Equal("engine-connection", result.FallbackConnectionId);
                Assert.Equal("engine-connection", image.ConnectionId);

                string path = Assert.Single(Directory.GetFiles(_imagesDirectory));
                Assert.Equal(_imagesDirectory, Path.GetDirectoryName(path));
                Assert.Matches(@"^generated-[0-9]{8}-[0-9]{6}-1\.png$", Path.GetFileName(path));
                Assert.Equal(PngBytes, File.ReadAllBytes(path));

                EngineImageGeneration.ImageFileResult metadata = Assert.Single(result.Run.ProducedImages);
                Assert.Equal(path, metadata.Path);
                Assert.Equal("image/png", metadata.Mime);
                Assert.Equal(PngBytes.Length, metadata.Bytes);
                Assert.DoesNotContain(Convert.ToBase64String(PngBytes), result.Run.Output);
            });
        }

        [Theory]
        [InlineData("wide", "", "Invalid size 'wide'. Use WIDTHxHEIGHT")]
        [InlineData("", "0", "Invalid n '0'. Use a whole number from 1 to 10")]
        [InlineData("", "11", "Invalid n '11'. Use a whole number from 1 to 10")]
        public void A_direct_call_uses_the_existing_size_and_count_refusals(string size, string count,
            string expected)
        {
            EngineImageGeneration.DirectImageResult result = EngineImageGeneration.RunDirect(
                "not-configured", string.Empty,
                Inputs(("prompt", "a fox"), ("size", size), ("n", count)), null,
                clientFactory: (entry, tag) => throw new InvalidOperationException("validation must happen before resolution"));

            Assert.False(result.Run.Success);
            Assert.StartsWith(expected, result.Run.Output);
            Assert.Empty(result.Run.ProducedImages);
        }

        [Fact]
        public void A_direct_call_refuses_an_unknown_explicit_connection_by_name()
        {
            FakeProxy image = new FakeProxy();
            EngineImageGeneration.DirectImageResult result = EngineImageGeneration.RunDirect(
                "missing-image", "engine-connection", Inputs(("prompt", "a fox")), Catalog("proxy-one"),
                clientFactory: (entry, tag) => image);

            Assert.False(result.Run.Success);
            Assert.Contains("missing-image", result.Run.Output);
            Assert.Contains("this engine does not have that connection", result.Run.Output);
            Assert.Null(image.Prompt);
            Assert.Empty(result.Run.ProducedImages);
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
                Data = ByteString.CopyFrom(PngBytes),
                Revisedprompt = "a red fox in snow"
            });
            image.Reply.Images.Add(new GeneratedImage { Data = ByteString.CopyFrom(JpegBytes) });

            // Card #31 added a seventh parameter — `producedPaths`, an out list of what the call WROTE so the run
            // loop can show the agent its picture without re-parsing this text. The reflection below pins that
            // shape rather than guessing it.
            object[] arguments = { image, EngineImageGeneration.TOOL_NAME,
                Inputs(("prompt", "a fox"), ("size", "1024x1024"), ("n", "2")),
                CancellationToken.None, null, null, "image-connection" };
            MethodInfo dispatch = typeof(AgentWorkerThread).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
                .Single(method => method.Name == "ExecuteLocalTool" && method.GetParameters().Length == 7);

            // Exercise the unchanged production dispatch, with its fixed root redirected to this temp fixture.
            WithTerminalRoots(_directory, () =>
            {
                bool ok = (bool)dispatch.Invoke(worker, arguments);
                string output = (string)arguments[4];

                Assert.True(ok, output);
                Assert.Equal("a fox", image.Prompt);
                Assert.Equal("1024x1024", image.Size);
                Assert.Equal(2, image.Count);
                Assert.Equal("image-connection", image.ConnectionId);

                // Real image bytes pin the IMAGE client and path result, not the old arbitrary-byte summary.
                string[] files = Directory.GetFiles(_imagesDirectory);
                Assert.Equal(2, files.Length);
                Assert.All(files, path => Assert.Contains(path, output));
                Assert.Contains("Image 1 revised prompt: a red fox in snow", output);
                Assert.DoesNotContain(Convert.ToBase64String(PngBytes), output);
                Assert.DoesNotContain(Convert.ToBase64String(JpegBytes), output);

                // And the SAME two files come back structurally, not only as prose: that is what card #31 attaches.
                List<string> produced = arguments[5] as List<string>;

                Assert.NotNull(produced);
                Assert.Equal(2, produced.Count);
                Assert.All(produced, path => Assert.Contains(path, files));
            });
        }

        [Fact]
        public void A_png_is_created_byte_for_byte_and_the_missing_directory_is_created()
        {
            FakeProxy image = ReplyWith(PngBytes);
            DateTime timestamp = new DateTime(2026, 12, 27, 4, 15, 30, DateTimeKind.Utc);

            // Without this, a resize or re-encode could silently change an artefact somebody paid for.
            Assert.False(Directory.Exists(_imagesDirectory));
            EngineImageGeneration.ImageRunResult produced = EngineImageGeneration.RunResult(
                image, "image-connection", Inputs(("prompt", "a fox")), _imagesDirectory);
            string output = produced.Output;

            Assert.True(produced.Success, output);

            string path = Assert.Single(Directory.GetFiles(_imagesDirectory));
            Assert.Equal(_imagesDirectory, Path.GetDirectoryName(path));
            Assert.Equal(PngBytes, File.ReadAllBytes(path));
            Assert.EndsWith(".png", path);
            Assert.Contains(path, output);
            Assert.Contains($"(image/png, {PngBytes.Length} bytes)", output);
            Assert.DoesNotContain(Convert.ToBase64String(PngBytes), output);

            // Use the writer's clock seam to pin the sortable, timestamp-first name as well.
            string otherDirectory = Path.Combine(_directory, "named");
            EngineImageGeneration.ImageRunResult named = EngineImageGeneration.WriteImages(image.Reply, otherDirectory, timestamp);

            Assert.True(named.Success, named.Output);
            Assert.Equal(Path.Combine(otherDirectory, "generated-20261227-041530-1.png"),
                Assert.Single(Directory.GetFiles(otherDirectory)));
        }

        [Fact]
        public void The_extension_comes_from_the_sniffed_jpeg_bytes()
        {
            FakeProxy image = ReplyWith(JpegBytes);

            // Without this, trusting a caller-chosen extension could name a JPEG as a PNG.
            EngineImageGeneration.ImageRunResult produced = EngineImageGeneration.RunResult(
                image, "image-connection", Inputs(("prompt", "a fox")), _imagesDirectory);
            string output = produced.Output;

            Assert.True(produced.Success, output);

            string path = Assert.Single(Directory.GetFiles(_imagesDirectory, "*.jpg"));
            Assert.Empty(Directory.GetFiles(_imagesDirectory, "*.png"));
            Assert.Equal(JpegBytes, File.ReadAllBytes(path));
            Assert.Contains($"{path} (image/jpeg, {JpegBytes.Length} bytes)", output);
        }

        [Theory]
        [InlineData(new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x37 }, "application/pdf")]
        [InlineData(new byte[] { 0x68, 0x65, 0x6C, 0x6C, 0x6F }, "unknown mime")]
        public void Non_image_bytes_are_refused_by_their_sniffed_type_and_write_nothing(
            byte[] bytes, string expectedMime)
        {
            FakeProxy image = ReplyWith(bytes);

            // Without this, a provider error payload could become a dishonestly named image file.
            EngineImageGeneration.ImageRunResult refused = EngineImageGeneration.RunResult(
                image, "image-connection", Inputs(("prompt", "a fox")), _imagesDirectory);
            string output = refused.Output;

            Assert.False(refused.Success);

            Assert.Contains("Image 1", output);
            Assert.Contains(expectedMime, output);
            Assert.Contains("no file was written", output);
            Assert.True(Directory.Exists(_imagesDirectory));
            Assert.Empty(Directory.GetFiles(_imagesDirectory));
        }

        [Fact]
        public void Two_images_produce_two_distinct_files_and_both_paths_are_returned()
        {
            FakeProxy image = ReplyWith(PngBytes, JpegBytes);

            // Without this, a multi-image response could overwrite one path or report only the first image.
            EngineImageGeneration.ImageRunResult pair = EngineImageGeneration.RunResult(
                image, "image-connection", Inputs(("prompt", "a fox"), ("n", "2")), _imagesDirectory);
            string output = pair.Output;

            Assert.True(pair.Success, output);

            string[] files = Directory.GetFiles(_imagesDirectory);
            Assert.Equal(2, files.Length);
            Assert.Equal(2, files.Distinct().Count());
            Assert.All(files, path => Assert.Contains(path, output));
            Assert.Contains("Image 1:", output);
            Assert.Contains("Image 2:", output);
        }

        [Fact]
        public void A_directory_outside_the_roots_is_refused_and_nothing_is_created()
        {
            const string outside = "/etc/generated-images";
            FakeProxy image = ReplyWith(PngBytes);

            // Without this, injection for tests could become a back door around the shared root policy.
            Assert.False(EngineImageGeneration.ResolveDirectory(outside, out string _, out string error));
            Assert.Contains("outside", error);
            EngineImageGeneration.ImageRunResult outsideRun = EngineImageGeneration.RunResult(
                image, "image-connection", Inputs(("prompt", "a fox")), outside);
            string output = outsideRun.Output;

            Assert.False(outsideRun.Success);
            Assert.Contains("outside", output);
            Assert.Null(image.Prompt); // a refused destination must not spend a provider generation
            Assert.False(Directory.Exists(outside));
            Assert.Empty(Directory.GetFiles(_directory));
        }

        [Fact]
        public void A_same_second_collision_gets_a_new_name_and_never_overwrites_the_first_image()
        {
            DateTime timestamp = new DateTime(2026, 12, 27, 4, 15, 30, DateTimeKind.Utc);
            FakeProxy first = ReplyWith(PngBytes);

            // Without this, two paid-for images generated in one second could silently lose the first file.
            EngineImageGeneration.ImageRunResult writtenFirst = EngineImageGeneration.WriteImages(
                first.Reply, _imagesDirectory, timestamp);
            string firstOutput = writtenFirst.Output;

            Assert.True(writtenFirst.Success, firstOutput);
            string firstPath = Assert.Single(Directory.GetFiles(_imagesDirectory));
            byte[] original = File.ReadAllBytes(firstPath);

            FakeProxy collision = ReplyWith(PngBytes);
            EngineImageGeneration.ImageRunResult writtenCollision = EngineImageGeneration.WriteImages(
                collision.Reply, _imagesDirectory, timestamp);
            string secondOutput = writtenCollision.Output;

            Assert.True(writtenCollision.Success, secondOutput);

            string originalName = Path.Combine(_imagesDirectory, "generated-20261227-041530-1.png");
            string collisionName = Path.Combine(_imagesDirectory, "generated-20261227-041530-1-2.png");
            string[] files = Directory.GetFiles(_imagesDirectory);
            Assert.Equal(2, files.Length);
            Assert.Contains(originalName, files);
            Assert.Contains(collisionName, files);
            Assert.Equal(original, File.ReadAllBytes(firstPath));
            Assert.Contains(originalName, firstOutput);
            Assert.Contains(collisionName, secondOutput);
        }

        [Fact]
        public void A_bad_second_image_returns_false_but_preserves_and_reports_the_first_file()
        {
            FakeProxy image = ReplyWith(PngBytes, new byte[] { 0x25, 0x50, 0x44, 0x46 });

            // Without this, partial failure could throw away a valid paid-for image or hide the refusal.
            EngineImageGeneration.ImageRunResult partial = EngineImageGeneration.RunResult(
                image, "image-connection", Inputs(("prompt", "a fox"), ("n", "2")), _imagesDirectory);
            string output = partial.Output;

            Assert.False(partial.Success);

            string path = Assert.Single(Directory.GetFiles(_imagesDirectory));
            Assert.Equal(PngBytes, File.ReadAllBytes(path));
            Assert.Contains($"Image 1: {path} (image/png, {PngBytes.Length} bytes)", output);
            Assert.Contains("Image 2", output);
            Assert.Contains("application/pdf", output);
            Assert.DoesNotContain(Convert.ToBase64String(PngBytes), output);
        }

        private static FakeProxy ReplyWith(params byte[][] images)
        {
            FakeProxy proxy = new FakeProxy();

            foreach (byte[] bytes in images)
                proxy.Reply.Images.Add(new GeneratedImage { Data = ByteString.CopyFrom(bytes) });

            return proxy;
        }

        private static void WithTerminalRoots(string root, Action test)
        {
            FieldInfo? field = typeof(ESEngineImpl).GetField("_configuration",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(field);
            Dictionary<string, string>? configuration =
                field.GetValue(null) as Dictionary<string, string>;
            Assert.NotNull(configuration);
            bool existed = configuration.TryGetValue("TERMINALROOTS", out string? original);
            configuration["TERMINALROOTS"] = root;

            try { test(); }
            finally
            {
                if (existed)
                    configuration["TERMINALROOTS"] = original!;
                else
                    configuration.Remove("TERMINALROOTS");
            }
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
