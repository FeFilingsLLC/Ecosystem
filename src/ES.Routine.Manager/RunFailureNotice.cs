using System;
using System.Collections.Generic;
using EPR = ES.Proto.Routine;

namespace ES.Routine.Manager
{
    /// <summary>
    /// What a FAILING run tells a person, when the routine names somebody to tell (`Routine.notifyonfail`).
    ///
    /// ⚠️ WHY THE RUNNER SENDS IT AND NOT THE STEP. A step that can stop a run reaches a person itself (a Guard
    /// does, through the Notify handler). A step that merely FAILS cannot: whatever follows it never runs,
    /// because a failing step ends the run — so a routine that has quietly stopped working at 05:00 looks
    /// exactly like one with nothing to do. The runner is the one place every failure passes through.
    ///
    /// ⚠️ Pure, so the wording is testable without standing up a run store or sending anything: the same reason
    /// the other decision rules here are split out.
    /// </summary>
    public static class RunFailureNotice
    {
        /// <summary>The rule, in one place: a routine that names nobody tells nobody.</summary>
        public static bool ShouldSend(string notifyOnFail) => !string.IsNullOrWhiteSpace(notifyOnFail);

        /// <summary>
        /// The sentence the owner reads. It names the routine, the run, which step failed and why — the four
        /// things needed to decide whether to look now or to change the routine.
        ///
        /// ⚠️ The step is named by its COMMAND as well as its number: "step 5 of 8" sends a reader to a list
        /// they cannot see from a mail client, and "Run Run" is what the routine's own editor shows them.
        /// </summary>
        public static string Compose(EPR.Routine routine, EPR.RoutineRun run, string reason)
        {
            string name = routine == null ? null : routine.Routinename;

            if (string.IsNullOrWhiteSpace(name))
                name = routine == null || string.IsNullOrWhiteSpace(routine.Routineid) ? "a routine" : routine.Routineid;

            string runId = run == null ? "(no run)" : run.Runid;

            string where = Step(routine, run);

            string why = string.IsNullOrWhiteSpace(reason) ? "no reason was recorded" : reason.Trim();

            return $"Routine [{name}] run {runId} FAILED{where}.\n\n{why}\n\n"
                   + "Nothing after the failing step ran. This routine's runs list has the full tape.";
        }

        /// <summary>
        /// " at step 5 of 8 (Run Run)" — or as much of it as is known. A run that failed outside a step (a
        /// trigger refused, a fan-out that could not start) has no step to name, and says so rather than
        /// inventing one.
        /// </summary>
        static string Step(EPR.Routine routine, EPR.RoutineRun run)
        {
            if (routine == null)
                return string.Empty;

            int index = run == null ? 0 : run.Stepindex;

            if (index <= 0 || index > routine.Tasks.Count)
                return " before its first step";

            string command = routine.Tasks[index - 1] == null ? string.Empty : routine.Tasks[index - 1].Command;

            return $" at step {index} of {routine.Tasks.Count}"
                   + (string.IsNullOrWhiteSpace(command) ? string.Empty : $" ({command})");
        }
    }
}