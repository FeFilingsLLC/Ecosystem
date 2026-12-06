using ES.Engine.Service;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The no-progress guard — the ceiling that stops a run whose model keeps producing the SAME turn.
    ///
    /// Seen live on 2026-10-08: `Qwen3.6-35B-A3B`, a MoE on the inference host, running Software I, II and III.
    /// Each agent's WORK was correct, and then the loop would not end. One re-issued the identical
    /// `git status` 40+ times — same command, same output, nothing changed; the other two repeated their
    /// final sentence verbatim, because the model does not emit the `Success` marker the loop's only
    /// clean exit hangs on. The owner stopped all three by hand.
    ///
    /// These pin the two halves of the rule and, just as importantly, the loop it must NOT stop: a build
    /// iterating on the SAME command, whose result changes each time, is the work this estate depends on
    /// most.
    /// </summary>
    public class EngineProgressTests
    {
        // ---- the fingerprint: what was asked for AND what came back --------------------------------

        [Fact]
        public void The_same_call_and_the_same_result_fingerprint_the_same()
        {
            Assert.Equal(
                AgentProgress.Signature("run_command(git status)", "## main...origin/main"),
                AgentProgress.Signature("run_command(git status)", "## main...origin/main"));
        }

        [Fact]
        public void A_different_result_is_a_different_turn()
        {
            // ⚠️ The rule this whole thing must not break: a build loop re-runs the same command after an
            // edit and gets a NEW error. Same call, different result — not a repeat.
            Assert.NotEqual(
                AgentProgress.Signature("run_command(dotnet build)", "error CS1002: ; expected"),
                AgentProgress.Signature("run_command(dotnet build)", "error CS1003: syntax error"));
        }

        [Fact]
        public void A_different_call_is_a_different_turn()
        {
            Assert.NotEqual(
                AgentProgress.Signature("run_command(git status)", "same"),
                AgentProgress.Signature("run_command(git log)", "same"));
        }

        [Fact]
        public void A_spoken_turn_uses_its_words()
        {
            Assert.NotEqual(
                AgentProgress.Signature("Task complete. Summary: ...", string.Empty),
                AgentProgress.Signature("Task complete. Summary: ... and one more thing.", string.Empty));
        }

        [Fact]
        public void Line_endings_and_surrounding_space_are_not_progress()
        {
            // A trailing newline differs byte-wise but is the same turn: the model has not done anything.
            Assert.Equal(
                AgentProgress.Signature("run_command(a)", "one\r\ntwo"),
                AgentProgress.Signature("run_command(a)", "one\ntwo"));

            Assert.Equal(
                AgentProgress.Signature(" run_command(a) ", " x "),
                AgentProgress.Signature("run_command(a)", "x"));
        }

        // ---- the run counter -----------------------------------------------------------------------

        [Fact]
        public void The_first_turn_is_a_run_of_one()
        {
            Assert.Equal(1, AgentProgress.Advance(0, null, "a"));
        }

        [Fact]
        public void A_repeat_advances_and_anything_else_resets_to_one()
        {
            Assert.Equal(2, AgentProgress.Advance(1, "a", "a"));
            Assert.Equal(3, AgentProgress.Advance(2, "a", "a"));
            Assert.Equal(1, AgentProgress.Advance(2, "a", "b"));
        }

        [Fact]
        public void A_run_of_distinct_turns_never_reaches_the_ceiling()
        {
            // The "a normal run is unchanged" pin, mirroring the empty-turn suite: an agent doing new
            // work on every turn cannot trip this guard, however long it runs.
            int run = 0;
            string last = null;

            for (int i = 0; i < 60; i++)
            {
                string signature = AgentProgress.Signature($"run_command(step {i})", $"result {i}");

                run = AgentProgress.Advance(run, last, signature);
                last = signature;

                Assert.True(run < AgentProgress.DEFAULT_REPEATED_TURNS);
            }
        }

        [Fact]
        public void Identical_turns_reach_the_ceiling_on_the_third()
        {
            int run = 0;
            string last = null;
            string signature = AgentProgress.Signature("run_command(git status)", "same");

            for (int i = 0; i < AgentProgress.DEFAULT_REPEATED_TURNS; i++)
            {
                run = AgentProgress.Advance(run, last, signature);
                last = signature;
            }

            Assert.True(run >= AgentProgress.DEFAULT_REPEATED_TURNS);
        }

        [Fact]
        public void A_build_loop_of_one_command_with_changing_errors_never_trips_it()
        {
            int run = 0;
            string last = null;

            for (int i = 0; i < 25; i++)
            {
                string signature = AgentProgress.Signature("run_command(dotnet build)", $"error CS{1000 + i}");

                run = AgentProgress.Advance(run, last, signature);
                last = signature;
            }

            Assert.Equal(1, run);
        }

        // ---- the owner-facing reason ---------------------------------------------------------------

        [Fact]
        public void The_reason_names_the_tool_and_the_clean_exit_it_never_took()
        {
            string reason = AgentProgress.StopReason(3, "run_command");

            Assert.Contains("run_command", reason);
            Assert.Contains(EngineTerminator.FINISH_TOOL, reason);
        }

        [Fact]
        public void The_reason_for_a_spoken_turn_says_reply_not_a_tool()
        {
            string reason = AgentProgress.StopReason(3, null);

            Assert.Contains("reply", reason);
        }

        // ---- the cycle rule: an ALTERNATION is as stuck as a repeat ---------------------------------
        //
        // ⚠️ The run-length rule above counts IDENTICAL turns IN A ROW, so it is blind to A,B,A,B however long
        // it goes on. Live, 2026-10-09: `kb-verifier` alternated `git log …` and `git diff …` about eighty
        // times — 212 events, six distinct commands — and only the step limit ended it. Same rule, wider block.

        [Fact]
        public void An_alternation_is_a_cycle()
        {
            var recent = new List<string> { "A", "B", "A", "B", "A", "B" };

            Assert.Equal(2, AgentProgress.RepeatedCycle(recent));
        }

        [Fact]
        public void Two_alternating_turns_are_not_yet_a_cycle()
        {
            // Half the evidence: a pattern starting is not a run that has stopped making progress.
            var recent = new List<string> { "A", "B", "A", "B" };

            Assert.Equal(0, AgentProgress.RepeatedCycle(recent));
        }

        [Fact]
        public void A_three_wide_cycle_is_seen_too()
        {
            var recent = new List<string> { "A", "B", "C", "A", "B", "C", "A", "B", "C" };

            Assert.Equal(3, AgentProgress.RepeatedCycle(recent));
        }

        [Fact]
        public void Work_that_is_not_a_cycle_is_left_alone()
        {
            // A build loop re-running the same command against a file that is changing: no two turns are the
            // same, so nothing here fires — the distinction this guard exists to keep.
            var recent = new List<string> { "A1", "B1", "A2", "B2", "A3", "B3" };

            Assert.Equal(0, AgentProgress.RepeatedCycle(recent));
        }

        [Fact]
        public void The_cycle_reason_names_the_turns_and_says_it_is_a_ceiling()
        {
            string reason = AgentProgress.CycleStopReason(2, "run_command, read_file");

            Assert.Contains("run_command, read_file", reason);
            Assert.Contains("2 turn(s)", reason);
            Assert.Contains("ceiling doing its job", reason);
        }

        [Fact]
        public void An_empty_history_is_not_a_cycle()
        {
            Assert.Equal(0, AgentProgress.RepeatedCycle(null));
            Assert.Equal(0, AgentProgress.RepeatedCycle(new List<string>()));
        }

        // ---- a run of spoken turns: the reason this exists ------------------------------------------
        //
        // A model that finishes the work and then ANSWERS, without calling `finish`, is not progress and
        // the loop re-prompts it. Its answer is rephrased each turn (the history is resent unchanged), so
        // the exact-text repeat guard above never fires and the run goes to the step ceiling. These pin
        // the count that closes it: one bare turn is a model thinking, two in a row is the end.

        [Fact]
        public void One_spoken_turn_is_not_the_end()
        {
            Assert.False(AgentProgress.SpokenTurnEndsRun(0));
            Assert.False(AgentProgress.SpokenTurnEndsRun(1));
        }

        [Fact]
        public void Two_spoken_turns_in_a_row_end_the_run()
        {
            Assert.True(AgentProgress.SpokenTurnEndsRun(2));
            Assert.True(AgentProgress.SpokenTurnEndsRun(3));
        }

        [Fact]
        public void The_spoken_reason_says_finish_was_not_called()
        {
            string reason = AgentProgress.SpokenTurnStopReason(2);

            Assert.Contains("2 turns in a row", reason);
            Assert.Contains(EngineTerminator.FINISH_TOOL, reason);
            Assert.Contains("no tool call", reason);
        }

        [Fact]
        public void A_rephrased_answer_is_not_the_same_turn()
        {
            // The point of the count: the exact-text guard cannot see this, which is why it is not the rule
            // that closes such a run.
            string first = AgentProgress.Signature("The task is complete.", string.Empty);
            string second = AgentProgress.Signature("All the work is finished.", string.Empty);

            Assert.NotEqual(first, second);
        }
    }
}
