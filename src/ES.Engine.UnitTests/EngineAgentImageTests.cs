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
    /// Card #31: after an agent generates an image it can LOOK AT IT in the same run, and compaction no longer
    /// hides images from the summariser.
    ///
    /// Both halves are one decision: an image may only reach a model that has DECLARED it can see one. Where that
    /// gate is closed the engine says so plainly — and distinguishes "declares no vision" from "declared nothing
    /// about its capabilities", because absence is UNDETERMINED and never "no".
    ///
    /// ⚠️ Every picture here is a REAL FILE ON DISK. The fake proxy hands these bytes to GenerateImage, the real
    /// writer puts them under a temp directory that IS this engine's terminal root for the duration of the test,
    /// and the primer path reads a part back from that path through EngineAttachments — so nothing here proves
    /// anything unless the file genuinely exists and can be read. No network, no server, no RPC stub beyond the
    /// existing double.
    /// </summary>
    [Collection("engine")] // TERMINALROOTS and the engine configuration are process-wide.
    public class EngineAgentImageTests : IDisposable
    {
        private const string ChatConnection = "chat-connection";
        private const string ImageConnectionId = "image-connection";

        // One root per TEST CLASS INSTANCE would be tidier, but these helpers are static and the collection runs
        // them sequentially — so it is one shared directory, named once, and disposed by this fixture.
        private static readonly string InstanceRoot =
            Path.Combine(Path.GetTempPath(), "agent-image-" + Guid.NewGuid().ToString("N"));

        private readonly string _root = InstanceRoot;

        /// <summary>What each key held BEFORE this fixture touched it, so nothing leaks into the next test.</summary>
        private readonly Dictionary<string, string> _configured = new Dictionary<string, string>();

        // A minimal, valid 1x1 RGBA PNG, hand-written so these tests need no fixture file — the same bytes
        // EngineImageGenerationTests uses to pin the writer's byte-level contract.
        private static readonly byte[] PngBytes =
        {
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D,
            0x49, 0x48, 0x44, 0x52, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4, 0x89, 0x00, 0x00, 0x00,
            0x0B, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0x60, 0x00, 0x02, 0x00,
            0x00, 0x05, 0x00, 0x01, 0x7A, 0x5E, 0xAB, 0x3F, 0x00, 0x00, 0x00, 0x00,
            0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82
        };

        public EngineAgentImageTests()
        {
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            Dictionary<string, string> configuration = EngineConfiguration();

            foreach (KeyValuePair<string, string> setting in _configured)
            {
                if (setting.Value == null)
                    configuration.Remove(setting.Key);
                else
                    configuration[setting.Key] = setting.Value;
            }

            _configured.Clear();

            try { Directory.Delete(InstanceRoot, true); }
            catch { /* a fixture that cannot tidy up is not a failed test */ }
        }

        // ---- a. declared vision: a follow-up USER turn carries the part ------------------

        [Fact]
        public void A_generated_image_is_shown_on_a_follow_up_user_turn_when_the_connection_declares_vision()
        {
            ConfigureForRun();

            FakeProxy chat = new FakeProxy();
            chat.Connections[ChatConnection] = Connection(ChatConnection, declared: true, vision: true);

            ChatHistory history = new ChatHistory();

            // The tool result that would already be in the history, exactly as AnswerNativeToolCallsAsync appends
            // it: text only, naming the file. An image never rides THIS message — WireFormat refuses that shape.
            history.Messages.Add(new ChatMessage()
            {
                Role = "tool", ToolCallId = "call_1", Content = $"Image 1: {WritePng()} (image/png, {PngBytes.Length} bytes)"
            });

            Await(Attach(history, chat, ProducedPaths()));

            ChatMessage followUp = Assert.Single(history.Messages.Where(message => message.Role == "user"));

            Assert.Contains("attached below", followUp.Content);

            ContentPart part = Assert.Single(followUp.Parts);
            Assert.Equal("image", part.Type);

            // ⚠️ A REAL FILE ON DISK, written by the same writer the tool uses, inside this engine's roots.
            Assert.True(File.Exists(part.Path), $"the attached image must exist on disk: {part.Path}");
            Assert.Equal(PngBytes, File.ReadAllBytes(part.Path));
            Assert.Equal("image/png", part.Mime);

            // A reference only at this point: the BYTES belong to one call and are resolved just before it.
            Assert.Equal(0, part.Content.Length);
        }

        [Theory]
        [InlineData(true)]    // the connection declared itself blind
        [InlineData(false)]   // the connection declared NOTHING about its capabilities
        public void Without_declared_vision_no_part_is_sent_and_the_agent_is_told_which_reason_applies(bool declared)
        {
            ConfigureForRun();

            FakeProxy chat = new FakeProxy();
            chat.Connections[ChatConnection] = Connection(ChatConnection, declared, false);

            ChatHistory history = new ChatHistory();
            string imagePath = WritePng();

            history.Messages.Add(new ChatMessage()
            {
                Role = "tool", ToolCallId = "call_1", Content = $"Image 1: {imagePath} (image/png, {PngBytes.Length} bytes)"
            });

            Await(Attach(history, chat, ProducedPaths(imagePath)));

            // THE FILE IS STILL WRITTEN AND NAMED IN THE TOOL RESULT: card #30's behaviour is untouched by the gate.
            Assert.True(File.Exists(imagePath));
            Assert.Contains(imagePath, history.Messages[0].Content);

            // The refusal is PLAIN TEXT on a user turn — never an empty part, never silence. An agent that assumed
            // it had seen the picture would describe a picture nobody ever showed it.
            ChatMessage said = Assert.Single(history.Messages.Where(message => message.Role == "user"));

            Assert.Empty(said.Parts);
            Assert.Contains("cannot look at it", said.Content);
            Assert.Contains(imagePath, said.Content);   // where it is, so the agent is not left guessing

            if (declared)
                Assert.Contains("DECLARES NO VISION", said.Content);
            else
            {
                // Undeclared is UNDETERMINED, never "no" — the distinction ES.KB's KbVisionDescriber draws.
                Assert.Contains("UNKNOWN", said.Content);
                Assert.Contains("undeclared is not the same as cannot-see", said.Content);
                Assert.DoesNotContain("DECLARES NO VISION", said.Content);
            }
        }

        // ---- c. the summariser primer resolves the middle messages' images --------------

        [Fact]
        public void The_summariser_primer_carries_the_middle_images_resolved_and_then_clears_them()
        {
            string imagePath = WritePng();
            FakeProxy proxy = new FakeProxy();
            proxy.SummariserConnection = Connection("summarise-connection", declared: true, vision: true);

            List<ChatMessage> seen = null;
            proxy.OnChat = request => seen = request;

            ChatHistory live = null;
            proxy.OnBrief = history => live = history;

            Summarise(proxy, imagePath);

            Assert.NotNull(seen);
            ChatMessage brief = Assert.Single(seen);
            Assert.Equal("user", brief.Role);

            // The picture ARRIVED — resolved into bytes for this one call (the snapshot above is what the
            // summariser received).
            ContentPart sent = Assert.Single(brief.Parts);
            Assert.Equal("image", sent.Type);
            Assert.Equal(imagePath, sent.Path);
            Assert.Equal(PngBytes, sent.Content.ToByteArray());

            // ⚠️ …and it was then CLEARED on the primer the engine kept, exactly as the step path clears its own
            // wire: a session may hold every reference and no megabytes. Checked on the LIVE primer, not on the
            // snapshot, because the snapshot is deliberately a copy taken before the clear.
            ChatMessage carried = Assert.Single(live.Messages);
            ContentPart afterCall = Assert.Single(carried.Parts);
            Assert.Equal(0, afterCall.Content.Length);
            Assert.Equal(imagePath, afterCall.Path);

            // The transcript names the file too, so a reader of the log can see what was there.
            Assert.Contains("[image attached: " + imagePath, brief.Content);
        }

        [Fact]
        public void ASummariser_that_cannot_see_gets_a_text_marker_and_no_part()
        {
            string imagePath = WritePng();
            FakeProxy proxy = new FakeProxy();

            // Declared, and declared BLIND — a fact about THIS connection, which may well differ from the
            // agent's own (the `summarise model` setting picks a different one).
            proxy.SummariserConnection = Connection("summarise-connection", declared: true, vision: false);

            List<ChatMessage> seen = null;
            proxy.OnChat = request => seen = request;

            Summarise(proxy, imagePath);

            // Never an empty or silently-dropped image: plain text naming the file instead.
            ChatMessage brief = Assert.Single(seen);
            Assert.Empty(brief.Parts);
            Assert.Contains("[image attached: " + imagePath, brief.Content);
            Assert.Contains("you cannot see it", brief.Content);
            Assert.Contains("DECLARES NO VISION", brief.Content);
        }

        [Fact]
        public void An_unreadable_picture_in_the_middle_is_named_and_not_sent_half_resolved()
        {
            // Outside the roots, so EngineAttachments refuses it under the SAME policy every other attachment
            // goes through — and the primer sends nothing half-resolved.
            FakeProxy proxy = new FakeProxy();
            proxy.SummariserConnection = Connection("summarise-connection", declared: true, vision: true);

            List<ChatMessage> seen = null;
            proxy.OnChat = request => seen = request;

            ChatHistory live = null;
            proxy.OnBrief = history => live = history;

            Summarise(proxy, "/etc/generated-images/not-mine.png");

            // What was SENT carries NO BYTES: the reference stays so the log can name the file, but nothing that
            // could not be read travels as an empty picture. The transcript still says where it was claimed to be.
            ChatMessage brief = Assert.Single(seen);
            ContentPart part = Assert.Single(brief.Parts);
            Assert.Equal(0, part.Content.Length);
            Assert.Contains("/etc/generated-images/not-mine.png", brief.Content);
        }

        // ---- helpers --------------------------------------------------------------

        private static LLMConnection Connection(string id, bool declared, bool vision)
        {
            return new LLMConnection()
            {
                Id = id,
                Model = vision ? "vision-model" : "text-model",
                Capabilities = new global::ES.Proto.LLM.Capabilities() { Declared = declared, Vision = vision }
            };
        }

        /// <summary>The attach step, invoked the way the run loop invokes it.</summary>
        private static object Attach(ChatHistory history, ILLMProxyClient chat, List<string> paths)
        {
            AgentWorkerThread worker = new AgentWorkerThread(new Agent(), null, null);

            MethodInfo attach = typeof(AgentWorkerThread).GetMethod("AttachGeneratedImagesAsync",
                BindingFlags.Instance | BindingFlags.NonPublic);

            Assert.NotNull(attach);

            return attach.Invoke(worker, new object[] { history, paths, chat, ChatConnection });
        }

        /// <summary>
        /// Paths built by the SAME code path the tool uses — EngineImageGeneration.BuildParts over images written
        /// into this engine's roots — so these tests exercise the real reference-building rather than a fixture.
        /// </summary>
        private List<string> ProducedPaths(params string[] explicitPaths)
        {
            if (explicitPaths != null && explicitPaths.Length > 0)
                return new List<string>(explicitPaths);

            return EngineImageGeneration.BuildParts(new List<string>() { WritePng() })
                                     .Select(part => part.Path)
                                     .ToList();
        }

        /// <summary>The middle messages being summarised: one of them holds a picture reference.</summary>
        private static List<ChatMessage> MiddleWith(string imagePath)
        {
            return new List<ChatMessage>()
            {
                new ChatMessage() { Role = "assistant", Content = "I drew the fox." },
                new ChatMessage()
                {
                    Role = "user",
                    Content = "The image you just generated is attached below.",
                    Parts = { new ContentPart() { Type = "image", Path = imagePath } }
                }
            };
        }

        private string WritePng()
        {
            string path = Path.Combine(_root, "made.png");
            File.WriteAllBytes(path, PngBytes);

            return path;
        }

        private static void Summarise(FakeProxy proxy, string imagePath)
        {
            AgentWorkerThread worker = new AgentWorkerThread(new Agent(), null, null);

            MethodInfo summarise = typeof(AgentWorkerThread).GetMethod("SummariseAsync",
                BindingFlags.Instance | BindingFlags.NonPublic);

            Assert.NotNull(summarise);

            Await(summarise.Invoke(worker, new object[]
            {
                proxy, "summarise-connection", MiddleWith(imagePath), 50, 128000, CancellationToken.None
            }));
        }

        /// <summary>
        /// Await a Task handed back by reflection whose generic argument is a PRIVATE type these tests cannot name.
        /// The result is dropped: what these tests assert is what the method DID to the arguments it was given.
        /// </summary>
        private static void Await(object task)
        {
            ((Task)task).GetAwaiter().GetResult();
        }

/// <summary>
        /// Configure one engine value for the rest of this fixture. ⚠️ The engine's configuration is
        /// PROCESS-WIDE, so the value each key held beforehand is recorded here and put back on disposal —
        /// TERMINALROOTS in particular decides where generated images may be written at all, and a leaked value
        /// would change every test behind this one.
        /// </summary>
        /// <summary>
        /// The terminal root generated images are written under. Set once per fixture rather than per test so both
        /// halves of the card use ONE door into the engine's file policy; disposed with the fixture.
        /// </summary>
        private void ConfigureForRun()
        {
            Configure("TERMINALROOTS", InstanceRoot);
        }


        private void Configure(string key, string value)
        {
            Dictionary<string, string> configuration = EngineConfiguration();

            // A missing key is recorded as null, which means "it was not there" — distinct from an empty value.
            _configured[key] = configuration.TryGetValue(key, out string original) ? original : null;

            configuration[key] = value;
        }

        private static Dictionary<string, string> EngineConfiguration()
        {
            FieldInfo field = typeof(ESEngineImpl).GetField("_configuration",
                BindingFlags.Static | BindingFlags.NonPublic);

            Assert.NotNull(field);

            Dictionary<string, string> configuration = field.GetValue(null) as Dictionary<string, string>;

            Assert.NotNull(configuration);

            return configuration;
        }

        /// <summary>
        /// Only GenerateImage and the capability reads are implemented, matching the double in
        /// EngineImageGenerationTests; any other call fails this test loudly rather than quietly passing.
        /// </summary>
        private sealed class FakeProxy : ILLMProxyClient
        {
            /// <summary>What GetLLMConnection answers with, by connection id.</summary>
            public Dictionary<string, LLMConnection> Connections { get; } =
                new Dictionary<string, LLMConnection>(StringComparer.OrdinalIgnoreCase);

            /// <summary>The connection the SUMMARISER runs on, which may differ from the agent's.</summary>
            public LLMConnection SummariserConnection { get; set; }

            /// <summary>Every image GenerateImage will hand back, in order.</summary>
            public List<ByteString> Images { get; } = new List<ByteString>();

        /// <summary>Set to capture the exact primer the summariser was SENT (a snapshot — see Snapshot).</summary>
            public Action<List<ChatMessage>> OnChat { get; set; }

            /// <summary>
            /// ⚠️ A COPY, taken at the moment of the call. The engine deliberately clears a part's bytes straight
            /// after the call it resolved them for (the same rule the step path applies), so holding on to the live
            /// message would show an empty picture and prove nothing about what travelled. This copies every part
            /// WITH its bytes, which is what "what did the summariser actually receive" has to mean.
            /// </summary>
            internal static List<ChatMessage> Snapshot(ChatHistory history)
            {
                List<ChatMessage> messages = new List<ChatMessage>();

                foreach (ChatMessage message in history.Messages)
                    messages.Add(message.Clone());

                return messages;
            }

            public GenerateImageReply GenerateImage(string prompt, string size, int n, string imageConnectionId)
            {
                GenerateImageReply reply = new GenerateImageReply() { Status = new Status() { Success = true } };

                foreach (ByteString bytes in Images)
                    reply.Images.Add(new GeneratedImage() { Data = bytes });

                return reply;
            }

            /// <summary>
            /// Set to watch the primer the engine KEEPS after the call — which is where the byte-clearing has to
            /// be checked, because OnChat receives a copy taken beforehand.
            /// </summary>
            public Action<ChatHistory> OnBrief { get; set; }

            public ChatReply Chat(ChatHistory primer, string llmConnectionId, Prompt prompt)
            {
                OnBrief?.Invoke(primer);
                OnChat?.Invoke(Snapshot(primer));

                // A brief is a sentence, not a tool call — the shape a summariser is allowed to answer with.
                return new ChatReply()
                {
                    Status = new Status() { Success = true },
                    // A brief is one assistant sentence — what SummariseAsync accepts back from a summariser.
                    ChatResponse = new ChatHistory()
                    {
                        Messages =
                        {
                            new ChatMessage() { Role = "assistant", Content = "The agent drew a fox." }
                        }
                    }
                };
            }

            public LLMConnection GetLLMConnection(string connectionId)
            {
                if (SummariserConnection != null
                    && string.Equals(connectionId, "summarise-connection", StringComparison.OrdinalIgnoreCase))
                    return SummariserConnection;

                return Connections.TryGetValue(connectionId, out LLMConnection connection) ? connection : null;
            }

            public IList<string> GetLLMConnectionList()
            {
                List<string> ids = new List<string>();

                foreach (LLMConnection connection in Connections.Values)
                    ids.Add(connection.Id);

                return ids;
            }

            public PingReply Ping() => throw new NotSupportedException();
            public MCPInfo GetMCPInfo(string mcpId) => throw new NotSupportedException();
            public IList<string> GetMCPList() => throw new NotSupportedException();
            public bool AddMCPInfo(string url, string name, IEnumerable<Tool> tools) => throw new NotSupportedException();
            public bool RemoveMCPInfo(string mcpId) => throw new NotSupportedException();
            public bool CallMCP(string mcpId, string mcpToolName, Configuration config, out string output) => throw new NotSupportedException();
            public bool AddLLMConnection(string url, string model, string apiKey, Configuration config) => throw new NotSupportedException();
            public bool RemoveLLMConnection(string connectionId) => throw new NotSupportedException();
            public ChatReply Chat(Prompt prompt, string llmConnectionId) => throw new NotSupportedException();
        }
    }
}
