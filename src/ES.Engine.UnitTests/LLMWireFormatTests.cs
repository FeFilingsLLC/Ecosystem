using ES.LLM.Shared;
using ES.Proto.Chat;
using System;
using System.Collections.Generic;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// What goes on the wire, and what a failure says about itself.
    ///
    /// Two halves, both learned from one undiagnosable failure. The proxy logged
    /// <c>HTTP 400 Bad Request</c> and discarded the backend's own sentence — the sentence that named the
    /// bug — so a reasoning model rejecting every request looked like a timeout for hours. And the
    /// response normaliser produces a <c>reasoning_content</c> shape (array of objects) that the same
    /// backend refuses on the way back in with HTTP 500, which nothing caught because nothing ever
    /// looked at the request the engine actually sent.
    /// </summary>
    public class LLMWireFormatTests
    {
        // ---- the failure line --------------------------------------------------

        [Fact]
        public void A_failure_carries_what_the_backend_said()
        {
            string described = WireFormat.DescribeFailure(400, "Bad Request",
                "{\"error\":{\"code\":400,\"message\":\"Assistant message must contain either 'content' "
                + "or 'tool_calls'!\",\"type\":\"invalid_request_error\"}}");

            Assert.Contains("HTTP 400 Bad Request", described);
            Assert.Contains("Assistant message must contain either 'content' or 'tool_calls'!", described);
        }

        [Fact]
        public void With_no_body_the_status_line_is_left_alone()
        {
            Assert.Equal("HTTP 502 Bad Gateway", WireFormat.DescribeFailure(502, "Bad Gateway", ""));
            Assert.Equal("HTTP 500", WireFormat.DescribeFailure(500, null, null));
        }

        [Fact]
        public void A_huge_body_becomes_one_bounded_line()
        {
            string body = new string('x', 5000) + "\n" + new string('y', 5000);

            string described = WireFormat.DescribeFailure(500, "Server Error", body);

            Assert.DoesNotContain("\n", described);
            Assert.True(described.Length <= "HTTP 500 Server Error".Length + 3 + WireFormat.MAX_DETAIL_CHARS + 1,
                        $"a log line must stay a log line, got {described.Length} chars");
        }

        // ---- the reasoning strip ----------------------------------------------

        [Fact]
        public void Reasoning_does_not_travel_back()
        {
            ChatMessage model = new ChatMessage() { Role = "assistant", Content = "Success" };
            model.ReasoningContent.Add(new ReasoningContent() { Type = "reasoning", Content = "I thought about it." });
            model.ToolCalls.Add(new ToolCall() { Id = "call_1", Type = "function", Function = new FunctionCall() { Name = "run_command", Arguments = "{}" } });

            ChatMessage clean = WireFormat.WithoutReasoning(model);

            Assert.Equal("assistant", clean.Role);
            Assert.Equal("Success", clean.Content);
            Assert.Empty(clean.ReasoningContent);
            Assert.Single(clean.ToolCalls);
            Assert.Equal("run_command", clean.ToolCalls[0].Function.Name);
        }

        [Fact]
        public void The_serialised_request_cannot_carry_reasoning_content()
        {
            // ⚠️ The actual regression, pinned on the wire because the wire is where it broke. Herdsman
            // refuses the array-of-objects form this contract produces:
            //   HTTP 500  Failed to parse messages: [json.exception.type_error.302] type must be string, but is array
            ChatMessage model = new ChatMessage() { Role = "assistant", Content = string.Empty };
            model.ReasoningContent.Add(new ReasoningContent() { Type = "reasoning", Content = "thinking..." });

            OpenAIChatRequest request = new OpenAIChatRequest() { Model = "Qwen3.8-27B" };
            request.Messages.Add(WireFormat.WithoutReasoning(model));

            string json = request.ToString();

            Assert.DoesNotContain("reasoning", json);
            Assert.Contains("Qwen3.8-27B", json);
        }

        [Fact]
        public void A_whole_conversation_keeps_its_order_and_its_tool_calls()
        {
            List<ChatMessage> messages = new List<ChatMessage>()
            {
                new ChatMessage() { Role = "system", Content = "You are the CTO." },
                new ChatMessage() { Role = "user", Content = "Do the thing." },
                new ChatMessage() { Role = "assistant", Content = string.Empty }
            };
            messages[2].ToolCalls.Add(new ToolCall() { Id = "call_1", Type = "function", Function = new FunctionCall() { Name = "run_command", Arguments = "{}" } });

            List<ChatMessage> clean = WireFormat.WithoutReasoning(messages);

            Assert.Equal(3, clean.Count);
            Assert.Equal("system", clean[0].Role);
            Assert.Equal("user", clean[1].Role);
            Assert.Equal("run_command", clean[2].ToolCalls[0].Function.Name);
        }

        [Fact]
        public void A_tool_message_keeps_the_id_of_the_call_it_answers()
        {
            // ⚠️ The actual regression, 2026-10-09. `tool_call_id` was added with the native tool channel and
            // missed by this strip, so every tool result went out UNNAMED. llama.cpp/Herdsman does not check
            // it, which is why every local run passed; OpenRouter/DeepSeek answers
            //   HTTP 400 — "messages[5]: tool messages must include a non-empty string tool_call_id"
            // which reads like a malformed conversation rather than a field this function dropped.
            ChatMessage tool = new ChatMessage() { Role = "tool", Content = "exit 0", ToolCallId = "call_abc" };

            ChatMessage clean = WireFormat.WithoutReasoning(tool);

            Assert.Equal("call_abc", clean.ToolCallId);

            // And on the wire, which is where it broke: named the way the provider reads it.
            OpenAIChatRequest request = new OpenAIChatRequest() { Model = "deepseek/deepseek-v4.1-flash" };
            request.Messages.Add(WireFormat.WithoutReasoning(tool));

            string json = request.ToString();

            Assert.Contains("tool_call_id", json);
            Assert.Contains("call_abc", json);
        }

        [Fact]
        public void Nothing_at_all_is_not_a_crash()
        {
            Assert.Null(WireFormat.WithoutReasoning((ChatMessage)null));
            Assert.Empty(WireFormat.WithoutReasoning((IEnumerable<ChatMessage>)null));
        }

        // ---- the multimodal projection ----------------------------------------

        /// <summary>
        /// ⚠️ The load-bearing one. Protobuf's own serialiser puts <c>parts</c> on the wire as its own array
        /// and leaves <c>content</c> a string, and an OpenAI-compatible backend IGNORES a field it does not
        /// know — so the naive shape loses the image, the call succeeds, and nothing says the picture was
        /// dropped. This pins that the projection is applied, and that the reference stays off the wire.
        /// </summary>
        [Fact]
        public void An_image_part_becomes_the_content_array_and_parts_never_ships()
        {
            OpenAIChatRequest request = new OpenAIChatRequest() { Model = "Qwen3.8-27B" };

            ChatMessage message = new ChatMessage() { Role = "user", Content = "What colour is this?" };

            message.Parts.Add(new ContentPart()
            {
                Type = "image",
                Path = "~/shots/red.png",
                Mime = "image/png",
                Size = 221,
                Content = Google.Protobuf.ByteString.CopyFrom(new byte[] { 1, 2, 3 })
            });

            request.Messages.Add(message);

            string body = WireFormat.ToOpenAIBody(request);

            // Assert the SHAPE, not substrings: this is the artefact that reaches the backend, and the
            // failure this guards against (an ignored sibling field) is a structural one.
            System.Text.Json.Nodes.JsonNode root = System.Text.Json.Nodes.JsonNode.Parse(body);
            System.Text.Json.Nodes.JsonArray content =
                root["messages"][0]["content"] as System.Text.Json.Nodes.JsonArray;

            Assert.NotNull(content);
            Assert.Equal(2, content.Count);

            Assert.Equal("text", (string)content[0]["type"]);
            Assert.Equal("What colour is this?", (string)content[0]["text"]);

            Assert.Equal("image_url", (string)content[1]["type"]);
            Assert.Equal("data:image/png;base64,AQID", (string)content[1]["image_url"]["url"]);

            // The proto-only field must not reach the wire at all, and neither must the reference.
            Assert.False(root["messages"][0].AsObject().ContainsKey("parts"));
            Assert.DoesNotContain("~/shots/red.png", body);
        }

        /// <summary>
        /// ⚠️ The PRODUCTION path, not the projection in isolation. The proxy builds its request by running
        /// the history through <c>WithoutReasoning</c> and THEN through <c>ToOpenAIBody</c>, so an image has
        /// to survive BOTH. It did not: <c>WithoutReasoning</c> copied role/content/tool_calls and DROPPED
        /// the parts, so <c>ToOpenAIBody</c> saw none, the body went out as plain text, and the model answered
        /// a question about a picture it was never shown — while the projection's own test (which builds the
        /// request directly) stayed green. Caught live on 2026-10-15 by attaching a screenshot from the
        /// console: the local model replied "I see no attached image".
        /// </summary>
        [Fact]
        public void An_image_survives_the_request_build_the_proxy_actually_performs()
        {
            ChatMessage message = new ChatMessage() { Role = "user", Content = "What colour is this?" };

            message.Parts.Add(new ContentPart()
            {
                Type = "image",
                Path = "/home/user/repos/shot.png",
                Mime = "image/png",
                Size = 3,
                Content = Google.Protobuf.ByteString.CopyFrom(new byte[] { 1, 2, 3 })
            });

            // Exactly what OpenAIClient.SendLLMQuery does — the strip FIRST, the projection SECOND.
            OpenAIChatRequest request = new OpenAIChatRequest() { Model = "Qwen3.8-27B" };
            request.Messages.AddRange(WireFormat.WithoutReasoning(new List<ChatMessage>() { message }));

            string body = WireFormat.ToOpenAIBody(request);

            System.Text.Json.Nodes.JsonNode root = System.Text.Json.Nodes.JsonNode.Parse(body);
            System.Text.Json.Nodes.JsonArray content =
                root["messages"][0]["content"] as System.Text.Json.Nodes.JsonArray;

            Assert.NotNull(content);
            Assert.Equal(2, content.Count);
            Assert.Equal("image_url", (string)content[1]["type"]);
            Assert.StartsWith("data:image/png;base64,", (string)content[1]["image_url"]["url"]);
            Assert.False(root["messages"][0].AsObject().ContainsKey("parts"));

            // And the projection is still a no-op for text-only traffic built the same way.
            OpenAIChatRequest textOnly = new OpenAIChatRequest() { Model = "Qwen3.8-27B" };
            textOnly.Messages.AddRange(WireFormat.WithoutReasoning(new List<ChatMessage>()
            {
                new ChatMessage() { Role = "system", Content = "You are Software I." },
                new ChatMessage() { Role = "user", Content = "Do the thing." }
            }));

            Assert.Equal(textOnly.ToString(), WireFormat.ToOpenAIBody(textOnly));
        }

        /// <summary>
        /// The compatibility half, and the reason this can ship before anything uses parts: with no parts the
        /// projection is a no-op, byte-for-byte what the serialiser produced before it existed.
        /// </summary>
        [Fact]
        public void Without_parts_the_body_is_exactly_what_it_was_before()
        {
            OpenAIChatRequest request = new OpenAIChatRequest() { Model = "Qwen3.8-27B" };

            request.Messages.Add(new ChatMessage() { Role = "system", Content = "You are Software I." });
            request.Messages.Add(new ChatMessage() { Role = "user", Content = "Do the thing." });

            Assert.Equal(request.ToString(), WireFormat.ToOpenAIBody(request));
        }

        /// <summary>A part type this build cannot send fails the call rather than vanishing into the request.</summary>
        [Fact]
        public void An_unknown_part_type_is_refused_out_loud()
        {
            OpenAIChatRequest request = new OpenAIChatRequest() { Model = "Qwen3.8-27B" };

            ChatMessage message = new ChatMessage() { Role = "user", Content = "…" };

            message.Parts.Add(new ContentPart() { Type = "audio" });

            request.Messages.Add(message);

            NotSupportedException thrown =
                Assert.Throws<NotSupportedException>(() => WireFormat.ToOpenAIBody(request));

            Assert.Contains("audio", thrown.Message);
        }

        /// <summary>
        /// Card #31: a part on a TOOL RESULT is refused before it can reach a backend. ToOpenAIBody rewrites
        /// `content` into an OpenAI content-array for any message carrying parts whatever its role, and
        /// `role="tool"` with array content is refused by OpenAI-compatible backends — so the shape must never be
        /// built in the first place. An image travels on a FOLLOW-UP USER TURN instead (see EngineAgentImageTests).
        /// </summary>
        [Fact]
        public void A_part_on_a_tool_result_is_refused_rather_than_sent_as_an_array_content()
        {
            OpenAIChatRequest request = new OpenAIChatRequest() { Model = "Qwen3.8-27B" };

            ChatMessage result = new ChatMessage()
            {
                Role = "tool",
                Content = "Image 1: /generated-images/generated-1.png",
                ToolCallId = "call_1"
            };

            result.Parts.Add(new ContentPart()
            {
                Type = "image",
                Path = "/generated-images/generated-1.png",
                Mime = "image/png"
            });

            request.Messages.Add(result);

            NotSupportedException thrown =
                Assert.Throws<NotSupportedException>(() => WireFormat.ToOpenAIBody(request));

            // Loud AND actionable: the refusal names both the wrong shape and the right one.
            Assert.Contains("role=\"tool\"", thrown.Message);
            Assert.Contains("follow-up user turn", thrown.Message);
        }

        /// <summary>
        /// …while the same part on the USER turn that follows it is fine — which is the whole point of the guard
        /// above rather than a blanket ban on parts.
        /// </summary>
        [Fact]
        public void The_same_part_on_the_follow_up_user_turn_travels()
        {
            OpenAIChatRequest request = new OpenAIChatRequest() { Model = "Qwen3.8-27B" };

            request.Messages.Add(new ChatMessage() { Role = "assistant", Content = "done", ToolCallId = string.Empty });
            request.Messages.Add(new ChatMessage() { Role = "tool", Content = "Image 1: written", ToolCallId = "call_1" });

            ChatMessage followUp = new ChatMessage() { Role = "user", Content = "The image you just generated is attached below." };

            followUp.Parts.Add(new ContentPart()
            {
                Type = "image",
                Path = "/generated-images/generated-1.png",
                Mime = "image/png",
                Content = Google.Protobuf.ByteString.CopyFrom(new byte[] { 0x89, 0x50 })
            });

            request.Messages.Add(followUp);

            string body = WireFormat.ToOpenAIBody(request);

            Assert.Contains("\"image_url\"", body);
            Assert.Contains("data:image/png;base64", body);
            Assert.Equal("user", request.Messages[2].Role);
        }

        /// <summary>
        /// The storage twin: the bytes go, the reference stays — a session is machine state we intend to
        /// keep, and a console drags it to a browser.
        /// </summary>
        [Fact]
        public void Stripping_for_storage_removes_the_bytes_and_keeps_the_reference()
        {
            ChatHistory history = new ChatHistory();

            ChatMessage message = new ChatMessage() { Role = "user", Content = "look" };

            message.Parts.Add(new ContentPart()
            {
                Type = "image",
                Path = "~/shots/red.png",
                Mime = "image/png",
                Content = Google.Protobuf.ByteString.CopyFrom(new byte[] { 9, 9, 9 })
            });

            message.Parts.Add(new ContentPart() { Type = "text", Text = "a caption, no bytes" });

            history.Messages.Add(message);

            Assert.Equal(1, WireFormat.StripPartBytes(history));
            Assert.Equal(0, history.Messages[0].Parts[0].Content.Length);
            Assert.Equal("~/shots/red.png", history.Messages[0].Parts[0].Path);
            Assert.Equal("image/png", history.Messages[0].Parts[0].Mime);

            // Nothing left to clear is not an error.
            Assert.Equal(0, WireFormat.StripPartBytes(history));
        }
    }
}
