using ES.Routine.Interfaces;
using ES.Routine.Manager;
using ES.Routine.TaskHandlers.NotifyTask;
using System;
using System.Collections.Generic;
using Xunit;
using EPR = ES.Proto.Routine;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// The notice a FAILING run sends, when the routine names somebody to tell (<c>Routine.notifyonfail</c>).
    ///
    /// ⚠️ Why it is tested here and not through a run: this is the wording and the decision, which are the parts
    /// that must not be wrong — the sending is the Notify handler's job and is pinned by its own tests. A rule
    /// that can only be checked by making a real routine fail at 06:30 is a rule nobody checks.
    /// </summary>
    public class RunFailureNoticeTests
    {
        static EPR.Routine Routine(string name = "CyborgAge (daily improvement)", params string[] commands)
        {
            EPR.Routine routine = new EPR.Routine() { Routineid = "routine-1", Routinename = name };

            foreach (string command in commands)
                routine.Tasks.Add(new EPR.RoutineTask() { Taskid = Guid.NewGuid().ToString(), Command = command });

            return routine;
        }

        static EPR.RoutineRun Run(int step) => new EPR.RoutineRun() { Runid = "run-1", Stepindex = step };

        // ---- who gets told ---------------------------------------------------------------------

        [Fact]
        public void A_routine_that_names_nobody_tells_nobody()
        {
            Assert.False(RunFailureNotice.ShouldSend(null));
            Assert.False(RunFailureNotice.ShouldSend(string.Empty));
            Assert.False(RunFailureNotice.ShouldSend("   "));
        }

        [Fact]
        public void A_routine_that_names_somebody_tells_them()
        {
            Assert.True(RunFailureNotice.ShouldSend("Owner"));
        }

        // ---- what they are told -----------------------------------------------------------------

        [Fact]
        public void The_notice_names_the_routine_the_run_the_step_and_the_reason()
        {
            // ⚠️ All four, and the step by its COMMAND as well as its number: a reader in a mail client cannot
            // see the runs list, and "step 5 of 8" alone sends them to it.
            EPR.Routine routine = Routine("CyborgAge (daily improvement)", "Git History", "Run Run", "Guard Check");

            string notice = RunFailureNotice.Compose(routine, Run(3), "Task |Guard Check| failed");

            Assert.Contains("[CyborgAge (daily improvement)]", notice);
            Assert.Contains("run-1", notice);
            Assert.Contains("step 3 of 3", notice);
            Assert.Contains("(Guard Check)", notice);
            Assert.Contains("Task |Guard Check| failed", notice);
            Assert.Contains("Nothing after the failing step ran", notice);
        }

        [Fact]
        public void A_run_that_failed_outside_a_step_says_so_rather_than_inventing_one()
        {
            // A trigger refused, a fan-out that could not start: there is no step, and a notice that guessed one
            // would send the reader hunting for a problem in the wrong place.
            EPR.Routine routine = Routine("A routine", "Run Run", "Notify Send");

            string notice = RunFailureNotice.Compose(routine, Run(0), "Nothing to repeat over");

            Assert.Contains("before its first step", notice);
            Assert.DoesNotContain("step 1 of", notice);
        }

        [Fact]
        public void A_step_number_past_the_end_of_the_routine_is_not_named_as_a_step()
        {
            // Belt and braces: a run that stops somewhere the routine no longer has a step.
            string notice = RunFailureNotice.Compose(Routine("A routine", "Run Run"), Run(9), "gone wrong");

            Assert.Contains("before its first step", notice);
        }

        [Fact]
        public void A_run_with_no_reason_still_says_where_it_stopped()
        {
            string notice = RunFailureNotice.Compose(Routine("A routine", "Run Run"), Run(1), null);

            Assert.Contains("step 1 of 1", notice);
            Assert.Contains("no reason was recorded", notice);
        }

        [Fact]
        public void The_notice_survives_a_routine_with_no_name()
        {
            // The id is all there is to go on, and it is more use than the word "a routine" alone.
            EPR.Routine routine = new EPR.Routine() { Routineid = "8f3c-routine" };

            string notice = RunFailureNotice.Compose(routine, Run(1), "failed");

            Assert.Contains("[8f3c-routine]", notice);
        }

        // ---- the names the runner speaks ----------------------------------------------------------

        [Fact]
        public void The_notify_names_the_runner_uses_are_the_notify_handler_s_own()
        {
            // ⚠️ The runner reaches a person by resolving a handler and speaking its tape, exactly as a step
            // does — so these names must BE the handler's. Aliases make this true by construction; this test is
            // what fails if one of them is ever written out by hand again and drifts.
            string command = NotifyTaskHandler.TASK_COMMAND_ID;
            string send = NotifyTaskHandler.SEND_CLI_ARG;
            string target = NotifyTaskHandler.TARGET_PARAM;
            string message = NotifyTaskHandler.MESSAGE_PARAM;

            Assert.Equal(RoutineNotify.COMMAND_ID, command);
            Assert.Equal(RoutineNotify.SEND_ARG, send);
            Assert.Equal(RoutineNotify.TARGET_PARAM, target);
            Assert.Equal(RoutineNotify.MESSAGE_PARAM, message);
        }
    }
}