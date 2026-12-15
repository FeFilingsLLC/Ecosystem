using ES.Routine.Interfaces;
using ES.Routine.Manager;
using System.Collections.Generic;
using Xunit;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// The fan-out join's pure half: what a parent is TOLD about its children.
    ///
    /// ⚠️ This is the only thing a parent ever sees about its children — they have their own runs and their own
    /// values — so every test here is about one of the ways a child could be lost without anyone noticing.
    /// </summary>
    [Collection("routine")]
    public class FanOutJoinTests
    {
        static ChildOutcome Clean(string item, string result) =>
            new ChildOutcome() { Item = item, State = "done", Result = result };

        static ChildOutcome Failed(string item, string reason) =>
            new ChildOutcome() { Item = item, State = "failed", Reason = reason, Fallback = "Task |X| failed" };

        // ---- the block ----------------------------------------------------------

        [Fact]
        public void The_block_is_one_line_per_item()
        {
            List<ChildOutcome> children = new List<ChildOutcome>()
            {
                Clean("host-one", "CONFIRMED"),
                Clean("host-two", "CONFIRMED")
            };

            string block = FanOutJoin.Build(children, out int failed);

            Assert.Equal(0, failed);
            Assert.Equal(new[]
            {
                "host-one | done | CONFIRMED",
                "host-two | done | CONFIRMED"
            }, block.Split('\n'));
        }

        [Fact]
        public void A_child_that_failed_is_named_with_its_OWN_reason()
        {
            // The whole point of the block: a failure that is not in it is a digest that looks complete.
            List<ChildOutcome> children = new List<ChildOutcome>()
            {
                Clean("host-two", "CONFIRMED"),
                Failed("the inference host", "the host did not answer")
            };

            string block = FanOutJoin.Build(children, out int failed);

            Assert.Equal(1, failed);
            Assert.Contains("the inference host | failed | ⚠️ FAILED — the host did not answer", block);
        }

        [Fact]
        public void A_failure_with_no_reason_of_its_own_falls_back_to_the_history()
        {
            List<ChildOutcome> children = new List<ChildOutcome>()
            {
                new ChildOutcome() { Item = "x", State = "failed", Reason = "  ", Fallback = "Task |Run Run| failed" }
            };

            Assert.Contains("⚠️ FAILED — Task |Run Run| failed", FanOutJoin.Build(children, out _));
        }

        [Fact]
        public void A_child_that_answered_nothing_says_so_rather_than_nothing()
        {
            List<ChildOutcome> children = new List<ChildOutcome>() { Clean("host-two", "") };

            string block = FanOutJoin.Build(children, out int failed);

            Assert.Equal(0, failed);
            Assert.Contains(FanOutTape.EMPTY_NOTE, block);
        }

        [Fact]
        public void A_child_the_store_no_longer_has_is_named_as_missing_and_counts_as_failed()
        {
            // ⚠️ Waiting for a run that is gone is waiting for ever — so it counts as FINISHED (the parent must
            // make progress) and as NOT CLEAN (it is not something to gloss over).
            List<ChildOutcome> children = new List<ChildOutcome>() { new ChildOutcome() { Missing = true } };

            string block = FanOutJoin.Build(children, out int failed);

            Assert.Equal(1, failed);
            Assert.Contains("item 1 | missing |", block);
            Assert.Contains(FanOutTape.MISSING_MARK, block);
        }

        [Fact]
        public void A_child_with_no_item_name_is_numbered_rather_than_left_blank()
        {
            List<ChildOutcome> children = new List<ChildOutcome>()
            {
                new ChildOutcome() { State = "done", Result = "1" },
                new ChildOutcome() { State = "done", Result = "2" }
            };

            string block = FanOutJoin.Build(children, out _);

            Assert.Contains("item 1 | done | 1", block);
            Assert.Contains("item 2 | done | 2", block);
        }

        [Fact]
        public void A_value_with_a_newline_in_it_stays_ONE_line()
        {
            // ⚠️ A reader splits the block on lines. A value that carried a newline through would read as a
            // second child that does not exist.
            List<ChildOutcome> children = new List<ChildOutcome>()
            {
                Clean("host-two", "CONFIRMED\nsecond line\nthird")
            };

            string block = FanOutJoin.Build(children, out _);

            Assert.Single(block.Split('\n'));
            Assert.Contains("CONFIRMED ⏎ second line ⏎ third", block);
        }

        [Fact]
        public void A_skipped_child_is_not_a_failure()
        {
            // ⚠️ A skip is a child that finished and had nothing to do — treating it as a failure would make
            // EachOnFailure=Stop fire on a routine that is working correctly.
            List<ChildOutcome> children = new List<ChildOutcome>()
            {
                Clean("host-two", "ok"),
                new ChildOutcome() { Item = "host-four", State = "skipped", Fallback = "still [v] — nothing changed" }
            };

            string block = FanOutJoin.Build(children, out int failed);

            Assert.Equal(0, failed);
            Assert.Contains("host-four | skipped | nothing to do —", block);
            Assert.DoesNotContain(FanOutTape.FAILED_MARK, block);
        }

        [Fact]
        public void An_empty_list_is_an_empty_block_rather_than_a_crash()
        {
            Assert.Equal(string.Empty, FanOutJoin.Build(null, out int failed));
            Assert.Equal(0, failed);

            Assert.Equal(string.Empty, FanOutJoin.Build(new List<ChildOutcome>(), out failed));
            Assert.Equal(0, failed);
        }

        [Fact]
        public void The_block_is_the_same_every_time_it_is_built()
        {
            // ⚠️ The join is a SWEEP, so it can run twice. Building from the children (never appending) is what
            // makes that safe, and this is the pin for it.
            List<ChildOutcome> children = new List<ChildOutcome>()
            {
                Clean("a", "1"),
                Failed("b", "nope")
            };

            Assert.Equal(FanOutJoin.Build(children, out _), FanOutJoin.Build(children, out _));
        }

        // ---- the policy ---------------------------------------------------------

        [Fact]
        public void Only_Stop_turns_a_failed_child_into_a_failed_parent()
        {
            Assert.True(FanOutJoin.ShouldStop(FanOutTape.ONFAILURE_STOP, 1));
            Assert.False(FanOutJoin.ShouldStop(FanOutTape.ONFAILURE_CONTINUE, 1));

            // Nothing failed: nothing to stop for, however the step was written.
            Assert.False(FanOutJoin.ShouldStop(FanOutTape.ONFAILURE_STOP, 0));

            // No policy named at all is Continue, the documented default.
            Assert.False(FanOutJoin.ShouldStop(string.Empty, 1));
        }

        [Fact]
        public void The_summary_names_the_children_that_did_not_finish_cleanly()
        {
            List<ChildOutcome> children = new List<ChildOutcome>()
            {
                Clean("a", "1"),
                Failed("b", "nope"),
                new ChildOutcome() { Item = "c", State = "skipped", Fallback = "nothing to do" }
            };

            FanOutJoin.Build(children, out int failed);

            Assert.Equal(1, failed);
            Assert.Contains("2 of 3 child run(s) finished cleanly", FanOutJoin.Summary(children, failed));
            Assert.Contains("b", FanOutJoin.Summary(children, failed));
        }

        // ---- the contract between the three parties ----------------------------

        [Fact]
        public void The_two_on_failure_values_in_the_config_are_the_two_the_code_implements()
        {
            // ⚠️ The set decides what is OFFERED and what validation ACCEPTS; the join decides what WORKS. The
            // join reads these two, so a set that grew a third value would offer the owner something that
            // silently behaves like Continue.
            IDictionary<string, IList<string>> sets = RoutineValues.Defaults();

            Assert.Equal(new[] { FanOutTape.ONFAILURE_CONTINUE, FanOutTape.ONFAILURE_STOP },
                         sets["eachonfailure"]);
        }
    }
}