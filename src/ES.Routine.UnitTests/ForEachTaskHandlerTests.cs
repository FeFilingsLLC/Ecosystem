using ES.Routine.Interfaces;
using ES.Routine.Manager;
using ES.Routine.TaskHandlers.ForEachTask;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// ForEach Over: the routine learns to repeat.
    ///
    /// ⚠️ The handler declares; the RUNNER starts and joins. So these tests are about what the handler declares
    /// and what it refuses — the join's own rules are in <see cref="FanOutJoinTests"/>.
    /// </summary>
    [Collection("routine")]
    public class ForEachTaskHandlerTests
    {
        static readonly ForEachTaskHandler Handler = new ForEachTaskHandler();

        // ---- what the runner needs ----------------------------------------------

        [Fact]
        public void Empty_list_can_continue_to_the_next_step_when_asked()
        {
            Configuration empty = Tape("EachItemsKey", "ReadyIssues", "ReadyIssues", "", "EachRoutine", "Implement",
                                       "EachEmpty", "Continue");

            Assert.True(Handler.ExecuteTask("ForEach Over", empty));
            Assert.Equal("0", Value(empty, FanOutTape.COUNT_KEY));
            Assert.False(Handler.TryGetSkip("ForEach Over", empty, out _));
            Assert.False(Handler.TryGetChildren("ForEach Over", empty, out _));
        }

        [Fact]
        public void Items_can_come_from_a_run_value_and_an_empty_list_skips()
        {
            Configuration tape = Tape("EachItemsKey", "PendingIssues", "PendingIssues", "56,57", "EachRoutine", "R");
            Assert.True(Handler.ExecuteTask("ForEach Over", tape));
            Assert.Equal("2", Value(tape, FanOutTape.COUNT_KEY));
            Assert.True(Handler.TryGetChildren("ForEach Over", tape, out IList<RoutineDispatchRequest> children));
            Assert.Equal(2, children.Count);
            Assert.Equal("56", RunTape.Get(children[0].Payload, "Item"));

            Configuration empty = Tape("EachItemsKey", "PendingIssues", "PendingIssues", "", "EachRoutine", "R");
            Assert.True(Handler.ExecuteTask("ForEach Over", empty));
            Assert.Equal("0", Value(empty, FanOutTape.COUNT_KEY));
            Assert.True(Handler.TryGetSkip("ForEach Over", empty, out string note));
            Assert.Contains("nothing pending", note);
            Assert.False(Handler.TryGetChildren("ForEach Over", empty, out _));
        }

        [Fact]
        public void It_records_what_the_runner_needs_to_start_and_join()
        {
            Configuration tape = Tape("EachItems", "a,b,c", "EachRoutine", "KB Verify One Host",
                                      "EachCarry", "HostName", "EachResultKey", "KbVerifyResult");

            Assert.True(Handler.ExecuteTask("ForEach Over", tape));

            // The count is what the parent's history talks about and what the join reports against.
            Assert.Equal("3", Value(tape, FanOutTape.COUNT_KEY));

            // ⚠️ The two names travel on the tape because the RUNNER reads them back: it binds the item under
            // EachCarry, and it reads the child's answer from EachResultKey.
            Assert.Equal("HostName", Value(tape, FanOutTape.CARRY_PARAM));
            Assert.Equal("KbVerifyResult", Value(tape, FanOutTape.RESULT_KEY_PARAM));
        }

        [Fact]
        public void One_request_per_item_carrying_the_item_and_NOTHING_else()
        {
            // ⚠️ A child that inherited this run's values would make "which values does a child have" a question
            // without an answer — the same rule a Route dispatch follows.
            Configuration tape = Tape("EachItems", "host-one,host-two", "EachRoutine", "KB Verify One Host",
                                      "EachCarry", "HostName", "SomeOtherValue", "the parent's business");

            Assert.True(Handler.TryGetChildren("ForEach Over", tape, out IList<RoutineDispatchRequest> children));

            Assert.Equal(2, children.Count);
            Assert.All(children, c => Assert.Equal("KB Verify One Host", c.Routine));

            Assert.Equal("host-one", RunTape.Get(children[0].Payload, "HostName"));
            Assert.Equal("host-two", RunTape.Get(children[1].Payload, "HostName"));

            // One key each: the item, and nothing of the parent's.
            Assert.All(children, c => Assert.Single(c.Payload.Pairs));
            Assert.DoesNotContain(children[0].Payload.Pairs, p => p.Key == "SomeOtherValue");

            // The reason is for the parent's history, so it names the item.
            Assert.Contains("host-one", children[0].Reason);
        }

        [Fact]
        public void The_item_is_bound_under_the_name_the_routine_chose()
        {
            Configuration tape = Tape("EachItems", "x", "EachRoutine", "R", "EachCarry", "HostName");

            Assert.True(Handler.TryGetChildren("ForEach Over", tape, out IList<RoutineDispatchRequest> children));

            Assert.Equal("x", RunTape.Get(children[0].Payload, "HostName"));
            Assert.Equal(string.Empty, RunTape.Get(children[0].Payload, "Item"));
        }

        [Fact]
        public void The_defaults_are_Item_and_Result()
        {
            Configuration tape = Tape("EachItems", "x", "EachRoutine", "R");

            Assert.True(Handler.ExecuteTask("ForEach Over", tape));

            Assert.Equal(FanOutTape.DEFAULT_CARRY, Value(tape, FanOutTape.CARRY_PARAM));
            Assert.Equal(FanOutTape.DEFAULT_RESULT_KEY, Value(tape, FanOutTape.RESULT_KEY_PARAM));

            Assert.True(Handler.TryGetChildren("ForEach Over", tape, out IList<RoutineDispatchRequest> children));
            Assert.Equal("x", RunTape.Get(children[0].Payload, FanOutTape.DEFAULT_CARRY));
        }

        [Fact]
        public void Semicolons_separate_items_too_and_blank_entries_are_ignored()
        {
            Configuration tape = Tape("EachItems", "a, b ;; c,", "EachRoutine", "R");

            Assert.True(Handler.ExecuteTask("ForEach Over", tape));
            Assert.Equal("3", Value(tape, FanOutTape.COUNT_KEY));
        }

        // ---- defects are not answers -------------------------------------------

        [Fact]
        public void A_missing_item_list_is_a_defect()
        {
            Configuration tape = Tape("EachRoutine", "R");

            Assert.False(Handler.ExecuteTask("ForEach Over", tape));
            Assert.Contains("EachItems", Value(tape, "RunMessage"));

            // And nothing is started from a step that could not read its list.
            Assert.False(Handler.TryGetChildren("ForEach Over", tape, out IList<RoutineDispatchRequest> children));
            Assert.Empty(children);
        }

        [Fact]
        public void A_list_longer_than_the_ceiling_is_refused_BEFORE_anything_starts()
        {
            // ⚠️ The ceiling exists so an unexpectedly huge list does not start a hundred runs unattended. It is
            // checked here rather than at the join because nothing should be started that the author did not
            // sanction — a step that refuses before starting is the only version that leaves nothing behind.
            Configuration tape = Tape("EachItems", "a,b,c,d,e", "EachRoutine", "R", "EachMax", "3");

            Assert.False(Handler.ExecuteTask("ForEach Over", tape));

            Assert.Contains("5 items", Value(tape, "RunMessage"));
            Assert.Contains("3", Value(tape, "RunMessage"));
            Assert.Contains("EachMax", Value(tape, "RunMessage"));

            Assert.False(Handler.TryGetChildren("ForEach Over", tape, out IList<RoutineDispatchRequest> children));
            Assert.Empty(children);
        }

        [Fact]
        public void The_ceiling_can_be_raised_deliberately()
        {
            Configuration tape = Tape("EachItems", "a,b,c,d,e", "EachRoutine", "R", "EachMax", "5");

            Assert.True(Handler.ExecuteTask("ForEach Over", tape));

            Assert.True(Handler.TryGetChildren("ForEach Over", tape, out IList<RoutineDispatchRequest> children));
            Assert.Equal(5, children.Count);
        }

        [Fact]
        public void A_ceiling_that_is_not_a_positive_number_falls_back_to_the_default()
        {
            // The step still runs — a typo in a ceiling must not stop the work — but it is said out loud.
            Configuration tape = Tape("EachItems", "a", "EachRoutine", "R", "EachMax", "lots");

            Assert.True(Handler.ExecuteTask("ForEach Over", tape));
            Assert.Equal("1", Value(tape, FanOutTape.COUNT_KEY));
        }

        [Fact]
        public void A_missing_routine_is_a_defect()
        {
            Configuration tape = Tape("EachItems", "a,b");

            Assert.False(Handler.ExecuteTask("ForEach Over", tape));
            Assert.Contains("EachRoutine", Value(tape, "RunMessage"));

            Assert.False(Handler.TryGetChildren("ForEach Over", tape, out IList<RoutineDispatchRequest> children));
            Assert.Empty(children);
        }

        // ---- parking ------------------------------------------------------------

        [Fact]
        public void It_parks_the_run_with_a_backstop_and_says_what_it_waits_for()
        {
            // ⚠️ The time is a BACKSTOP: the runner's join wakes this run as soon as the last child finishes. It
            // exists so a parent whose children were lost still moves on and fails loudly at the next step.
            Configuration tape = Tape("EachItems", "a,b,c", "EachRoutine", "R");
            DateTime now = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);

            Assert.True(Handler.TryGetResumeAt("ForEach Over", tape, now, out DateTime resumeAt, out string note));

            Assert.Equal(now.AddMinutes(60), resumeAt);
            Assert.Contains("3", note);
            Assert.Contains("child run", note);
        }

        [Fact]
        public void It_does_not_park_a_step_that_cannot_read_its_list()
        {
            Configuration tape = Tape("EachRoutine", "R");

            Assert.False(Handler.TryGetResumeAt("ForEach Over", tape, DateTime.UtcNow, out _, out _));
        }

        [Fact]
        public void It_ignores_another_step()
        {
            Configuration tape = Tape("EachItems", "a", "EachRoutine", "R");

            Assert.False(Handler.TryGetChildren("Collect Into", tape, out IList<RoutineDispatchRequest> children));
            Assert.Empty(children);

            Assert.False(Handler.TryGetResumeAt("Collect Into", tape, DateTime.UtcNow, out _, out _));
        }

        // ---- the declaration the console draws ---------------------------------

        [Fact]
        public void The_declaration_says_what_every_parameter_is_for()
        {
            IList<TaskParameter> declared = Handler.ParametersForCliArg["Over"];

            Assert.Equal(new[] { "EachItems", "EachItemsKey", "EachEmpty", "EachRoutine", "EachCarry", "EachResultKey", "EachMax",
                                 "EachOnFailure" },
                         declared.Where(p => p.Direction != TaskParameterDirection.Out).Select(p => p.Name));

            Assert.Equal(new[] { FanOutTape.COUNT_KEY },
                         declared.Where(p => p.Direction == TaskParameterDirection.Out).Select(p => p.Name));

            // ⚠️ A Reference to the routines the manager can resolve, so a routine name that matches nothing is
            // refused on SAVE rather than starting no runs at 07:00.
            Assert.Equal(TaskParameterKind.Reference,
                         declared.First(p => p.Name == "EachRoutine").Kind);
            Assert.Equal("routines", declared.First(p => p.Name == "EachRoutine").Source);

            // The closed set, so the editor draws a dropdown rather than a box nobody can spell into.
            Assert.Equal(ForEachTaskHandler.ONFAILURE_SOURCE,
                         declared.First(p => p.Name == "EachOnFailure").Source);
            Assert.Equal(TaskParameterKind.Choice, declared.First(p => p.Name == "EachOnFailure").Kind);

            // A number, so the ceiling is a box that counts rather than a word to remember.
            Assert.Equal(TaskParameterKind.Number, declared.First(p => p.Name == "EachMax").Kind);

            foreach (TaskParameter parameter in declared)
                Assert.False(string.IsNullOrWhiteSpace(parameter.Description), $"{parameter.Name} has no description");
        }

        // ---- helpers ------------------------------------------------------------

        static Configuration Tape(params string[] keysAndValues)
        {
            Configuration tape = new Configuration();

            for (int i = 0; i + 1 < keysAndValues.Length; i += 2)
                tape.Pairs.Add(new ConfigPair() { Key = keysAndValues[i], Value = keysAndValues[i + 1] });

            return tape;
        }

        static string Value(Configuration tape, string key) => RunTape.Get(tape, key);
    }
}