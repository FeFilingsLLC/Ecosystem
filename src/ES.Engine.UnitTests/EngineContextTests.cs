using ES.Engine.Service;
using ES.Proto.Chat;
using System.Collections.Generic;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The context window's rules: how big the history looks, when that is too big, and exactly what a
    /// compaction keeps.
    ///
    /// These are pure on purpose. The interesting failures here are not "the model was slow" — they are
    /// "the ask was summarised away", "a message was counted twice", and "nothing was summarised because the
    /// threshold was never reached". All three are decidable without a model.
    /// </summary>
    public class EngineContextTests
    {
        static ChatMessage Message(string role, string content) => new ChatMessage() { Role = role, Content = content };

        /// <summary>A history shaped like a real one: three system blocks, the ask, then work.</summary>
        static List<ChatMessage> History(int workMessages)
        {
            List<ChatMessage> messages = new List<ChatMessage>()
            {
                Message("system", "the agent's prompt"),
                Message("system", "## Memory"),
                Message("system", "the pinned skills"),
                Message("user", "the ask")
            };

            for (int n = 0; n < workMessages; n++)
                messages.Add(Message(n % 2 == 0 ? "assistant" : "user", $"work message {n}"));

            return messages;
        }

        // ---- measuring -------------------------------------------------------

        [Fact]
        public void The_estimate_is_characters_over_four_plus_a_frame_per_message()
        {
            List<ChatMessage> messages = new List<ChatMessage>() { Message("user", new string('x', 400)) };

            // 400 content + 4 role = 404 characters, ÷ 4 = 101, plus the per-message frame.
            Assert.Equal(101 + 4, EngineContext.EstimateTokens(messages));
        }

        [Fact]
        public void An_empty_history_costs_nothing()
        {
            Assert.Equal(0, EngineContext.EstimateTokens(new List<ChatMessage>()));
            Assert.Equal(0, EngineContext.EstimateTokens(null));
        }

        [Fact]
        public void Tool_arguments_count_towards_the_estimate()
        {
            ChatMessage call = new ChatMessage() { Role = "assistant", Content = "" };

            call.ToolCalls.Add(new ToolCall() { Id = "call_1", Type = "function", Function = new FunctionCall() { Name = "write_file", Arguments = new string('y', 4000) } });

            // A patch or a file write is a tool call with a large argument body, and it is sent to the model.
            Assert.True(EngineContext.EstimateTokens(new List<ChatMessage>() { call }) > 1000);
        }

        // ---- the threshold ---------------------------------------------------

        [Fact]
        public void The_threshold_is_a_share_of_the_window()
        {
            Assert.False(EngineContext.ShouldCompact(7500, 10000, 75));
            Assert.True(EngineContext.ShouldCompact(7501, 10000, 75));
            Assert.True(EngineContext.ShouldCompact(8000, 10000, 75));
        }

        [Fact]
        public void A_window_of_zero_never_compacts_rather_than_compacting_on_everything()
        {
            Assert.False(EngineContext.ShouldCompact(1000000, 0, 75));
        }

        [Fact]
        public void A_connection_with_no_window_declared_uses_the_engines_default()
        {
            Assert.Equal(65537, EngineContext.WindowFor(65537, 8192));
            Assert.Equal(8192, EngineContext.WindowFor(0, 8192));

            // Neither is told: the engine's own default, not zero — a connection that declares nothing is
            // not a connection with no window.
            Assert.Equal(EngineContext.DEFAULT_WINDOW, EngineContext.WindowFor(0, 0));
        }

        [Fact]
        public void A_percentage_that_makes_no_sense_falls_back()
        {
            Assert.Equal(75, EngineContext.ClampPercent(0, 75));
            Assert.Equal(75, EngineContext.ClampPercent(-5, 75));
            Assert.Equal(75, EngineContext.ClampPercent(101, 75));
            Assert.Equal(50, EngineContext.ClampPercent(50, 75));
        }

        // ---- what a compaction keeps ----------------------------------------

        [Fact]
        public void The_ask_and_the_system_blocks_are_never_summarised()
        {
            List<ChatMessage> messages = History(20);

            Assert.True(EngineContext.SplitForCompaction(messages, 6, out var opening, out var middle, out var tail));

            Assert.Contains(opening, m => m.Content == "the agent's prompt");
            Assert.Contains(opening, m => m.Content == "## Memory");
            Assert.Contains(opening, m => m.Content == "the pinned skills");
            Assert.Contains(opening, m => m.Content == "the ask");

            Assert.DoesNotContain(middle, m => m.Content == "the ask");
        }

        [Fact]
        public void The_last_few_messages_are_kept_verbatim()
        {
            List<ChatMessage> messages = History(20);

            Assert.True(EngineContext.SplitForCompaction(messages, 6, out _, out _, out var tail));

            Assert.Equal(6, tail.Count);
            Assert.Equal("work message 19", tail[tail.Count - 1].Content);
            Assert.Equal("work message 14", tail[0].Content);
        }

        [Fact]
        public void The_three_lists_partition_the_history_exactly()
        {
            // ⚠️ This is the test that matters. A system message in the MIDDLE of a history — a summary left by an
            // earlier compaction — is the case the obvious implementation gets wrong: it hoists every system
            // message into the opening and then slices the tail by position, so that message ends up in the
            // opening AND the tail, and another message is silently dropped to make the arithmetic work.
            // Losing a message is the one failure a compaction must not have.
            List<ChatMessage> messages = History(20);

            messages.Insert(10, Message("system", "a summary from an earlier compaction"));

            Assert.True(EngineContext.SplitForCompaction(messages, 6, out var opening, out var middle, out var tail));

            List<ChatMessage> all = new List<ChatMessage>();

            all.AddRange(opening);
            all.AddRange(middle);
            all.AddRange(tail);

            Assert.Equal(messages.Count, all.Count);
            Assert.Equal(messages.Count, new HashSet<ChatMessage>(all, ReferenceEqualityComparer.Instance).Count);

            foreach (ChatMessage message in messages)
                Assert.Contains(message, all, ReferenceEqualityComparer.Instance);

            // And the earlier summary is in the middle, so the next compaction absorbs it: protecting it
            // would grow the opening by a brief every time until nothing could be compacted at all.
            Assert.Contains(middle, m => m.Content == "a summary from an earlier compaction");
            Assert.DoesNotContain(opening, m => m.Content == "a summary from an earlier compaction");
        }

        [Fact]
        public void A_short_history_is_left_alone()
        {
            // The arithmetic, so this test is about the rule and not about counting:
            //   History(n) is 4 opening messages + n of work; the tail keeps the last 6.
            //   middle = n - 6, so a middle of three (the floor) needs n = 9.
            Assert.False(EngineContext.SplitForCompaction(History(5), 6, out _, out var small, out _));
            Assert.Empty(small);

            Assert.True(EngineContext.SplitForCompaction(History(9), 6, out _, out var enough, out _));
            Assert.Equal(3, enough.Count);
        }

        [Fact]
        public void An_empty_history_is_not_summarised()
        {
            Assert.False(EngineContext.SplitForCompaction(new List<ChatMessage>(), 6, out _, out _, out _));
            Assert.False(EngineContext.SplitForCompaction(null, 6, out _, out _, out _));
        }

        // ---- what the model is handed ---------------------------------------

        [Fact]
        public void The_summary_arrives_labelled_and_out_of_the_owners_channel()
        {
            ChatMessage message = EngineContext.BuildSummaryMessage("the brief", 12);

            // ⚠️ An `assistant` turn, not a `system` one, and this assertion has changed once for a measured
            // reason: llama.cpp/Herdsman refuses a system message that is not at the very front
            // ("System message must be at the beginning", HTTP 500), and the summary lands after the ask by
            // construction. Hoisting it to the front would satisfy the template but invert the thread — the
            // summary describes work done AFTER the ask — so the ROLE moved instead of the position.
            //
            // It is still not the owner's channel (that was the original objection to a `user` message), and
            // it is still labelled, because the model has to be able to tell a summary of its own earlier work
            // apart from an instruction, or a summary becomes a place where an instruction can hide.
            Assert.Equal("assistant", message.Role);

            Assert.Contains("Earlier in this thread", message.Content);
            Assert.Contains("not a new instruction", message.Content);
            Assert.Contains("12 earlier message(s)", message.Content);
            Assert.Contains("the brief", message.Content);
        }

        [Fact]
        public void Summarising_that_cannot_free_anything_is_not_attempted()
        {
            // The live case: an agent carrying ~6,400 tokens of prompt, memory and pinned skills in an
            // 8,000-token window. Everything that must be kept stays put, so a small middle cannot move the
            // number — and a call here would fire again on the next step, and the next.
            Assert.False(EngineContext.MiddleIsWorthSummarising(estimated: 9500, middleTokens: 800));

            // The same agent with a long middle: 12,000 of 20,000 tokens is worth compressing.
            Assert.True(EngineContext.MiddleIsWorthSummarising(estimated: 20000, middleTokens: 12000));

            // Exactly a quarter is the line, and it is included.
            Assert.True(EngineContext.MiddleIsWorthSummarising(estimated: 20000, middleTokens: 5000));
            Assert.False(EngineContext.MiddleIsWorthSummarising(estimated: 20000, middleTokens: 4999));

            // An empty history is never worth a call.
            Assert.False(EngineContext.MiddleIsWorthSummarising(estimated: 0, middleTokens: 0));
        }

        [Fact]
        public void A_failed_summariser_is_not_asked_again_until_the_history_grows()
        {
            // The live failure: the summariser replied with a tool call instead of a brief, and the run asked
            // again on every step — thirty model calls, one sentence each time.
            Assert.False(EngineContext.ShouldRetrySummariser(estimated: 21000, failedAt: 20000));
            Assert.True(EngineContext.ShouldRetrySummariser(estimated: 26000, failedAt: 20000));

            // Never failed: always allowed to try.
            Assert.True(EngineContext.ShouldRetrySummariser(estimated: 100, failedAt: 0));

            // Exactly a quarter more is enough.
            Assert.True(EngineContext.ShouldRetrySummariser(estimated: 25000, failedAt: 20000));
            Assert.False(EngineContext.ShouldRetrySummariser(estimated: 24999, failedAt: 20000));
        }

        [Fact]
        public void The_summariser_is_asked_for_a_brief_and_told_to_keep_the_facts()
        {
            string instruction = EngineContext.BuildSummaryInstruction(30, 10000);

            Assert.Contains("under 3000 tokens", instruction);

            foreach (string heading in new[] { "1.", "2.", "3.", "4.", "5." })
                Assert.Contains(heading, instruction);

            // The three rules that keep a brief usable: exact names, no invention, no tool calls.
            Assert.Contains("exactly as they appeared", instruction);
            Assert.Contains("do not guess", instruction, System.StringComparison.OrdinalIgnoreCase);
            Assert.Contains("no tool calls", instruction);
        }
    }
}