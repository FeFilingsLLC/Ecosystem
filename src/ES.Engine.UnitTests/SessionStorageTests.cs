using ES.Engine.Service;
using ES.Proto.Agents;
using ES.Proto.Chat;
using Google.Protobuf;
using System;
using System.IO;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// What a session RECORD is allowed to keep.
    ///
    /// ⚠️ The owner's design (plans/START_HERE_engine_multimodal_plan.md): a stored conversation holds a
    /// REFERENCE to an attached file — path, mime, size, sha256 — and never the bytes. The bytes exist only
    /// for the duration of one model call. This is the storage half of the projection, and it is the half
    /// that silently failed: the engine stripped the REQUEST it had built, but the proxy echoes the
    /// conversation back with the resolved bytes still in it, and that echo is what the worker stores. The
    /// session JSON then carried the image as base64 while every request-side log looked clean — caught live
    /// on 2026-10-15 by reading a session back after a run with a screenshot attached.
    /// </summary>
    public class SessionStorageTests
    {
        [Fact]
        public void A_stored_conversation_keeps_the_reference_and_drops_the_bytes()
        {
            string directory = Path.Combine(Path.GetTempPath(), "sessions-storage-" + Guid.NewGuid().ToString("N"));

            try
            {
                SessionStore store = new SessionStore(directory);
                string sessionId = Guid.NewGuid().ToString();

                store.Start(sessionId, "software-1", "Software I",
                            new Prompt() { Id = "ask", Tag = "user", Text = "what is this?" });

                // A history shaped exactly like the one the proxy hands back: the ask, its part RESOLVED to
                // bytes (as it is mid-call), and the model's reply.
                ChatHistory history = new ChatHistory();

                ChatMessage ask = new ChatMessage() { Role = "user", Content = "what is this?" };

                ask.Parts.Add(new ContentPart()
                {
                    Type = "image",
                    Path = "/home/fefilings/repos/shot.png",
                    Mime = "image/png",
                    Size = 99042,
                    Sha256 = "abc123",
                    Content = ByteString.CopyFrom(new byte[] { 1, 2, 3 })
                });

                history.Messages.Add(ask);
                history.Messages.Add(new ChatMessage() { Role = "assistant", Content = "a screenshot" });

                store.SaveConversation(sessionId, history);

                string json = File.ReadAllText(Path.Combine(directory, sessionId + ".json"));

                // The reference survives …
                Assert.Contains("/home/fefilings/repos/shot.png", json);
                Assert.Contains("image/png", json);
                Assert.Contains("99042", json);

                // … and the BYTES do not. base64({1,2,3}) is "AQID": if the part's content reached the file
                // this is what a 99 KB screenshot would do at scale (132 KB of base64 per turn).
                Assert.DoesNotContain("AQID", json);

                // The model's reply is stored as words, untouched.
                Assert.Contains("a screenshot", json);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(directory))
                        Directory.Delete(directory, true);
                }
                catch
                {
                    // A leftover temp dir is not worth failing a test over.
                }
            }
        }

        [Fact]
        public void A_long_tool_result_keeps_the_id_of_the_call_it_answers_when_it_is_stored()
        {
            // ⚠️ The regression of 2026-11-13, reported as "resuming a conversation gives No Response":
            //   HTTP 400 — "messages with role 'tool' must have a 'tool_call_id'"
            // `Trim` truncated content over 16 000 characters by rebuilding the message from a list of the
            // fields it meant to keep, and `ToolCallId` was not on that list. Live turns replay the
            // in-memory history and were fine; a resumed turn replays what was STORED, and every long tool
            // result came back anonymous. On this box: 21 of 1 387 stored tool messages, all exactly
            // 16 045 characters — MAX_STORED_MESSAGE_CHARS plus the truncation suffix.
            string directory = Path.Combine(Path.GetTempPath(), "sessions-trim-" + Guid.NewGuid().ToString("N"));

            try
            {
                SessionStore store = new SessionStore(directory);
                string sessionId = Guid.NewGuid().ToString();

                store.Start(sessionId, "software-1", "Software I",
                            new Prompt() { Id = "ask", Tag = "user", Text = "read the file" });

                var history = new ChatHistory();

                ChatMessage assistant = new ChatMessage() { Role = "assistant", Content = string.Empty };
                assistant.ToolCalls.Add(new ToolCall()
                {
                    Id = "call_long_1",
                    Type = "function",
                    Function = new FunctionCall() { Name = "read_file", Arguments = "{}" }
                });

                history.Messages.Add(new ChatMessage() { Role = "user", Content = "read the file" });
                history.Messages.Add(assistant);

                // Comfortably over the stored limit, like any real file dump.
                history.Messages.Add(new ChatMessage()
                {
                    Role = "tool",
                    Content = new string('x', SessionStore.MAX_STORED_MESSAGE_CHARS + 500),
                    ToolCallId = "call_long_1"
                });

                store.SaveConversation(sessionId, history);

                string json = File.ReadAllText(Path.Combine(directory, sessionId + ".json"));

                Assert.Contains("truncated when stored", json);   // it really was stored short
                Assert.Contains("call_long_1", json);             // …and still names its call

                // The file is the session envelope, not a bare history: read the conversation array out of it
                // the way the resume path does.
                using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(json);

                var tool = document.RootElement.GetProperty("conversation").EnumerateArray()
                    .Single(m => m.GetProperty("role").GetString() == "tool");

                Assert.Equal("call_long_1", tool.GetProperty("tool_call_id").GetString());
                Assert.True(tool.GetProperty("content").GetString()!.Length < SessionStore.MAX_STORED_MESSAGE_CHARS + 200);
            }
            finally
            {
                try { Directory.Delete(directory, true); } catch { }
            }
        }
    }
}
