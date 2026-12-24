using ES.Routine.Interfaces;
using ES.Routine.TaskHandlers.GuardTask;
using Fe.Proto.Config;
using Xunit;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// Guard is a routine's ability to REFUSE, and everything it is worth rests on two properties:
    ///
    ///   1. A guard that cannot be evaluated must FAIL the run. A missing key, an unknown test, a
    ///      regex that will not compile — each is a defect in the routine, and the one thing a
    ///      guard must never do is pass. A step that quietly does nothing is indistinguishable
    ///      from a step that checked and was satisfied, and nobody re-reads a successful run.
    ///   2. A guard that stops the run must leave a reason where the run's history will show it.
    ///      The runner reads `RunMessage` from the step that failed; a guard that stops without
    ///      saying why produces a failure an operator has to go and investigate.
    ///
    /// The third thing pinned here is the distinction the design turns on: a key that is not on the
    /// tape is a DEFECT, while a key that is on the tape holding an empty or unparseable value is a
    /// legitimate FAILED CHECK — an agent that answered "nothing found" gave an answer.
    /// </summary>
    [Collection("routine")]
    public class GuardTaskHandlerTests
    {
        const string Command = "Guard Check";

        static Configuration Tape(params string[] keysAndValues)
        {
            Configuration config = new Configuration();

            for (int i = 0; i + 1 < keysAndValues.Length; i += 2)
                config.Pairs.Add(new ConfigPair() { Key = keysAndValues[i], Value = keysAndValues[i + 1] });

            return config;
        }

        static string Value(Configuration config, string key)
        {
            ConfigPair pair = config.Pairs.FirstOrDefault(
                p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));

            return pair == null ? string.Empty : pair.Value;
        }

        static string Reason(Configuration config) => Value(config, GuardTaskHandler.RUN_MESSAGE_PARAM);

        static bool Run(Configuration config) => new GuardTaskHandler().ExecuteTask(Command, config);

        [Fact]
        public void Skip_policy_ends_the_run_as_skipped_not_failed()
        {
            Configuration config = Tape(
                "GuardKey", "BuildStatus", "GuardTest", "equals", "GuardValue", "completed",
                "GuardOnFail", "Skip", "BuildStatus", "in_progress");

            GuardTaskHandler handler = new GuardTaskHandler();

            Assert.True(handler.ExecuteTask(Command, config));
            Assert.True(handler.TryGetSkip(Command, config, out string note));
            Assert.Contains("in_progress", note);
            Assert.False(handler.TryGetSkip("Guard Something", config, out _));
        }

        // ---- a guard that cannot be evaluated must FAIL -----------------------

        [Fact]
        public void A_missing_key_fails_the_run()
        {
            Configuration config = Tape("GuardTest", "nonempty");

            Assert.False(Run(config));
            Assert.Contains("GuardKey", Reason(config));
        }

        [Fact]
        public void A_key_that_is_not_on_the_tape_fails_the_run()
        {
            // An operator naming a value nothing produces is a defect, not a failed check.
            Configuration config = Tape("GuardKey", "NotThere", "GuardTest", "nonempty");

            Assert.False(Run(config));
            Assert.Contains("NotThere", Reason(config));
            Assert.Contains("not on this run's values", Reason(config));
        }

        [Fact]
        public void The_reason_names_what_the_run_does_hold()
        {
            Configuration config = Tape("GuardKey", "NotThere", "GuardTest", "nonempty", "DiskFreeGB", "42");

            Assert.False(Run(config));

            // Named, not printed: a message that dumps an agent's output would leak whatever it held.
            Assert.Contains("DiskFreeGB", Reason(config));
            Assert.DoesNotContain("42", Reason(config));
        }

        [Fact]
        public void A_missing_test_fails_the_run()
        {
            Configuration config = Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "42");

            Assert.False(Run(config));
            Assert.Contains("GuardTest", Reason(config));
        }

        [Fact]
        public void An_unknown_test_fails_the_run_and_lists_the_forms()
        {
            Configuration config = Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "42", "GuardTest", "biggerish");

            Assert.False(Run(config));
            Assert.Contains("biggerish", Reason(config));

            // The operator gets the available options rather than having to find the source.
            Assert.Contains("nonempty", Reason(config));
            Assert.Contains("contains:", Reason(config));
            Assert.Contains("atLeast:", Reason(config));
        }

        [Fact]
        public void A_regex_that_will_not_compile_fails_the_run()
        {
            Configuration config = Tape("GuardKey", "Answer", "Answer", "anything",
                                        "GuardTest", "matches:([unclosed");

            Assert.False(Run(config));
            Assert.Contains("regular expression", Reason(config));
        }

        [Fact]
        public void A_bound_that_is_not_a_number_fails_the_run()
        {
            Configuration config = Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "42",
                                        "GuardTest", "atLeast:twenty");

            Assert.False(Run(config));
            Assert.Contains("not a number", Reason(config));
        }

        [Fact]
        public void An_unknown_onfail_fails_the_run()
        {
            // Defaulting an unrecognised policy would be the quiet kind of wrong.
            Configuration config = Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "5",
                                        "GuardTest", "atLeast:20", "GuardOnFail", "Maybe");

            Assert.False(Run(config));
            Assert.Contains("Maybe", Reason(config));
        }

        [Fact]
        public void Every_guard_that_should_fail_the_run_does_and_says_why()
        {
            // The property, not a case: whatever is wrong with the guard — or whatever the value
            // failed — the run fails and the history will have a reason to show.
            Configuration[] mustFail = new[]
            {
                Tape("GuardTest", "nonempty"),
                Tape("GuardKey", "NotThere", "GuardTest", "nonempty"),
                Tape("GuardKey", "x", "x", "1"),
                Tape("GuardKey", "x", "x", "1", "GuardTest", "nonsense"),
                Tape("GuardKey", "x", "x", "1", "GuardTest", "matches:("),
                Tape("GuardKey", "x", "x", "1", "GuardTest", "atMost:many"),
                // ⚠️ GuardOnFail is consulted only when the check FAILED, so a junk value needs a
                // failing check to be visible at all — see An_unknown_onfail_fails_the_run.
                Tape("GuardKey", "x", "x", "5", "GuardTest", "atLeast:20", "GuardOnFail", "Perhaps"),
                Tape("GuardKey", "x", "x", "5", "GuardTest", "atLeast:20")
            };

            foreach (Configuration config in mustFail)
            {
                Assert.False(Run(config));
                Assert.False(string.IsNullOrWhiteSpace(Reason(config)));
            }
        }

        // ---- stopping must leave the reason ----------------------------------

        [Fact]
        public void Stop_leaves_the_reason_the_run_history_will_show()
        {
            // The runner's FailRun reads RunMessage from the failing step, so a guard that stops
            // without writing it fails the run saying only "Task |Guard Check| failed".
            Configuration config = Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "5",
                                        "GuardTest", "atLeast:20",
                                        "GuardMessage", "Not enough room to start the export");

            Assert.False(Run(config));

            Assert.Contains("Not enough room to start the export", Reason(config));
            Assert.Contains("DiskFreeGB", Reason(config));
            Assert.Contains("[5]", Reason(config));
            Assert.Contains("less than 20", Reason(config));
        }

        [Fact]
        public void A_failed_check_with_no_message_still_says_what_it_found()
        {
            Configuration config = Tape("GuardKey", "VerifyResult", "VerifyResult", "STALE for the listen port",
                                        "GuardTest", "contains:CONFIRMED");

            Assert.False(Run(config));
            Assert.Contains("STALE for the listen port", Reason(config));
            Assert.Contains("CONFIRMED", Reason(config));
        }

        // ---- the checks themselves -------------------------------------------

        [Fact]
        public void Contains_passes_on_the_verification_example()
        {
            Configuration config = Tape("GuardKey", "VerifyResult",
                                        "VerifyResult", "CONFIRMED — ss shows 0.0.0.0:443 listening",
                                        "GuardTest", "contains:CONFIRMED");

            Assert.True(Run(config));
            Assert.Equal("PASS", Value(config, "GuardResult"));
        }

        [Fact]
        public void Equals_ignores_case_and_surrounding_space()
        {
            Configuration config = Tape("GuardKey", "Answer", "Answer", "  maintenance \n",
                                        "GuardTest", "equals:Maintenance");

            Assert.True(Run(config));
            Assert.Equal("PASS", Value(config, "GuardResult"));
        }

        [Fact]
        public void Matches_passes_on_a_regex()
        {
            Configuration config = Tape("GuardKey", "Commit", "Commit", "6ce0a13",
                                        "GuardTest", "matches:^[0-9a-f]{7}$");

            Assert.True(Run(config));
        }

        [Fact]
        public void Nonempty_passes_on_content_and_fails_on_blank()
        {
            Assert.True(Run(Tape("GuardKey", "Answer", "Answer", "something", "GuardTest", "nonempty")));
            Assert.False(Run(Tape("GuardKey", "Answer", "Answer", "   ", "GuardTest", "nonempty")));
        }

        [Fact]
        public void Empty_passes_on_a_blank_value()
        {
            Assert.True(Run(Tape("GuardKey", "Answer", "Answer", "", "GuardTest", "empty")));
        }

        [Fact]
        public void AtLeast_and_atMost_compare_numbers()
        {
            Assert.True(Run(Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "42", "GuardTest", "atLeast:20")));
            Assert.False(Run(Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "5", "GuardTest", "atLeast:20")));

            Assert.True(Run(Tape("GuardKey", "QueueDepth", "QueueDepth", "3", "GuardTest", "atMost:10")));
            Assert.False(Run(Tape("GuardKey", "QueueDepth", "QueueDepth", "30", "GuardTest", "atMost:10")));
        }

        [Fact]
        public void A_value_that_is_not_a_number_is_a_failed_check_not_a_broken_guard()
        {
            // The routine asked a fair question and the answer is not one that satisfies it. That is
            // a failed check — different from a guard that could not be evaluated, and the reason
            // says which, because the two want different fixes.
            Configuration config = Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "unknown",
                                        "GuardTest", "atLeast:20");

            Assert.False(Run(config));

            Assert.Contains("not a number", Reason(config));
            Assert.DoesNotContain("cannot be used", Reason(config));
        }

        // ---- carrying on, when the routine asked for it -----------------------

        [Fact]
        public void Continue_carries_on_and_records_the_verdict()
        {
            Configuration config = Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "5",
                                        "GuardTest", "atLeast:20", "GuardOnFail", "Continue");

            Assert.True(Run(config));

            Assert.Equal("FAIL", Value(config, "GuardResult"));
            Assert.False(string.IsNullOrWhiteSpace(Value(config, "GuardVerdict")));

            // ⚠️ Deliberately NOT RunMessage: the runner reads that only from a step that failed,
            // and a stale reason would surface attached to some later, unrelated failure.
            Assert.Equal(string.Empty, Reason(config));
        }

        [Fact]
        public void Passing_writes_the_result_and_what_was_found()
        {
            Configuration config = Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "42",
                                        "GuardTest", "atLeast:20");

            Assert.True(Run(config));
            Assert.Equal("PASS", Value(config, "GuardResult"));
            Assert.Equal("42", Value(config, "GuardFound"));
        }

        [Fact]
        public void Parameter_keys_are_read_whatever_their_case()
        {
            Configuration config = Tape("guardkey", "DiskFreeGB", "diskfreegb", "42", "guardtest", "atLeast:20");

            Assert.True(Run(config));
        }

        // ---- the two things a shared handler instance must not do ------------

        [Fact]
        public void One_handler_instance_does_not_carry_state_between_runs()
        {
            // Handlers come from a class registry and may be shared between runs; a field holding
            // one run's verdict would put it into another's.
            GuardTaskHandler handler = new GuardTaskHandler();

            Configuration failing = Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "5",
                                         "GuardTest", "atLeast:20");
            Configuration passing = Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "50",
                                         "GuardTest", "atLeast:20");

            Assert.False(handler.ExecuteTask(Command, failing));
            Assert.True(handler.ExecuteTask(Command, passing));
            Assert.Equal("PASS", Value(passing, "GuardResult"));
        }

        [Fact]
        public void A_notification_that_cannot_be_delivered_does_not_change_the_verdict()
        {
            // Not reaching a person must never turn a refusal into a pass, or the other way round.
            Configuration config = Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "5",
                                        "GuardTest", "atLeast:20", "GuardNotify", "NobodyAtAll");

            Assert.False(Run(config));
            Assert.Contains("less than 20", Reason(config));
        }

        // ---- the tape as the runner really builds it --------------------------

        [Fact]
        public void A_second_step_reads_its_own_parameters_not_the_first_steps()
        {
            // ⚠️ The tape is what the RUNNER builds: every step's parameters are APPENDED as the run
            // reaches that step, so a name shared by two steps appears twice. Reading the first match
            // made step 2 below pass a check it should have failed — a live self-test caught it.
            Configuration config = Tape(
                // step 1's parameters, already on the tape
                "GuardKey", "DiskFreeGB",
                "DiskFreeGB", "42",
                "GuardTest", "atLeast:20",
                // step 2's parameters, appended when the run reached it
                "GuardKey", "DiskFreeGB",
                "GuardTest", "contains:CONFIRMED",
                "GuardMessage", "Not enough room to start the export");

            Assert.False(Run(config));

            Assert.Contains("Not enough room to start the export", Reason(config));
            Assert.Contains("does not contain [CONFIRMED]", Reason(config));
            Assert.DoesNotContain("less than 20", Reason(config));
        }

        [Fact]
        public void The_most_recent_value_for_a_key_is_the_one_judged()
        {
            // A step that writes the same name twice in a run — the later value is the current one.
            Configuration config = Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "42",
                                        "DiskFreeGB", "5", "GuardTest", "atLeast:20");

            Assert.False(Run(config));
            Assert.Contains("[5]", Reason(config));
        }

        [Fact]
        public void Writing_an_output_does_not_leave_a_second_pair_for_the_same_name()
        {
            // Outputs go onto a tape that may already carry a pair of that name from an earlier step;
            // adding a second would grow a duplicate per step and make "the latest value" ambiguous.
            Configuration config = Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "42",
                                        "GuardTest", "atLeast:20", "GuardResult", "FAIL");

            Assert.True(Run(config));
            Assert.Single(config.Pairs.Where(p => p.Key == "GuardResult"));
            Assert.Equal("PASS", Value(config, "GuardResult"));
        }

        // ---- the split form, and what the console is told --------------------

        [Fact]
        public void The_test_and_its_value_travel_in_two_fields()
        {
            // What the console draws now: a choice of form, and a box for the value.
            Configuration config = Tape("GuardKey", "VerifyResult",
                                        "VerifyResult", "CONFIRMED — ss shows 0.0.0.0:443 listening",
                                        "GuardTest", "contains", "GuardValue", "CONFIRMED");

            Assert.True(Run(config));
            Assert.Equal("PASS", Value(config, "GuardResult"));
        }

        [Fact]
        public void The_split_form_judges_exactly_as_the_joined_one_did()
        {
            Configuration split = Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "5",
                                       "GuardTest", "atLeast", "GuardValue", "20");
            Configuration joined = Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "5",
                                        "GuardTest", "atLeast:20");

            Assert.False(Run(split));
            Assert.False(Run(joined));

            // The same refusal, word for word — two spellings, one meaning.
            Assert.Equal(Reason(joined), Reason(split));
        }

        [Fact]
        public void A_form_that_needs_a_value_says_which_field_is_empty()
        {
            Configuration config = Tape("GuardKey", "DiskFreeGB", "DiskFreeGB", "5", "GuardTest", "atLeast");

            Assert.False(Run(config));
            Assert.Contains("GuardValue", Reason(config));
        }

        [Fact]
        public void A_form_that_needs_no_value_is_fine_without_one()
        {
            Configuration config = Tape("GuardKey", "Answer", "Answer", "something", "GuardTest", "nonempty");

            Assert.True(Run(config));
        }

        [Fact]
        public void The_declaration_carries_what_the_console_needs_to_draw_it()
        {
            // ⚠️ These are the console's contract. A README would not hold them still; an assertion does —
            // if someone changes a kind or drops a source, the editor silently goes back to drawing a text
            // box for a value that has a known set, which is the whole complaint this work answers.
            IList<TaskParameter> check = new GuardTaskHandler().ParametersForCliArg["Check"];

            TaskParameter key = check.First(p => p.Name == "GuardKey");
            Assert.Equal(TaskParameterDirection.In, key.Direction);
            Assert.True(key.Required);
            Assert.Equal(TaskParameterKind.Keys, key.Kind);

            TaskParameter test = check.First(p => p.Name == "GuardTest");
            Assert.Equal(TaskParameterKind.Choice, test.Kind);
            Assert.Equal(GuardTaskHandler.FORMS_SOURCE, test.Source);

            TaskParameter onFail = check.First(p => p.Name == "GuardOnFail");
            Assert.Equal(TaskParameterKind.Choice, onFail.Kind);
            Assert.Equal(GuardTaskHandler.ONFAIL_SOURCE, onFail.Source);
            Assert.False(onFail.Required);

            TaskParameter notify = check.First(p => p.Name == "GuardNotify");
            Assert.Equal(TaskParameterKind.Reference, notify.Kind);
            Assert.Equal("notifyTargets", notify.Source);

            // The outputs are declared too, so a later step can be offered them by name.
            foreach (string output in new[] { "GuardResult", "GuardFound", "GuardVerdict" })
                Assert.Equal(TaskParameterDirection.Out, check.First(p => p.Name == output).Direction);

            // Every parameter says what it is for — a description is the point of the descriptor.
            Assert.All(check, p => Assert.False(string.IsNullOrWhiteSpace(p.Description)));
        }

        [Fact]
        public void No_configuration_at_all_is_a_failure_not_a_crash()
        {
            Assert.False(new GuardTaskHandler().ExecuteTask(Command, null));
        }
    }
}
