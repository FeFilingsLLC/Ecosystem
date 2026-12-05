using ES.Engine.Service;
using ES.Proto.Chat;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// A turn with no content and no tool call — what a REASONING model returns when it spends the
    /// whole turn thinking, and the thing that used to end a run.
    ///
    /// Qwen3.8-27B returns one about once in ten turns. The engine stored it as the assistant's turn,
    /// the next request carried an assistant message with neither content nor a tool call, and the
    /// backend refused the ENTIRE request with HTTP 400 ("Assistant message must contain either
    /// 'content' or 'tool_calls'!"). A 4xx is not retried, so the run died reporting "the LLM proxy
    /// returned no response". These pin the rule that stops it and, just as importantly, the turns it
    /// must NOT touch — a tool-call turn and anything a person said.
    /// </summary>
    public class EngineEmptyTurnTests
    {
        static ChatMessage Turn(string role, string content, params string[] toolNames)
        {
            ChatMessage message = new ChatMessage() { Role = role, Content = content };

            foreach (string name in toolNames)
                message.ToolCalls.Add(new ToolCall() { Id = "call_1", Type = "function", Function = new FunctionCall() { Name = name, Arguments = "{}" } });

            return message;
        }

        static ChatHistory History(params ChatMessage[] messages)
        {
            ChatHistory history = new ChatHistory();

            foreach (ChatMessage message in messages)
                history.Messages.Add(message);

            return history;
        }

        // ---- the rule ----------------------------------------------------------

        [Fact]
        public void An_assistant_turn_with_content_is_a_turn()
        {
            Assert.False(EngineContext.IsEmptyAssistantTurn(Turn("assistant", "Success")));
        }

        [Fact]
        public void An_assistant_turn_with_a_tool_call_is_a_turn_even_with_no_content()
        {
            // ⚠️ The shape EVERY working step has: a tool call and nothing else. Dropping this would
            // break the harness completely, so it is pinned first. (Content cannot be null on this
            // contract — protobuf refuses the assignment — so empty means "".)
            Assert.False(EngineContext.IsEmptyAssistantTurn(Turn("assistant", string.Empty, "run_command")));
            Assert.False(EngineContext.IsEmptyAssistantTurn(Turn("assistant", " ", "run_command")));
        }

        [Fact]
        public void An_assistant_turn_with_neither_is_empty()
        {
            Assert.True(EngineContext.IsEmptyAssistantTurn(Turn("assistant", string.Empty)));
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("\n\t ")]
        public void Whitespace_is_not_content(string content)
        {
            Assert.True(EngineContext.IsEmptyAssistantTurn(Turn("assistant", content)));
        }

        [Fact]
        public void A_message_from_a_person_is_never_dropped_however_empty()
        {
            // An empty user message is some caller's mistake, not this one — and dropping it would
            // delete something a person said.
            Assert.False(EngineContext.IsEmptyAssistantTurn(Turn("user", string.Empty)));
            Assert.False(EngineContext.IsEmptyAssistantTurn(Turn("system", string.Empty)));
        }

        [Fact]
        public void No_message_at_all_is_not_an_empty_turn()
        {
            Assert.False(EngineContext.IsEmptyAssistantTurn(null));
        }

        // ---- dropping ----------------------------------------------------------

        [Fact]
        public void A_healthy_history_loses_nothing()
        {
            ChatHistory history = History(
                Turn("system", "You are the CTO."),
                Turn("user", "Do the thing."),
                Turn("assistant", string.Empty, "run_command"),
                Turn("user", "Result of tool 'run_command': exit 0"));

            Assert.Equal(0, EngineContext.DropTrailingEmptyTurns(history));
            Assert.Equal(4, history.Messages.Count);
        }

        [Fact]
        public void The_empty_turn_that_killed_the_run_is_dropped()
        {
            // The live shape: the model thought, emitted its tool call into the reasoning channel, and
            // left content empty. Sending this back is the 400.
            ChatHistory history = History(
                Turn("user", "Result of tool 'kb.py': configured state.md lines 1-120"),
                Turn("assistant", string.Empty));

            Assert.Equal(1, EngineContext.DropTrailingEmptyTurns(history));

            Assert.Single(history.Messages);
            Assert.Equal("user", history.Messages[0].Role);

            // And what is left cannot be refused: the last message is not an empty assistant turn.
            Assert.False(EngineContext.IsEmptyAssistantTurn(history.Messages[history.Messages.Count - 1]));
        }

        [Fact]
        public void Several_in_a_row_all_go()
        {
            ChatHistory history = History(
                Turn("user", "Result of tool 'kb.py': ..."),
                Turn("assistant", string.Empty),
                Turn("assistant", "   "));

            Assert.Equal(2, EngineContext.DropTrailingEmptyTurns(history));
            Assert.Single(history.Messages);
        }

        [Fact]
        public void Dropping_stops_at_the_first_real_turn()
        {
            // Only the TAIL is the model's newest reply. Anything earlier has been answered around
            // already, and rewriting the past is not this function's job.
            ChatHistory history = History(
                Turn("assistant", string.Empty),
                Turn("user", "That did not work: try another approach."),
                Turn("assistant", string.Empty));

            Assert.Equal(1, EngineContext.DropTrailingEmptyTurns(history));
            Assert.Equal(2, history.Messages.Count);
            Assert.Equal("user", history.Messages[1].Role);
        }

        [Fact]
        public void An_empty_history_is_not_a_crash()
        {
            Assert.Equal(0, EngineContext.DropTrailingEmptyTurns(History()));
            Assert.Equal(0, EngineContext.DropTrailingEmptyTurns(null));
        }
    }
}
