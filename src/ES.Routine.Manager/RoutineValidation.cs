using ES.Routine.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;
using EPR = ES.Proto.Routine;

namespace ES.Routine.Manager
{
    /// <summary>
    /// What the routine manager REFUSES to save, and what it merely doubts.
    ///
    /// ⚠️ The rules live here rather than in the console, because the manager is what stores a routine: the web
    /// client, the HTTP trigger and a script all save through the same call, and a rule enforced in one client
    /// is not a rule. The console displays what this returns; it does not decide.
    ///
    /// ⚠️ REFUSE only what cannot work; WARN about what might not. Roger's call, 2026-10-01, and the right one:
    /// an operator refused for something legitimate learns to route around the check, while a warning that
    /// names the doubt is read once and understood. A routine is saveable with warnings.
    ///
    /// ⚠️ A roster the manager cannot resolve is a WARNING, never a refusal. The manager failing to see the
    /// estate is not the operator's mistake, and it must not become a save that cannot succeed.
    ///
    /// Pure: the handlers, the sets and the rosters are all passed in, so every rule can be pinned by a test
    /// with no engine, no file and no run.
    /// </summary>
    public static class RoutineValidation
    {
        /// <summary>
        /// The roster name the manager serves the notify targets under — the same one a `NotifyTarget` step
        /// parameter names, because this is the same set of names.
        /// </summary>
        const string NOTIFY_TARGETS = "notifyTargets";

        /// <summary>What the routine-level failure target is called in a message, since no handler declares it.</summary>
        const string NOTIFY_ON_FAIL = "NotifyOnFail";
        /// <summary>
        /// Everything the manager can look a value up in. A roster that is ABSENT could not be checked.
        /// </summary>
        public class Values
        {
            /// <summary>The permitted values for Choice parameters, by set name.</summary>
            public IDictionary<string, IList<string>> Sets =
                new Dictionary<string, IList<string>>(StringComparer.OrdinalIgnoreCase);

            /// <summary>The things that exist, by roster name: agents, routines, notifyTargets.</summary>
            public IDictionary<string, IList<string>> Rosters =
                new Dictionary<string, IList<string>>(StringComparer.OrdinalIgnoreCase);
        }

        public class Report
        {
            /// <summary>Reasons the routine cannot work. Any of these refuses the save.</summary>
            public IList<string> Errors { get; } = new List<string>();

            /// <summary>Things worth knowing. The save goes through.</summary>
            public IList<string> Warnings { get; } = new List<string>();

            public bool CanSave => Errors.Count == 0;
        }

        public static Report Validate(EPR.Routine routine, IList<IRoutineTaskHandler> handlers, Values values)
        {
            Report report = new Report();

            if (routine == null)
            {
                report.Errors.Add("There is no routine to save.");

                return report;
            }

            if (values == null)
                values = new Values();

            // ⚠️ What earlier steps have put on the run — this is the tape, computed as the runner will build
            // it: one name per value, and a step's own parameters count.
            HashSet<string> onTheRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Which step set a name by hand, so a repeated one can be reported as the REPLACEMENT it is.
            Dictionary<string, int> setBy = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (int index = 0; index < routine.Tasks.Count; index++)
            {
                EPR.RoutineTask task = routine.Tasks[index];
                string where = $"step {index + 1} ({task.Command})";

                IRoutineTaskHandler handler = FindHandler(handlers, task.Command);

                if (handler == null)
                {
                    report.Errors.Add($"{where}: there is no task handler for that command.");

                    continue;
                }

                string method = MethodOf(task.Command);

                if (!handler.ParametersForCliArg.ContainsKey(method))
                {
                    report.Errors.Add($"{where}: [{handler.TaskCommandId}] has no method [{method}]. "
                                      + $"It has: {string.Join(", ", handler.ParametersForCliArg.Keys)}.");

                    continue;
                }

                IList<TaskParameter> declared = handler.ParametersForCliArg[method];

                // ⚠️ This step's own parameters go on the run FIRST, so a Keys may name a value the step sets
                // itself. Guarding a value your own step provides is the commonest shape there is (every
                // self-test of ours did it), and warning about it would make the warning worthless.
                foreach (var pair in task.Parameters.Pairs)
                {
                    if (pair != null && !string.IsNullOrWhiteSpace(pair.Key))
                        onTheRun.Add(pair.Key);
                }

                foreach (TaskParameter parameter in declared)
                {
                    if (parameter.Direction == TaskParameterDirection.Out)
                        continue;

                    string value = ReadValue(task, parameter.Name);
                    bool present = !string.IsNullOrWhiteSpace(value);

                    if (!present)
                    {
                        if (parameter.Required)
                            report.Errors.Add($"{where}: {parameter.Name} is required and has no value.");

                        continue;
                    }

                    CheckValue(report, values, where, parameter, value, onTheRun);
                }

                // What the step WRITES, for the steps after it.
                //
                // ⚠️ A step can NAME its own output: Agent Run and Http take `OutputKey=<name>` and write the
                // answer under that name, so the key on the tape is the VALUE, not "OutputKey". Adding the
                // parameter name alone made every correct routine warn — "GuardKey names [Summary], which
                // nothing earlier on this run sets" — on the routine's own producer. A handler with a fixed
                // output (Git's HistoryOutput) sets no such input, and its parameter name IS the tape key.
                foreach (TaskParameter parameter in declared)
                {
                    if (parameter.Direction != TaskParameterDirection.Out)
                        continue;

                    string named = ReadValue(task, parameter.Name);

                    onTheRun.Add(string.IsNullOrWhiteSpace(named) ? parameter.Name : named.Trim());
                }

                // ⚠️ Only the values a step sets ITSELF, not the parameters its handler declares. Two Guard
                // steps will always both have a GuardTest — warning about that is noise, and noise is how a
                // warning stops being read. A name a routine sets by hand in two places is the real signal:
                // the later one replaces the earlier for the rest of the run, invisibly.
                foreach (var pair in task.Parameters.Pairs)
                {
                    if (pair == null || string.IsNullOrWhiteSpace(pair.Key))
                        continue;

                    bool isDeclared = declared.Any(d => string.Equals(d.Name, pair.Key, StringComparison.OrdinalIgnoreCase));

                    if (isDeclared)
                        continue;

                    if (setBy.TryGetValue(pair.Key, out int earlier))
                        report.Warnings.Add($"{where}: {pair.Key} was set by step {earlier + 1} too — this step "
                                            + "replaces it for the rest of the run.");
                    else
                        setBy[pair.Key] = index;
                }
            }

            // The routine's own failure target is a REFERENCE exactly like a step's, so it is checked by the
            // SAME rule rather than by a second copy of it: an unknown target is refused, an unreadable roster
            // warns. ⚠️ A routine that names nobody is the default and says nothing — most routines have nothing
            // to report, and a warning on every save would be noise.
            //
            // Checked last, after the steps, because that is the order an author reads: the steps ARE the
            // routine, and this is one line about what happens when they do not work.
            if (!string.IsNullOrWhiteSpace(routine.Notifyonfail))
            {
                CheckValue(report, values, $"routine [{routine.Routinename}]",
                           new TaskParameter
                           {
                               Name = NOTIFY_ON_FAIL,
                               Description = "who to tell when a run fails",
                               Kind = TaskParameterKind.Reference,
                               Source = NOTIFY_TARGETS
                           },
                           routine.Notifyonfail.Trim(),
                           onTheRun);
            }

            return report;
        }

        private static void CheckValue(Report report, Values values, string where, TaskParameter parameter,
                                       string value, HashSet<string> onTheRun)
        {
            if (parameter.Kind == TaskParameterKind.Choice)
            {
                if (!values.Sets.TryGetValue(parameter.Source ?? string.Empty, out IList<string> set))
                {
                    report.Warnings.Add($"{where}: {parameter.Name} is [{value}], and the value set "
                                        + $"[{parameter.Source}] was not found — so it was not checked.");

                    return;
                }

                if (!Contains(set, value))
                    report.Errors.Add($"{where}: {parameter.Name} is [{value}], which is not one of: "
                                      + $"{string.Join(", ", set)}.");

                return;
            }

            if (parameter.Kind == TaskParameterKind.Reference)
            {
                if (!values.Rosters.TryGetValue(parameter.Source ?? string.Empty, out IList<string> roster))
                {
                    report.Warnings.Add($"{where}: {parameter.Name} is [{value}]; the routine manager cannot "
                                        + $"check [{parameter.Source}] from here, so nothing verified it.");

                    return;
                }

                if (!Contains(roster, value, RosterIgnoresCase(parameter.Source)))
                {
                    string noun = Noun(parameter.Source);

                    report.Errors.Add(roster.Count == 0
                        ? $"{where}: there is no {noun} [{value}] — there are none at all."
                        : $"{where}: there is no {noun} [{value}]. Known: {string.Join(", ", roster)}.");
                }

                return;
            }

            if (parameter.Kind == TaskParameterKind.Keys && !onTheRun.Contains(value))
            {
                // ⚠️ A warning, not a refusal: a routine written to be triggered with a payload legitimately
                // names values nothing in it sets, and refusing that would forbid a shape the estate uses.
                report.Warnings.Add($"{where}: {parameter.Name} names [{value}], which nothing earlier on this "
                                    + "run sets. A trigger payload can supply it, so this is only a warning.");
            }
        }

        private static IRoutineTaskHandler FindHandler(IList<IRoutineTaskHandler> handlers, string command)
        {
            string id = CommandId(command);

            if (handlers == null || string.IsNullOrWhiteSpace(id))
                return null;

            foreach (IRoutineTaskHandler handler in handlers)
            {
                if (TaskCommandIds.Matches(handler.TaskCommandId, id))
                    return handler;
            }

            return null;
        }

        private static string CommandId(string command) => FirstWord(command, 0);

        private static string MethodOf(string command) => FirstWord(command, 1);

        private static string FirstWord(string command, int position)
        {
            string[] parts = (command ?? string.Empty).Split(' ');

            return parts.Length > position ? parts[position].Trim() : string.Empty;
        }

        private static string ReadValue(EPR.RoutineTask task, string key)
        {
            if (task == null || task.Parameters == null || task.Parameters.Pairs == null)
                return string.Empty;

            string found = string.Empty;

            // Newest wins, as on the run's tape.
            foreach (var pair in task.Parameters.Pairs)
            {
                if (pair != null && string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    found = pair.Value ?? string.Empty;
            }

            return found;
        }

        private static bool Contains(IList<string> values, string value, bool ignoreCase = true)
        {
            foreach (string candidate in values)
            {
                if (string.Equals(candidate, value.Trim(), ignoreCase
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// ⚠️ A Reference is an IDENTITY, so it is compared the way the thing that CONSUMES it compares.
        ///
        /// The engine resolves an agent id with a plain `Dictionary&lt;string, Agent&gt;` — case-SENSITIVE — so
        /// `frontdesk` is not `frontDesk`, and accepting it here would be the exact failure this validation
        /// exists to stop (it is Roger's own example). Notify and Route look their names up case-INSENSITIVELY
        /// (`StringComparer.OrdinalIgnoreCase`), so refusing a case difference there would be a false refusal.
        ///
        /// An unknown roster is treated as strict: a value that silently fails at 07:00 is worse than a
        /// refusal now, and the editor offers the exact spelling anyway.
        ///
        /// ⚠️ Named for the answer it gives the CALLER ("does this roster ignore case") rather than for the
        /// concept ("is this an identity"), because the first version described the concept and was passed to
        /// a parameter that meant the opposite — which inverted the rule for both rosters and passed every
        /// test except the two that mattered.
        /// </summary>
        private static bool RosterIgnoresCase(string source) =>
            string.Equals(source, "routines", StringComparison.OrdinalIgnoreCase)
            || string.Equals(source, "notifyTargets", StringComparison.OrdinalIgnoreCase);

        /// <summary>What to call a thing in a message, so it reads as a sentence rather than a field name.</summary>
        private static string Noun(string source)
        {
            if (string.Equals(source, "agents", StringComparison.OrdinalIgnoreCase)) return "agent";
            if (string.Equals(source, "routines", StringComparison.OrdinalIgnoreCase)) return "routine";
            if (string.Equals(source, "notifyTargets", StringComparison.OrdinalIgnoreCase)) return "notify target";
            if (string.Equals(source, "models", StringComparison.OrdinalIgnoreCase)) return "model";
            if (string.Equals(source, "connections", StringComparison.OrdinalIgnoreCase)) return "connection";
            if (string.Equals(source, "skills", StringComparison.OrdinalIgnoreCase)) return "skill";
            if (string.Equals(source, "tools", StringComparison.OrdinalIgnoreCase)) return "tool";
            if (string.Equals(source, "hosts", StringComparison.OrdinalIgnoreCase)) return "host";

            return source ?? "value";
        }
    }
}
