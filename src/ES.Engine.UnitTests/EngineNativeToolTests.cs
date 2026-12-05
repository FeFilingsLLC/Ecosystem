using ES.Engine.Service;
using ES.LLM.Shared;
using ES.Proto.Chat;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The native terminator — the `finish` tool a run can offer the model so "the work is done" is a
    /// structured call rather than a marker on the last line.
    ///
    /// Two halves:
    ///
    ///   * the RULE — what the tool looks like, and what makes a turn "the terminator"; and
    ///   * the WIRE — the request body the endpoint reads, and the response flattening that lets a
    ///     native call survive the strict protobuf parser at all. The response used to `continue` out of
    ///     the loop for a message with no `reasoning_content`, which is every tool-calling reply, so a
    ///     native call arrived EMPTY and the engine could never see it.
    /// </summary>
    public class EngineNativeToolTests
    {
        // ---- the tool ----------------------------------------------------------

        [Fact]
        public void The_finish_tool_is_a_function_with_a_required_result()
        {
            ToolDefinition tool = EngineTerminator.FinishTool();

            Assert.Equal("function", tool.Type);
            Assert.Equal("finish", tool.Function.Name);
            Assert.False(string.IsNullOrWhiteSpace(tool.Function.Description));

            string schema = tool.Function.Parameters.ToString();

            Assert.Contains("result", schema);
            Assert.Contains("required", schema);
        }

        [Fact]
        public void The_request_body_carries_the_tool_as_openai_json()
        {
            // ⚠️ The body is `OpenAIChatRequest.ToString()` — protobuf's JSON form, the same call that
            // writes esengine.cfg. A field that serialises as anything but the wire shape is a tool the
            // model never sees, so this reads the whole body rather than the object graph.
            OpenAIChatRequest request = new OpenAIChatRequest() { Model = "m" };

            request.Messages.Add(new ChatMessage() { Role = "user", Content = "go" });
            request.Tools.Add(EngineTerminator.FinishTool());

            string flat = request.ToString()
                .Replace(" ", string.Empty)
                .Replace("\n", string.Empty)
                .Replace("\r", string.Empty);

            Assert.Contains("\"tools\":[{", flat);
            Assert.Contains("\"type\":\"function\"", flat);
            Assert.Contains("\"function\":{", flat);
            Assert.Contains("\"name\":\"finish\"", flat);
            Assert.Contains("\"parameters\":{", flat);
            Assert.Contains("\"required\":[\"result\"]", flat);
        }

        // ---- reading a turn ----------------------------------------------------

        [Fact]
        public void A_finish_call_reads_its_result()
        {
            Assert.Equal("done", EngineTerminator.ReadFinish(Turn("finish", "{\"result\":\"done\"}")));
        }

        [Fact]
        public void A_call_to_another_tool_is_not_the_terminator()
        {
            ChatMessage turn = Turn("run_command", "{\"command\":\"ls\"}");

            Assert.Null(EngineTerminator.ReadFinish(turn));
            Assert.True(EngineTerminator.HasToolCall(turn));
        }

        [Fact]
        public void A_plain_turn_is_neither_a_call_nor_a_terminator()
        {
            ChatMessage plain = new ChatMessage() { Role = "assistant", Content = "still working" };

            Assert.Null(EngineTerminator.ReadFinish(plain));
            Assert.False(EngineTerminator.HasToolCall(plain));
            Assert.Null(EngineTerminator.ReadFinish(null));
        }

        [Fact]
        public void A_finish_with_an_unreadable_result_still_ends_with_a_sentence_not_a_blank()
        {
            // A run ended by the terminator must never report an empty answer.
            string result = EngineTerminator.ReadFinish(Turn("finish", "this is not json"));

            Assert.False(string.IsNullOrWhiteSpace(result));
        }

        [Fact]
        public void A_finish_with_no_result_field_still_ends_with_a_sentence()
        {
            Assert.False(string.IsNullOrWhiteSpace(EngineTerminator.ReadFinish(Turn("finish", "{\"other\":\"x\"}"))));
        }

        // ---- the wire ----------------------------------------------------------

        [Fact]
        public void A_nested_native_tool_call_parses_into_the_contract()
        {
            // The exact OpenAI shape: {id, type, function:{name, arguments}}. The contract models it as it
            // arrives, so the call is readable AND replayable — the flat form it replaced could be read but
            // never sent back.
            OpenAIChatResponse parsed = OpenAIResponseNormalizer.ParseChatResponse("""
            {
              "choices": [
                {
                  "message": {
                    "role": "assistant",
                    "content": "",
                    "tool_calls": [
                      { "id": "call_1", "type": "function",
                        "function": { "name": "finish", "arguments": "{\"result\":\"7\"}" } }
                    ]
                  }
                }
              ]
            }
            """);

            ToolCall call = parsed.Choices[0].Message.ToolCalls[0];

            Assert.Equal("finish", call.Function.Name);
            Assert.Equal("{\"result\":\"7\"}", call.Function.Arguments);
        }

        [Fact]
        public void A_reply_with_no_reasoning_channel_still_parses_its_tool_call()
        {
            // ⚠️ The regression this pins: the tool call must be read on a reply that carries no
            // reasoning_content, which is every tool-calling reply.
            OpenAIChatResponse parsed = OpenAIResponseNormalizer.ParseChatResponse("""
            {
              "choices": [
                { "message": { "role": "assistant", "content": "",
                  "tool_calls": [ { "function": { "name": "finish", "arguments": "{}" } } ] } }
              ]
            }
            """);

            Assert.Equal("finish", parsed.Choices[0].Message.ToolCalls[0].Function.Name);
        }

        [Fact]
        public void A_reply_with_both_a_reasoning_channel_and_a_tool_call_normalises_both()
        {
            OpenAIChatResponse parsed = OpenAIResponseNormalizer.ParseChatResponse("""
            {
              "choices": [
                { "message": { "role": "assistant", "content": "",
                  "reasoning_content": "I thought about it.",
                  "tool_calls": [ { "function": { "name": "finish", "arguments": "{}" } } ] } }
              ]
            }
            """);

            Assert.Equal("reasoning", parsed.Choices[0].Message.ReasoningContent[0].Type);
            Assert.Equal("I thought about it.", parsed.Choices[0].Message.ReasoningContent[0].Content);
            Assert.Equal("finish", parsed.Choices[0].Message.ToolCalls[0].Function.Name);
        }

        [Fact]
        public void An_assistant_tool_call_replays_in_the_openai_shape()
        {
            // ⚠️ The half the flat form could not do: the engine sends its own history back, so an assistant
            // turn that called a tool has to serialize as the provider's own shape, with the provider's own
            // field names. This is also the json_name pin — protobuf would otherwise emit `toolCalls`.
            ChatHistory history = new ChatHistory();

            history.Messages.Add(new ChatMessage() { Role = "user", Content = "go" });
            history.Messages.Add(Turn("run_command", "{\"command\":\"ls\"}"));
            history.Messages.Add(new ChatMessage() { Role = "tool", Content = "exit 0", ToolCallId = "call_1" });

            string flat = history.ToString().Replace(" ", string.Empty).Replace("\n", string.Empty).Replace("\r", string.Empty);

            Assert.Contains("\"tool_calls\":[{", flat);
            Assert.Contains("\"type\":\"function\"", flat);
            Assert.Contains("\"function\":{", flat);
            Assert.Contains("\"name\":\"run_command\"", flat);
            Assert.Contains("\"tool_call_id\":\"call_1\"", flat);
            Assert.DoesNotContain("toolCalls", flat);
            Assert.DoesNotContain("toolCallId", flat);
        }

        static ChatMessage Turn(string tool, string arguments)
        {
            ChatMessage message = new ChatMessage() { Role = "assistant" };

            message.ToolCalls.Add(new ToolCall()
            {
                Id = "call_1",
                Type = "function",
                Function = new FunctionCall() { Name = tool, Arguments = arguments }
            });

            return message;
        }
    }
}
