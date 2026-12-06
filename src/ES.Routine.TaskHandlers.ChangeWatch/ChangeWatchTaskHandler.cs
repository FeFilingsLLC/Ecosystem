using ES.Routine.Interfaces;
using ES.Routine.TaskHandlers.NotifyTask;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.IO;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ES.Routine.TaskHandlers.ChangeWatchTask
{
    /// <summary>
    /// Watches a value and decides whether the REST OF THE RUN is worth doing.
    ///
    /// This is a routine's ability to NOTICE. Every routine in this estate spends a full agent run
    /// discovering that nothing changed — KB verification on hosts nobody touched, email triage on an
    /// empty inbox, deploy-watching with no new commits — and a model call spent rediscovering a known
    /// state is the most expensive way there is to do nothing.
    ///
    /// <code>
    /// Change Watch   ChangeKey=KbReindexHash
    ///                ChangeOnNoChange=Skip
    ///
    /// Change Watch   ChangeKey=InboxMessageCount
    ///                ChangeCompare=value
    ///                ChangeOnNoChange=Stop
    ///                ChangeNotify=Owner
    /// </code>
    ///
    /// The value it compares against is what this value was LAST TIME, kept in a state file under the
    /// app data directory. Three answers:
    ///
    /// <list type="bullet">
    /// <item><c>FIRST</c> — never watched before, so the run carries on: "I do not know yet" is not
    /// "unchanged", and treating it as unchanged would skip the work on the run that has the most to do.</item>
    /// <item><c>CHANGED</c> — the run carries on.</item>
    /// <item><c>UNCHANGED</c> — <c>ChangeOnNoChange</c> decides: <c>Skip</c> the rest of the run,
    /// <c>Stop</c> it as a failure, or <c>Continue</c> anyway.</item>
    /// </list>
    ///
    /// ⚠️ <b><c>Stop</c> is the author ASSERTING that a change should have happened by now</b> — a deploy
    /// watcher that has seen no new commit, a hash that has not moved because the job that moves it is dead.
    /// That is a failure and it reads as one, with the reason on the tape where the runner finds it.
    /// <c>Skip</c> is the opposite statement: nothing changed, so there is nothing to do. It ends the run
    /// through <see cref="IRoutineSkip"/>, which gives the run its own state and its own line in the history —
    /// a routine that has quietly done nothing for a week must not look like a routine that is working.
    ///
    /// ⚠️ A key that is not on the tape at all is a DEFECT in the routine and fails the run; a key that is
    /// there holding an empty value is a legitimate value to watch (an agent that answered "nothing found"
    /// wrote an empty value, and an empty value that stays empty is exactly the "nothing changed" this
    /// handler exists to catch).
    /// </summary>
    public class ChangeWatchTaskHandler : IRoutineTaskHandler, IRoutineSkip
    {
        #region Constants
        const string TASK_COMMAND_ID = "Change";
        const string WATCH_CLI_ARG = "Watch";

        const string KEY_PARAM = "ChangeKey";
        const string COMPARE_PARAM = "ChangeCompare";
        const string ONNOCHANGE_PARAM = "ChangeOnNoChange";
        const string STORE_PARAM = "ChangeStore";
        const string NOTIFY_PARAM = "ChangeNotify";

        const string RESULT_PARAM = "ChangeResult";
        const string WAS_PARAM = "ChangeWas";
        const string NOW_PARAM = "ChangeNow";
        const string VERDICT_PARAM = "ChangeVerdict";

        /// <summary>
        /// Where the console gets the two closed sets. A Choice names a set in the handler-values config file
        /// rather than a list in this class, so the owner can change what is offered without a redeploy — and
        /// so the console and this handler cannot disagree about what is allowed.
        /// </summary>
        public const string COMPARE_SOURCE = "changecompare";
        public const string ONNOCHANGE_SOURCE = "changeonnochange";

        /// <summary>Where a handler leaves the reason for its own failure. The runner reads this when a
        /// step returns false, and only from the step that failed.</summary>
        public const string RUN_MESSAGE_PARAM = "RunMessage";

        const string COMPARE_VALUE = "value";
        const string COMPARE_HASH = "hash";

        const string ONNOCHANGE_SKIP = "Skip";
        const string ONNOCHANGE_STOP = "Stop";
        const string ONNOCHANGE_CONTINUE = "Continue";

        const string FIRST = "FIRST";
        const string CHANGED = "CHANGED";
        const string UNCHANGED = "UNCHANGED";

        const string STORE_PREFIX = "change-";
        const string STORE_SUFFIX = ".state";
        const string HASH_PREFIX = "sha256:";
        #endregion

        #region Members
        Dictionary<string, IList<TaskParameter>> _parametersForCliArgs = new Dictionary<string, IList<TaskParameter>>()
        {
            { WATCH_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(KEY_PARAM, "The value to watch. Pick one the run already holds — a hash an "
                                     + "agent wrote, a count, a timestamp.", "KbReindexHash", TaskParameterKind.Keys),
                    TaskParameter.Optional(COMPARE_PARAM, "Compare the value itself, or a hash of it. A hash "
                                           + "keeps an agent's output out of the state file.", COMPARE_VALUE,
                                           TaskParameterKind.Choice, COMPARE_SOURCE),
                    TaskParameter.Optional(ONNOCHANGE_PARAM, "What to do when nothing changed: end the run here "
                                           + "(Skip), fail it because you expected a change (Stop), or carry on "
                                           + "anyway.", ONNOCHANGE_SKIP, TaskParameterKind.Choice,
                                           ONNOCHANGE_SOURCE),
                    TaskParameter.Optional(STORE_PARAM, "Where the last-seen value is kept. Two routines watching "
                                           + "the same value share the default store, which is what you want "
                                           + "unless they watch it on different clocks.", "kb-reindex",
                                           TaskParameterKind.Text),
                    TaskParameter.Optional(NOTIFY_PARAM, "Tell this person when the run stops because a change "
                                           + "never came.", "Owner", TaskParameterKind.Reference, "notifyTargets"),

                    TaskParameter.Out(RESULT_PARAM, "FIRST, CHANGED or UNCHANGED."),
                    TaskParameter.Out(WAS_PARAM, "What the store held before."),
                    TaskParameter.Out(NOW_PARAM, "What it holds now."),
                    TaskParameter.Out(VERDICT_PARAM, "The sentence, when the run ends early.")
                }
            }
        };
        #endregion

        #region Properties
        public string TaskCommandId => TASK_COMMAND_ID;

        public IList<string> AvailableCliArgs => new List<string>() { WATCH_CLI_ARG };

        public IDictionary<string, IList<TaskParameter>> ParametersForCliArg => _parametersForCliArgs;
        #endregion

        #region Task
        /// <summary>
        /// Observe the value, compare it with the last one, and decide whether the run goes on.
        ///
        /// Pure with respect to the run: everything comes from the command, the tape and the state file, and
        /// nothing is held in a field — handler instances come from a class registry and may be shared between
        /// runs.
        /// </summary>
        public bool ExecuteTask(string taskCommandString, Configuration config)
        {
            try
            {
                if (config == null)
                {
                    Logging.Error($"{TASK_COMMAND_ID} task has no configuration to read from.");

                    return false;
                }

                string key = (ReadValue(config, KEY_PARAM) ?? string.Empty).Trim();

                if (key.Length == 0)
                {
                    return Fail(config, $"{KEY_PARAM} is required and was empty. Name the value to watch "
                                        + "(e.g. ChangeKey=KbReindexHash).");
                }

                if (!TryReadTapeValue(config, key, out string raw))
                {
                    // Naming what was looked for, and what the run does hold, is the difference between a
                    // message an operator can act on and one they have to go and investigate.
                    return Fail(config, $"[{key}] is not on this run's values, so there is nothing to watch. "
                                        + DescribeTape(config));
                }

                string compare = (ReadValue(config, COMPARE_PARAM) ?? string.Empty).Trim();

                if (compare.Length == 0)
                    compare = COMPARE_VALUE;

                if (!TryObserve(compare, raw, out string observed, out string compareError))
                    return Fail(config, compareError);

                string store = StoreName(config, key);

                if (!TryReadStore(store, out string was))
                {
                    return Fail(config, $"I could not read the state file for [{store}], so I cannot tell whether "
                                        + $"[{key}] changed.");
                }

                SetTapeValue(config, NOW_PARAM, observed);

                if (was.Length == 0)
                {
                    // ⚠️ No stored value: this is the FIRST time the value has been watched, and "I do not know
                    // yet" is not "unchanged". Treating it as unchanged would skip the work on the very run
                    // that has the most to do.
                    SetTapeValue(config, WAS_PARAM, string.Empty);
                    SetTapeValue(config, RESULT_PARAM, FIRST);

                    if (!SaveStore(store, observed))
                        return Fail(config, $"I could not write the state file for [{store}].");

                    Logging.Info($"{TASK_COMMAND_ID} {WATCH_CLI_ARG}: [{key}] is [{observed}] — first time it has "
                                 + "been watched, so the run carries on");

                    return true;
                }

                SetTapeValue(config, WAS_PARAM, was);

                if (!string.Equals(was, observed, StringComparison.Ordinal))
                {
                    SetTapeValue(config, RESULT_PARAM, CHANGED);

                    if (!SaveStore(store, observed))
                        return Fail(config, $"I could not write the state file for [{store}].");

                    Logging.Info($"{TASK_COMMAND_ID} {WATCH_CLI_ARG}: [{key}] changed from [{was}] to [{observed}]");

                    return true;
                }

                // Nothing changed. The routine decides what that means.
                SetTapeValue(config, RESULT_PARAM, UNCHANGED);

                string sentence = $"[{key}] is still [{observed}] — it has not changed since the last time this "
                                  + "routine ran";

                SetTapeValue(config, VERDICT_PARAM, sentence);

                string onNoChange = (ReadValue(config, ONNOCHANGE_PARAM) ?? string.Empty).Trim();

                if (onNoChange.Length == 0)
                    onNoChange = ONNOCHANGE_SKIP;

                if (string.Equals(onNoChange, ONNOCHANGE_CONTINUE, StringComparison.OrdinalIgnoreCase))
                {
                    // Carried on with nothing to do. It is a warning, not a clean step: "carried on" and "had
                    // something to do" are different things, and a run whose history cannot tell them apart
                    // is a run that lies.
                    Logging.Warn($"{TASK_COMMAND_ID} {WATCH_CLI_ARG} carried on with nothing changed: {sentence}");

                    return true;
                }

                if (string.Equals(onNoChange, ONNOCHANGE_STOP, StringComparison.OrdinalIgnoreCase))
                {
                    // ⚠️ Stop is the author saying a change was DUE. That is a failure, and the reason has to
                    // be on the tape where the runner looks — plus told to a person, because a run that stops
                    // here is the last step that runs.
                    string reason = $"{sentence}, and {ONNOCHANGE_PARAM}={ONNOCHANGE_STOP} says a change was "
                                    + "expected by now";

                    SetTapeValue(config, RUN_MESSAGE_PARAM, reason);

                    Logging.Warn($"{TASK_COMMAND_ID} {WATCH_CLI_ARG}: {reason}");

                    Notify(config, reason);

                    return false;
                }

                if (!string.Equals(onNoChange, ONNOCHANGE_SKIP, StringComparison.OrdinalIgnoreCase))
                {
                    return Fail(config, $"{ONNOCHANGE_PARAM} [{onNoChange}] is none of {ONNOCHANGE_SKIP}, "
                                        + $"{ONNOCHANGE_STOP} or {ONNOCHANGE_CONTINUE}.");
                }

                // Skip: the run ends here, successfully, through IRoutineSkip — "nothing to do" is an answer,
                // and the runner records it as its own state with this sentence attached.
                Logging.Info($"{TASK_COMMAND_ID} {WATCH_CLI_ARG}: {sentence} — the rest of the run is skipped");

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to execute {TASK_COMMAND_ID} task command {taskCommandString}", exc);

                return false;
            }
        }

        /// <summary>
        /// Did this step decide the rest of the run is not worth doing?
        ///
        /// ⚠️ Read from the TAPE rather than remembered in a field: handler instances come from a class registry
        /// and may be shared between runs, so a handler that remembers what it decided is a handler that can
        /// end somebody else's run. The tape is also what the run's history is built from, so the decision and
        /// the reason for it are the same fact.
        /// </summary>
        public bool TryGetSkip(string taskCommandString, Configuration config, out string note)
        {
            note = string.Empty;

            if (config == null)
                return false;

            if (!string.Equals(Method(taskCommandString), WATCH_CLI_ARG, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.Equals(ReadValue(config, RESULT_PARAM), UNCHANGED, StringComparison.OrdinalIgnoreCase))
                return false;

            string onNoChange = (ReadValue(config, ONNOCHANGE_PARAM) ?? string.Empty).Trim();

            if (onNoChange.Length > 0
                && !string.Equals(onNoChange, ONNOCHANGE_SKIP, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            note = ReadValue(config, VERDICT_PARAM);

            return true;
        }
        #endregion

        #region Observing
        /// <summary>
        /// The value as it will be COMPARED and STORED. Returns FALSE when the mode is not one this handler
        /// implements, so the caller can tell "the routine is wrong" apart from "nothing changed".
        /// </summary>
        private static bool TryObserve(string compare, string raw, out string observed, out string error)
        {
            error = null;
            observed = (raw ?? string.Empty).Trim();

            if (string.Equals(compare, COMPARE_VALUE, StringComparison.OrdinalIgnoreCase))
                return true;

            if (string.Equals(compare, COMPARE_HASH, StringComparison.OrdinalIgnoreCase))
            {
                observed = HASH_PREFIX + Hash(observed);

                return true;
            }

            observed = string.Empty;
            error = $"{COMPARE_PARAM} [{compare}] is neither {COMPARE_VALUE} nor {COMPARE_HASH}.";

            return false;
        }

        /// <summary>
        /// A stable digest, so a state file can hold the fact that something an agent wrote has changed without
        /// holding what it wrote. The value may be an agent's output, and a state file is read by whoever looks
        /// at the directory.
        /// </summary>
        private static string Hash(string value)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] digest = sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? string.Empty));
                StringBuilder text = new StringBuilder(digest.Length * 2);

                foreach (byte b in digest)
                    text.Append(b.ToString("x2", CultureInfo.InvariantCulture));

                return text.ToString();
            }
        }

        /// <summary>
        /// Where the last-seen value lives.
        ///
        /// ⚠️ Keyed by the VALUE being watched, not by the routine: "when did this last change" is a property
        /// of the value, so two routines watching it agree rather than each keeping its own idea of when it
        /// last moved. A routine that wants its own clock names <c>ChangeStore</c>.
        ///
        /// The name is sanitised rather than rejected: a value can be named with characters a file name cannot
        /// hold, and refusing to watch it because of that would be the wrong trade.
        /// </summary>
        private static string StoreName(Configuration config, string key)
        {
            string named = (ReadValue(config, STORE_PARAM) ?? string.Empty).Trim();

            return Sanitise(named.Length > 0 ? named : key);
        }

        private static string Sanitise(string name)
        {
            StringBuilder clean = new StringBuilder();

            foreach (char c in name ?? string.Empty)
                clean.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-');

            return clean.Length == 0 ? "default" : clean.ToString();
        }

        /// <summary>
        /// The last-seen value, or empty when there is none yet.
        ///
        /// ⚠️ "No file" and "I could not read it" are deliberately the same answer here, and the safe one: both
        /// mean the run has nothing to compare against, and the direction that does the WORK is the safe
        /// direction. A watcher that skipped the work because it could not read its own state would be a
        /// watcher that quietly stops watching.
        /// </summary>
        private bool TryReadStore(string store, out string value)
        {
            value = string.Empty;

            if (!TryStorePath(store, out string path))
                return false;

            if (!Files.TryReadFile(path, out string content, false))
                return true;

            value = (content ?? string.Empty).Trim();

            return true;
        }

        private bool SaveStore(string store, string value)
        {
            if (!TryStorePath(store, out string path))
                return false;

            return Files.TrySaveToFile(path, value);
        }

        /// <summary>
        /// The directory the state files live in — the same app data directory every other handler config lives
        /// in, so the state of a watch is where the owner would look for it.
        ///
        /// ⚠️ Virtual for exactly one reason: the estate's Linux file system hardcodes <c>/rt/appData</c>, which
        /// exists only on the boxes that run the harness. A test that cannot point this somewhere else cannot
        /// test the store at all — and the store is the half of this handler that has to be right, because it is
        /// what "last time" means.
        /// </summary>
        protected virtual string StoreFolder()
        {
            IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

            return fs == null ? null : fs.LocalAppData;
        }

        private bool TryStorePath(string store, out string path)
        {
            path = null;

            string folder = StoreFolder();

            if (string.IsNullOrWhiteSpace(folder))
            {
                Logging.Error($"No app data directory available to keep the {TASK_COMMAND_ID} state for [{store}]");

                return false;
            }

            path = Path.Combine(folder, STORE_PREFIX + store + STORE_SUFFIX);

            return true;
        }
        #endregion

        #region Notifying
        /// <summary>
        /// Tell someone the run stopped, through Notify's own targets, so who and how stay in one place. A
        /// failure here is logged and swallowed by design: not reaching a person must not change what the
        /// watch decided.
        /// </summary>
        private static void Notify(Configuration config, string message)
        {
            string target = (ReadValue(config, NOTIFY_PARAM) ?? string.Empty).Trim();

            if (target.Length == 0)
                return;

            try
            {
                Configuration note = new Configuration();

                note.Pairs.Add(new ConfigPair() { Key = NotifyTaskHandler.TARGET_PARAM, Value = target });
                note.Pairs.Add(new ConfigPair() { Key = NotifyTaskHandler.MESSAGE_PARAM, Value = message });

                if (!new NotifyTaskHandler().ExecuteTask($"{NotifyTaskHandler.TASK_COMMAND_ID} {NotifyTaskHandler.SEND_CLI_ARG}", note))
                    Logging.Warn($"{TASK_COMMAND_ID} {WATCH_CLI_ARG} could not notify [{target}] of: {message}");
            }
            catch (Exception exc)
            {
                Logging.Error($"{TASK_COMMAND_ID} {WATCH_CLI_ARG} failed to notify [{target}]", exc);
            }
        }
        #endregion

        #region Tape
        /// <summary>The method a command names — "Change Watch" is the method "Watch".</summary>
        private static string Method(string taskCommandString)
        {
            string[] parts = (taskCommandString ?? string.Empty)
                .Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            return parts.Length > 1 ? parts[1] : string.Empty;
        }

        /// <summary>
        /// ⚠️ The tape carries every earlier step's PARAMETERS as well as their outputs — the runner puts each
        /// task's parameters on it as the run reaches that step — so a key can appear more than once and this
        /// takes the LAST one. The newest value is the current step's own parameter, which is the one the step
        /// was written with; taking the first hands the step an earlier step's value.
        /// </summary>
        private static string ReadValue(Configuration config, string key)
        {
            if (config == null || config.Pairs == null)
                return string.Empty;

            string found = string.Empty;

            foreach (ConfigPair pair in config.Pairs)
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    found = pair.Value;

            return found;
        }

        /// <summary>
        /// The most recent value for a key, and whether the key was on the tape at all — the difference between
        /// a value to watch and a misconfigured routine.
        /// </summary>
        private static bool TryReadTapeValue(Configuration config, string key, out string value)
        {
            value = string.Empty;
            bool found = false;

            if (config == null || config.Pairs == null)
                return false;

            foreach (ConfigPair pair in config.Pairs)
            {
                if (!string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    continue;

                value = pair.Value ?? string.Empty;
                found = true;
            }

            return found;
        }

        /// <summary>
        /// Write an output. The most recent pair for the key is updated in place rather than a second pair being
        /// added, so a run's outputs do not accumulate duplicates of themselves; a key that is not on the tape
        /// yet is appended at the end.
        /// </summary>
        private static void SetTapeValue(Configuration config, string key, string value)
        {
            ConfigPair latest = null;

            foreach (ConfigPair pair in config.Pairs)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    latest = pair;
            }

            if (latest != null)
            {
                latest.Value = value;

                return;
            }

            config.Pairs.Add(new ConfigPair() { Key = key, Value = value });
        }

        /// <summary>
        /// What the tape actually holds, for a key that is not on it. Named values only — printing their
        /// contents would put an agent's output (or a credential) in a log line.
        /// </summary>
        private static string DescribeTape(Configuration config)
        {
            List<string> names = new List<string>();

            foreach (ConfigPair pair in config.Pairs)
                names.Add(pair.Key);

            return names.Count == 0
                ? "This run has no values at all."
                : $"This run holds: {string.Join(", ", names)}.";
        }

        /// <summary>A defect in the routine: the reason goes where the runner looks, and the run fails.</summary>
        private static bool Fail(Configuration config, string reason)
        {
            SetTapeValue(config, RUN_MESSAGE_PARAM, reason);

            Logging.Warn($"{TASK_COMMAND_ID} {WATCH_CLI_ARG}: {reason}");

            return false;
        }
        #endregion
    }
}