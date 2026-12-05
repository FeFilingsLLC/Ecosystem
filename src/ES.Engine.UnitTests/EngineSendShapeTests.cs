using ES.Engine.Service;
using ES.Proto.Chat;
using System.Collections.Generic;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The shape of the message list the engine SENDS.
    ///
    /// A message list is an input, and this backend imposes rules on it that nothing had written down. All
    /// three were found by runs dying on the live backend, each one only after the previous fix let a run get
    /// far enough to reach it:
    ///
    ///   1. an assistant turn with neither content nor a tool call  → 400 "…must contain either 'content' or 'tool_calls'!"
    ///   2. a `system` message that is not at the very front        → 500 "System message must be at the beginning."
    ///   3. a list ending with two or more assistant turns          → 400 "Cannot have 2 or more assistant messages at the end of the list."
    ///
    /// `EngineContext.ForSending` owns all three at the boundary, so a future code path that builds a history
    /// cannot reintroduce one quietly. These pin the rules, and pin that a healthy history is left alone.
    /// </summary>
    public class EngineSendShapeTests
    {
        static ChatMessage Msg(string role, string content, params string[] toolNames)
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

        static bool IsAssistant(ChatMessage m) =>
            m != null && string.Equals(m.Role, "assistant", System.StringComparison.OrdinalIgnoreCase);

        /// <summary>Every rule the backend enforces, checked on the list as it would go out.</summary>
        static List<string> Violations(ChatHistory wire)
        {
            List<string> found = new List<string>();
            bool seenSomethingElse = false;

            foreach (ChatMessage m in wire.Messages)
            {
                if (EngineContext.IsEmptyAssistantTurn(m))
                    found.Add("an assistant turn with neither content nor a tool call");

                if (string.Equals(m.Role, "system", System.StringComparison.OrdinalIgnoreCase))
                {
                    if (seenSomethingElse)
                        found.Add("a system message after a non-system one");
                }
                else
                {
                    seenSomethingElse = true;
                }
            }

            int n = wire.Messages.Count;

            if (n >= 2 && IsAssistant(wire.Messages[n - 1]) && IsAssistant(wire.Messages[n - 2]))
                found.Add("a list ending with two or more assistant turns");

            return found;
        }

        static string Order(ChatHistory h)
        {
            List<string> roles = new List<string>();

            foreach (ChatMessage m in h.Messages)
                roles.Add(m.Role);

            return string.Join(",", roles);
        }

        // ---- rule 2: system messages first ------------------------------------

        [Fact]
        public void A_system_message_in_the_middle_is_moved_to_the_front()
        {
            // Why rule 2 exists at all: the compaction's summary used to be a `system` message landed
            // mid-list, and the backend refused the whole request. A stray system message is hoisted, because
            //   system, user, system, user  -> 500          system, system, user, user -> 200
            //
            // ⚠️ This is now a DEFENCE, not the fix. The summary itself travels as an assistant turn (see
            // The_summary_travels_as_an_assistant_turn), so it is never hoisted and never leaps in front of
            // the ask. Reachability below describes the old shape on purpose: the repair must still hold for
            // any other code path that puts a system message late.
            ChatHistory history = History(
                Msg("system", "You are the CTO."),
                Msg("user", "Do the thing."),
                Msg("system", "a system message that arrived late"),
                Msg("user", "Continue."));

            ChatHistory wire = EngineContext.ForSending(history);

            Assert.Equal("system,system,user,user", Order(wire));
            Assert.Contains("arrived late", wire.Messages[1].Content);
            Assert.Equal("Do the thing.", wire.Messages[2].Content);
        }

        [Fact]
        public void A_leading_system_block_keeps_its_order()
        {
            ChatHistory history = History(
                Msg("system", "prompt"),
                Msg("system", "memory"),
                Msg("system", "skills"),
                Msg("user", "ask"));

            Assert.Equal("system,system,system,user", Order(EngineContext.ForSending(history)));
        }

        // ---- rule 1: no empty assistant turn ----------------------------------

        [Fact]
        public void An_empty_assistant_turn_is_dropped_on_the_way_out()
        {
            ChatHistory history = History(
                Msg("user", "Result of tool 'x': done"),
                Msg("assistant", "   "));

            ChatHistory wire = EngineContext.ForSending(history);

            Assert.Single(wire.Messages);
            Assert.Equal("user", wire.Messages[0].Role);
        }

        // ---- rule 3: no trailing run of assistant turns -----------------------

        [Fact]
        public void Two_assistant_turns_at_the_end_become_one()
        {
            // Reachable by the loop ALONE: a step with no tool call appends nothing, so the next reply's
            // turn lands straight after the last one.
            ChatHistory history = History(
                Msg("user", "ask"),
                Msg("assistant", "first reply"),
                Msg("assistant", "second reply"));

            ChatHistory wire = EngineContext.ForSending(history);

            Assert.Equal("user,assistant", Order(wire));

            // Merged, not dropped: both halves are still there.
            Assert.Contains("first reply", wire.Messages[1].Content);
            Assert.Contains("second reply", wire.Messages[1].Content);
        }

        [Fact]
        public void A_whole_trailing_run_collapses_and_keeps_its_tool_calls()
        {
            ChatHistory history = History(
                Msg("user", "ask"),
                Msg("assistant", "one"),
                Msg("assistant", "two"),
                Msg("assistant", "three", "run_command"));

            ChatHistory wire = EngineContext.ForSending(history);

            Assert.Equal("user,assistant", Order(wire));
            Assert.Contains("one", wire.Messages[1].Content);
            Assert.Contains("three", wire.Messages[1].Content);

            // The tool call came across — merging must not lose the only record of a call that ran.
            Assert.Single(wire.Messages[1].ToolCalls);
            Assert.Equal("run_command", wire.Messages[1].ToolCalls[0].Function.Name);
        }

        [Fact]
        public void A_single_assistant_turn_at_the_end_is_left_alone()
        {
            ChatHistory history = History(
                Msg("user", "ask"),
                Msg("assistant", "one"));

            ChatHistory wire = EngineContext.ForSending(history);

            Assert.Equal("user,assistant", Order(wire));
            Assert.Equal("one", wire.Messages[1].Content);
        }

        [Fact]
        public void Assistant_turns_in_the_middle_are_not_rewritten()
        {
            // The backend tolerates them elsewhere, and a repair nobody asked for is its own risk.
            ChatHistory history = History(
                Msg("user", "ask"),
                Msg("assistant", "one"),
                Msg("assistant", "two"),
                Msg("user", "result"),
                Msg("assistant", "three"));

            Assert.Equal("user,assistant,assistant,user,assistant", Order(EngineContext.ForSending(history)));
        }

        // ---- a healthy history is untouched ----------------------------------

        [Fact]
        public void A_well_formed_history_comes_back_identical()
        {
            ChatHistory history = History(
                Msg("system", "prompt"),
                Msg("system", "memory"),
                Msg("user", "ask"),
                Msg("assistant", string.Empty, "run_command"),
                Msg("user", "Result of tool 'run_command': exit 0"),
                Msg("assistant", "Success"));

            ChatHistory wire = EngineContext.ForSending(history);

            Assert.Equal(Order(history), Order(wire));
            Assert.Equal(history.Messages.Count, wire.Messages.Count);
            Assert.Empty(Violations(wire));
        }

        [Fact]
        public void The_engines_own_history_is_not_mutated()
        {
            // This is a transport concern: the session record should hold what the model actually produced.
            ChatHistory history = History(
                Msg("system", "prompt"),
                Msg("user", "ask"),
                Msg("system", "a mid-list system message"),
                Msg("assistant", string.Empty),
                Msg("assistant", "kept"));

            EngineContext.ForSending(history);

            Assert.Equal("system,user,system,assistant,assistant", Order(history));
            Assert.Equal(5, history.Messages.Count);
        }

        // ---- the whole class, in one property test ---------------------------

        [Fact]
        public void Nothing_that_can_be_built_comes_out_violating_a_rule()
        {
            ChatHistory history = History(
                Msg("system", "prompt"),
                Msg("user", "ask"),
                Msg("system", "mid-list system"),
                Msg("assistant", string.Empty),
                Msg("assistant", "a"),
                Msg("user", "result"),
                Msg("assistant", "b"),
                Msg("assistant", "c"),
                Msg("assistant", "d"));

            ChatHistory wire = EngineContext.ForSending(history);

            Assert.Empty(Violations(wire));
            Assert.Equal(9 - 1 /* empty */ - 2 /* merged */, wire.Messages.Count);
        }

        [Fact]
        public void Nothing_at_all_is_not_a_crash()
        {
            Assert.Empty(EngineContext.ForSending(null).Messages);
            Assert.Empty(EngineContext.ForSending(History()).Messages);
        }

        // ---- the summary's role, which is what rule 2 forced ----------------

        [Fact]
        public void The_summary_travels_as_an_assistant_turn()
        {
            // It was a `system` message. A system message must be at the very front on this backend, and the
            // summary belongs AFTER the ask (it describes work done after it) — so the role had to move.
            // Still not the owner's channel, and still headed so it cannot read as an instruction.
            ChatMessage summary = EngineContext.BuildSummaryMessage("the work", 33);

            Assert.Equal("assistant", summary.Role);
            Assert.Contains("Earlier in this thread", summary.Content);
            Assert.Contains("not a new instruction", summary.Content);
        }
    }
}
