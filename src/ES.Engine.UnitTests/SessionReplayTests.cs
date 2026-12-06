using System.Collections.Generic;
using System.Linq;
using ES.Engine.Service;
using ES.Proto.Chat;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// A stored conversation is not automatically a SENDABLE one, and continuing a thread is where that
    /// shows up.
    ///
    /// Two 400s, one invariant. A provider requires every `tool_calls` id on an assistant message to have a
    /// `tool` message answering it, immediately after:
    ///   * "messages with role 'tool' must have a 'tool_call_id'" — a tool result stored without its id
    ///     (SessionStore.Trim, field-by-field rebuild, fixed 2026-11-13);
    ///   * "An assistant message with 'tool_calls' must be followed by tool messages responding to each
    ///     'tool_call_id'" — a call that was never answered, which is every run that ended on `finish`,
    ///     because the terminator ends the run instead of being answered. Measured on the engine host 2026-11-16:
    ///     249 of 273 stored sessions, so EVERY finished thread refused to continue.
    ///
    /// These pin the repair, and just as importantly pin what it must NOT touch: a well-formed conversation,
    /// an answered call, and a durable tool result.
    /// </summary>
    public class SessionReplayTests
    {
        private static ChatMessage Assistant(string content, params string[] callIds)
        {
            var message = new ChatMessage { Role = "assistant", Content = content };

            foreach (string id in callIds)
            {
                message.ToolCalls.Add(new ToolCall
                {
                    Id = id,
                    Type = "function",
                    Function = new FunctionCall { Name = "run_command", Arguments = "{}" }
                });
            }

            return message;
        }

        private static ChatMessage Finish(string content, string callId)
        {
            var message = new ChatMessage { Role = "assistant", Content = content };

            message.ToolCalls.Add(new ToolCall
            {
                Id = callId,
                Type = "function",
                Function = new FunctionCall { Name = EngineTerminator.FINISH_TOOL, Arguments = "{\"result\":\"done\"}" }
            });

            return message;
        }

        private static ChatMessage Tool(string content, string toolCallId) =>
            new() { Role = "tool", Content = content, ToolCallId = toolCallId };

        private static ChatHistory History(params ChatMessage[] messages)
        {
            var history = new ChatHistory();

            history.Messages.Add(messages);

            return history;
        }

        [Fact]
        public void A_finished_run_loses_the_finish_call_so_the_thread_can_be_continued()
        {
            ChatHistory history = History(
                new ChatMessage { Role = "user", Content = "do the thing" },
                Assistant("Here is what I did.", "call_1"),
                Tool("exit 0", "call_1"),
                Finish("The card is in In Progress.", "call_finish"));

            SessionReplay.Report report = SessionReplay.Normalize(history);

            Assert.Equal(1, report.FinishCallsDropped);

            // The answer is kept as a plain assistant turn; only the call that could never be answered goes.
            ChatMessage last = history.Messages.Last();
            Assert.Equal("assistant", last.Role);
            Assert.Equal("The card is in In Progress.", last.Content);
            Assert.Empty(last.ToolCalls);
        }

        [Fact]
        public void A_run_that_died_mid_call_gets_an_honest_placeholder_not_a_silent_drop()
        {
            ChatHistory history = History(
                new ChatMessage { Role = "user", Content = "do the thing" },
                Assistant(string.Empty, "call_2"));

            SessionReplay.Report report = SessionReplay.Normalize(history);

            Assert.Equal(1, report.CallsAnsweredWithPlaceholder);

            // Three messages: user, the call, and the tool message that answers it — in that order.
            Assert.Equal(3, history.Messages.Count);
            Assert.Equal("tool", history.Messages[2].Role);
            Assert.Equal("call_2", history.Messages[2].ToolCallId);
            Assert.Equal(SessionReplay.PLACEHOLDER, history.Messages[2].Content);
        }

        [Fact]
        public void A_long_tool_result_that_lost_its_id_takes_the_id_of_the_call_before_it()
        {
            ChatHistory history = History(
                new ChatMessage { Role = "user", Content = "do the thing" },
                Assistant(string.Empty, "call_3"),
                Tool("a very long output ...", string.Empty));

            SessionReplay.Report report = SessionReplay.Normalize(history);

            Assert.Equal(1, report.ToolMessagesRepaired);
            Assert.Equal("call_3", history.Messages[2].ToolCallId);
            Assert.Equal(3, history.Messages.Count);
        }

        [Fact]
        public void An_orphan_tool_message_is_dropped_because_no_provider_will_accept_it()
        {
            ChatHistory history = History(
                new ChatMessage { Role = "user", Content = "do the thing" },
                Tool("an answer to a question nobody asked", "call_nowhere"));

            SessionReplay.Report report = SessionReplay.Normalize(history);

            Assert.Equal(1, report.MessagesDropped);
            Assert.Single(history.Messages);
            Assert.Equal("user", history.Messages[0].Role);
        }

        [Fact]
        public void A_well_formed_conversation_is_left_exactly_as_it_was()
        {
            ChatHistory history = History(
                new ChatMessage { Role = "system", Content = "you are an agent" },
                new ChatMessage { Role = "user", Content = "do the thing" },
                Assistant(string.Empty, "call_4"),
                Tool("exit 0", "call_4"),
                Assistant("All done."),
                new ChatMessage { Role = "user", Content = "carry on" });

            var before = history.Messages.Select(m => m.ToString()).ToList();

            SessionReplay.Report report = SessionReplay.Normalize(history);

            Assert.False(report.Changed);
            Assert.Equal(before, history.Messages.Select(m => m.ToString()).ToList());
        }

        [Fact]
        public void An_empty_assistant_turn_is_dropped_and_a_finish_only_turn_becomes_the_answer()
        {
            ChatHistory history = History(
                new ChatMessage { Role = "user", Content = "do the thing" },
                new ChatMessage { Role = "assistant", Content = "   " },
                Finish("finished cleanly", "call_5"));

            SessionReplay.Normalize(history);

            // The blank turn is gone; the finish turn survives as a plain assistant answer.
            Assert.Equal(2, history.Messages.Count);
            Assert.Equal("user", history.Messages[0].Role);
            Assert.Equal("finished cleanly", history.Messages[1].Content);
            Assert.Empty(history.Messages[1].ToolCalls);
        }

        [Fact]
        public void A_call_that_was_answered_after_an_interleaved_user_turn_is_still_repaired()
        {
            // The order a provider refuses: the answer is not immediately after the call. The repair puts a
            // placeholder where the answer should have been, so the turns after it stay valid.
            ChatHistory history = History(
                new ChatMessage { Role = "user", Content = "do the thing" },
                Assistant(string.Empty, "call_6"),
                new ChatMessage { Role = "user", Content = "are you there?" });

            SessionReplay.Report report = SessionReplay.Normalize(history);

            Assert.Equal(1, report.CallsAnsweredWithPlaceholder);
            Assert.Equal("tool", history.Messages[2].Role);
            Assert.Equal("call_6", history.Messages[2].ToolCallId);
            Assert.Equal("user", history.Messages[3].Role);
        }
    }
}
