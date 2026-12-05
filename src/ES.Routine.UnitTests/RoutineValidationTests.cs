using ES.Routine.Interfaces;
using ES.Routine.Manager;
using ES.Routine.TaskHandlers.GuardTask;
using ES.Routine.TaskHandlers.WaitTask;
using Fe.Proto.Config;
using Xunit;
using EPR = ES.Proto.Routine;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// What the routine manager refuses and what it merely doubts.
    ///
    /// The rules are the answer to the complaint that started this work: `AgentId=frontdesk` saved cleanly and
    /// failed at 07:00 the next morning, in a run whose message did not mention the typo. Now the manager
    /// knows what an agent is called, and refuses the save instead.
    ///
    /// The shape of the judgement is deliberate and these pin it: **refuse only what cannot work, warn about
    /// what might not.** An operator refused for something legitimate learns to route around the check.
    /// </summary>
    [Collection("routine")]
    public class RoutineValidationTests
    {
        static IList<IRoutineTaskHandler> Handlers() => new List<IRoutineTaskHandler>()
        {
            new GuardTaskHandler(),
            new WaitTaskHandler(),
            new InputAndOutputHandler()
        };

        /// <summary>
        /// A handler that declares one name as BOTH an input and an output. Legitimate — AgentRun's `OutputKey`
        /// is exactly that, an input naming where the answer lands — and it must not be reported as a duplicate
        /// of itself. Its second method exists so the roster rules can be pinned without dragging in the real
        /// AgentRun handler and its engine client.
        /// </summary>
        class InputAndOutputHandler : IRoutineTaskHandler
        {
            public string TaskCommandId => "Echo";

            public IList<string> AvailableCliArgs => new List<string>() { "Say", "Pick" };

            public IDictionary<string, IList<TaskParameter>> ParametersForCliArg =>
                new Dictionary<string, IList<TaskParameter>>()
                {
                    {
                        "Say", new List<TaskParameter>()
                        {
                            TaskParameter.In("Text", "What to say.", "hello"),
                            TaskParameter.Out("Text", "What was said.")
                        }
                    },
                    {
                        "Pick", new List<TaskParameter>()
                        {
                            TaskParameter.In("Agent", "Which agent.", "kb-verifier",
                                             TaskParameterKind.Reference, "agents"),
                            TaskParameter.In("Target", "Who to tell.", "Owner",
                                             TaskParameterKind.Reference, "notifyTargets")
                        }
                    }
                };

            public bool ExecuteTask(string taskCommandString, Configuration config) => true;
        }

        static EPR.RoutineTask Task(string command, params string[] keysAndValues)
        {
            EPR.RoutineTask task = new EPR.RoutineTask()
            {
                Taskid = Guid.NewGuid().ToString(),
                Command = command,
                Parameters = new Configuration()
            };

            for (int i = 0; i + 1 < keysAndValues.Length; i += 2)
                task.Parameters.Pairs.Add(new ConfigPair() { Key = keysAndValues[i], Value = keysAndValues[i + 1] });

            return task;
        }

        static EPR.Routine Routine(params EPR.RoutineTask[] tasks)
        {
            EPR.Routine routine = new EPR.Routine()
            {
                Routineid = Guid.NewGuid().ToString(),
                Routinename = "A test routine",
                Enabled = true
            };

            routine.Tasks.AddRange(tasks);

            return routine;
        }

        /// <summary>
        /// What the manager can resolve in production: the shipped sets, the live agents, the routines it
        /// holds and the notify targets it can read.
        /// </summary>
        static RoutineValidation.Values Values(bool rostered = true)
        {
            RoutineValidation.Values values = new RoutineValidation.Values();

            values.Sets = RoutineValues.Defaults();

            if (rostered)
            {
                values.Rosters["agents"] = new List<string>() { "frontDesk", "kb-verifier", "chiefTechnicalOfficer" };
                values.Rosters["routines"] = new List<string>() { "Email Triage", "Knowledge Base Verification" };
                values.Rosters["notifyTargets"] = new List<string>() { "Owner" };
            }

            return values;
        }

        static RoutineValidation.Report Check(EPR.Routine routine, RoutineValidation.Values values = null) =>
            RoutineValidation.Validate(routine, Handlers(), values ?? Values());

        // ---- the thing that used to fail at 07:00 -----------------------------

        [Fact]
        public void A_reference_that_does_not_exist_is_refused_with_the_ones_that_do()
        {
            // The complaint, as a test: `frontdesk` is not `frontDesk` — here through a notify target, which is
            // the same roster machinery an AgentId uses.
            var routine = Routine(Task("Guard Check", "GuardKey", "Answer", "Answer", "5",
                                       "GuardTest", "empty", "GuardNotify", "Ownerr"));

            var report = Check(routine);

            Assert.False(report.CanSave);

            string error = report.Errors[0];

            Assert.Contains("Ownerr", error);
            Assert.Contains("there is no notify target", error);
            Assert.Contains("Owner", error);
        }

        [Fact]
        public void A_reference_that_exists_saves_cleanly()
        {
            var report = Check(Routine(Task("Guard Check", "GuardKey", "Answer", "Answer", "5",
                                            "GuardTest", "empty", "GuardNotify", "Owner")));

            Assert.True(report.CanSave);
            Assert.Empty(report.Errors);
        }

        [Fact]
        public void A_roster_the_manager_cannot_see_is_a_warning_not_a_refusal()
        {
            // ⚠️ The manager failing to see the estate is not the operator's mistake, and it must not become a
            // save that cannot succeed. Here NO rosters are resolvable at all.
            var report = Check(
                Routine(Task("Guard Check", "GuardKey", "Answer", "Answer", "5",
                             "GuardTest", "empty", "GuardNotify", "anything-at-all")),
                Values(rostered: false));

            Assert.True(report.CanSave);
            Assert.Contains(report.Warnings, w => w.Contains("cannot check [notifyTargets]"));
        }

        [Fact]
        public void An_agent_id_differing_only_in_case_is_refused()
        {
            // ⚠️ THE ONE THE LIVE TEST CAUGHT. The engine resolves an agent id with a plain Dictionary, so
            // `frontdesk` is not `frontDesk` — and a validator that compared forgivingly waved exactly the
            // failure this work exists to stop straight through. An identity is compared the way its consumer
            // compares it.
            var report = Check(Routine(Task("Echo Pick", "Agent", "frontdesk", "Target", "Owner")));

            Assert.False(report.CanSave, "not refused: " + string.Join(" | ", report.Errors)
                                         + "  warnings: " + string.Join(" | ", report.Warnings));
            Assert.Contains("there is no agent [frontdesk]", report.Errors[0]);
            Assert.Contains("frontDesk", report.Errors[0]);
        }

        [Fact]
        public void A_notify_target_differing_only_in_case_is_accepted()
        {
            // The other half: Notify looks its targets up case-INSENSITIVELY, so refusing `owner` would be a
            // false refusal — and a false refusal is what teaches an operator to route around the check.
            var report = Check(Routine(Task("Echo Pick", "Agent", "kb-verifier", "Target", "owner")));

            Assert.True(report.CanSave, "refused: " + string.Join(" | ", report.Errors));
            Assert.Empty(report.Errors);
        }

        [Fact]
        public void A_choice_is_still_matched_forgivingly()
        {
            // A choice is a SPELLING, not an identity: the handlers compare their forms ignoring case.
            var report = Check(Routine(
                Task("Guard Check", "GuardKey", "Answer", "Answer", "5", "GuardTest", "ATLEAST",
                     "GuardValue", "20")));

            Assert.True(report.CanSave);
        }

        // ---- required values ---------------------------------------------------

        [Fact]
        public void A_required_value_left_empty_is_refused_by_name()
        {
            // No GuardKey at all: the check itself is required, and the reason names it.
            var report = Check(Routine(Task("Guard Check", "GuardTest", "nonempty", "Answer", "5")));

            Assert.False(report.CanSave);
            Assert.Contains(report.Errors, e => e.Contains("step 1 (Guard Check)") && e.Contains("GuardKey"));
        }

        [Fact]
        public void A_required_value_that_is_only_whitespace_counts_as_empty()
        {
            var report = Check(Routine(Task("Guard Check", "GuardKey", "   ", "GuardTest", "nonempty")));

            Assert.False(report.CanSave);
        }

        // ---- choice sets -------------------------------------------------------

        [Fact]
        public void A_value_outside_its_set_is_refused_with_the_set()
        {
            var routine = Routine(Task("Guard Check", "GuardKey", "Answer", "GuardTest", "roughly",
                                       "GuardValue", "20"));

            var report = Check(routine);

            Assert.False(report.CanSave);
            Assert.Contains("roughly", report.Errors[0]);
            Assert.Contains("atLeast", report.Errors[0]);
        }

        [Fact]
        public void A_value_in_its_set_is_fine_whatever_its_case()
        {
            var report = Check(Routine(
                Task("Guard Check", "GuardKey", "Answer", "GuardTest", "ATLEAST", "GuardValue", "20")));

            Assert.True(report.CanSave);
        }

        // ---- keys: what the run actually holds ---------------------------------

        [Fact]
        public void A_key_nothing_sets_is_a_warning_because_a_trigger_can_supply_it()
        {
            var routine = Routine(Task("Guard Check", "GuardKey", "DiskFreeGB", "GuardTest", "nonempty"));

            var report = Check(routine);

            // The value is not empty and the form is a real one, so this only wonders where DiskFreeGB comes from.
            Assert.True(report.CanSave);
            Assert.Contains(report.Warnings, w => w.Contains("DiskFreeGB") && w.Contains("trigger payload"));
        }

        [Fact]
        public void A_key_an_earlier_step_sets_is_not_questioned()
        {
            var routine = Routine(
                Task("Guard Check", "GuardKey", "Answer", "Answer", "42", "GuardTest", "nonempty"),
                Task("Guard Check", "GuardKey", "Answer", "GuardTest", "nonempty"));

            var report = Check(routine);

            Assert.True(report.CanSave);
            Assert.DoesNotContain(report.Warnings, w => w.Contains("trigger payload"));
        }

        [Fact]
        public void A_key_an_earlier_step_WRITES_is_not_questioned()
        {
            // GuardVerdict is an output of the first step: on the run, and nameable by the second.
            var routine = Routine(
                Task("Guard Check", "GuardKey", "Answer", "Answer", "42", "GuardTest", "empty"),
                Task("Guard Check", "GuardKey", "GuardVerdict", "GuardTest", "nonempty"));

            var report = Check(routine);

            Assert.True(report.CanSave);
            Assert.DoesNotContain(report.Warnings, w => w.Contains("trigger payload"));
        }

        // ---- replacements and duplicates ---------------------------------------

        [Fact]
        public void A_name_two_steps_set_by_hand_is_reported_as_a_replacement()
        {
            // An ad-hoc name, not a handler's own parameter: two Guard steps both having a GuardTest is normal,
            // and a warning about that would be noise.
            var routine = Routine(
                Task("Guard Check", "GuardKey", "Answer", "Answer", "1", "GuardTest", "nonempty"),
                Task("Guard Check", "GuardKey", "Answer", "Answer", "2", "GuardTest", "nonempty"));

            var report = Check(routine);

            Assert.True(report.CanSave);
            Assert.Contains(report.Warnings, w => w.Contains("step 2") && w.Contains("Answer")
                                                 && w.Contains("step 1") && w.Contains("replaces"));
        }

        [Fact]
        public void Two_steps_sharing_a_declared_parameter_name_are_not_reported()
        {
            // The noise this rule would otherwise be: every pair of same-handler steps shares these.
            var routine = Routine(
                Task("Guard Check", "GuardKey", "Answer", "Answer", "1", "GuardTest", "nonempty"),
                Task("Guard Check", "GuardKey", "Answer", "GuardTest", "nonempty"));

            var report = Check(routine);

            Assert.True(report.CanSave);
            Assert.DoesNotContain(report.Warnings, w => w.Contains("replaces"));
        }

        [Fact]
        public void One_step_declaring_a_name_as_both_input_and_output_is_not_a_duplicate()
        {
            var routine = Routine(Task("Echo Say", "Text", "hello"));

            var report = Check(routine);

            Assert.True(report.CanSave);
            Assert.DoesNotContain(report.Warnings, w => w.Contains("also a value of step"));
        }

        // ---- a command that cannot run at all ---------------------------------

        [Fact]
        public void A_command_with_no_handler_is_refused()
        {
            var report = Check(Routine(Task("Fly To", "Where", "the moon")));

            Assert.False(report.CanSave);
            Assert.Contains("no task handler", report.Errors[0]);
        }

        [Fact]
        public void A_method_the_handler_does_not_have_is_refused_with_the_ones_it_does()
        {
            var report = Check(Routine(Task("Wait Someday", "WaitSeconds", "60")));

            Assert.False(report.CanSave);
            Assert.Contains("no method [Someday]", report.Errors[0]);
            Assert.Contains("For", report.Errors[0]);
        }

        [Fact]
        public void A_real_wait_saves_cleanly()
        {
            var report = Check(Routine(Task("Wait For", "WaitSeconds", "60", "WaitReason", "a test")));

            Assert.True(report.CanSave);
        }

        // ---- the edges ---------------------------------------------------------

        [Fact]
        public void Nothing_at_all_is_a_refusal_and_not_a_crash()
        {
            Assert.False(RoutineValidation.Validate(null, Handlers(), Values()).CanSave);

            // …and a routine with no tasks is not a crash either.
            var empty = Check(Routine());

            Assert.True(empty.CanSave);
        }

        [Fact]
        public void No_values_handed_in_means_everything_is_merely_doubted()
        {
            var routine = Routine(Task("Guard Check", "GuardKey", "Answer", "Answer", "5",
                                       "GuardTest", "equals", "GuardValue", "20"));

            var report = RoutineValidation.Validate(routine, Handlers(), null);

            // The unconditional rules still hold (nothing here violates one), and the set is unknown rather
            // than empty — which is the difference between a doubt and a refusal.
            Assert.True(report.CanSave);
            Assert.Contains(report.Warnings, w => w.Contains("guardforms"));
        }

        [Fact]
        public void A_roster_that_exists_but_is_empty_says_there_are_none()
        {
            var values = Values();
            values.Rosters["notifyTargets"] = new List<string>();

            var report = Check(Routine(Task("Guard Check", "GuardKey", "Answer", "Answer", "5",
                                            "GuardTest", "empty", "GuardNotify", "Owner")), values);

            Assert.False(report.CanSave);
            Assert.Contains("there are none at all", report.Errors[0]);
        }

        // ---- the routine's OWN failure target (Routine.notifyonfail) -----------------------------
        //
        // ⚠️ A step's parameters are checked because a handler DECLARES them; this one has no handler and no
        // step, so it would be the one value on a routine that silently went unchecked. It is the same KIND of
        // thing as a step's reference, so it is checked by the same rule rather than a second copy of it.

        [Fact]
        public void A_notify_on_failure_that_does_not_exist_is_refused()
        {
            // The runner would have nobody to tell at 06:30 and the only trace of a failed run would be the runs
            // list — the exact silence the field exists to end, arriving by typo.
            var routine = Routine(Task("Echo Say", "Text", "hi"));

            routine.Notifyonfail = "Ownerr";

            var report = Check(routine);

            Assert.False(report.CanSave);
            Assert.Contains("notify target", report.Errors[0]);
            Assert.Contains("[Ownerr]", report.Errors[0]);
            Assert.Contains("Owner", report.Errors[0]);
        }

        [Fact]
        public void A_notify_on_failure_is_matched_the_way_the_notify_handler_matches_it()
        {
            // ⚠️ An identity is compared the way its CONSUMER compares it, and Notify resolves a target
            // case-INSENSITIVELY — so refusing `owner` would be a false refusal, which is the failure mode this
            // rule's own comment warns about (it was written the wrong way round once already).
            EPR.Routine routine = new EPR.Routine() { Routinename = "A test routine" };

            routine.Notifyonfail = "owner";

            Assert.True(Check(routine).CanSave);
        }

        [Fact]
        public void A_roster_the_manager_cannot_read_only_warns_about_a_notify_on_failure()
        {
            // ⚠️ Roger's rule, and the reason this validation has two levels: the manager failing to SEE the
            // targets is not evidence that the target is wrong.
            var routine = Routine(Task("Echo Say", "Text", "hi"));

            routine.Notifyonfail = "Owner";

            var report = Check(routine, Values(rostered: false));

            Assert.True(report.CanSave);
            Assert.Contains("nothing verified it", string.Join(" ", report.Warnings));
        }

        [Fact]
        public void Naming_nobody_to_tell_on_failure_says_nothing()
        {
            // Most routines have nothing to report, and a warning on every save is how a warning stops being read.
            var report = Check(Routine(Task("Echo Say", "Text", "hi")));

            Assert.True(report.CanSave);
            Assert.Empty(report.Warnings);
        }
    }
}
