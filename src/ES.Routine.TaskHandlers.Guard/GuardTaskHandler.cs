using ES.Routine.Interfaces;
using ES.Routine.TaskHandlers.NotifyTask;
using Fe.Core;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ES.Routine.TaskHandlers.GuardTask
{
    /// <summary>
    /// Checks a value and stops the run when the check fails.
    ///
    /// This is a routine's ability to REFUSE. Without it the only thing that can decline to
    /// carry on is an agent noticing something wrong, which costs a model call and — worse —
    /// can be talked out of it. A guard is decided by the run's own values, costs nothing,
    /// and fails the run loudly.
    ///
    /// <code>
    /// Guard Check   GuardKey=DiskFreeGB
    ///               GuardTest=atLeast:20
    ///               GuardMessage=Not enough room to start the export
    ///
    /// Guard Check   GuardKey=VerifyResult
    ///               GuardTest=contains:CONFIRMED
    ///               GuardNotify=Owner
    /// </code>
    ///
    /// ⚠️ <b>A guard that cannot be evaluated fails the run.</b> A missing key, an unknown
    /// test, a regular expression that will not compile — every one of those is a DEFECT in
    /// the routine, and the one thing it must never do is pass. A step that quietly does
    /// nothing is indistinguishable from a step that checked and was satisfied, and nobody
    /// re-reads a successful run.
    ///
    /// ⚠️ A key that is not on the tape at all is that defect; a key that is on the tape
    /// holding an empty value is a legitimate FAILED CHECK. The difference matters: an agent
    /// that answered "nothing found" wrote an empty value, and that is an answer, not a
    /// misconfiguration.
    ///
    /// ⚠️ The tape carries every earlier step's PARAMETERS as well as their outputs, so a
    /// <c>GuardKey</c> that collides with another step's parameter name (Message, Prompt,
    /// Ownership…) reads that parameter instead. Name output keys distinctly.
    ///
    /// <c>GuardNotify</c> exists because this can be the LAST step that runs: a guard that
    /// stops the run ends it, so a later Notify step never gets the chance to say why. The
    /// notification reuses <c>Notify</c>'s own targets from NotifyConfig.cfg — who, not how —
    /// and a notification that fails is logged and IGNORED: not reaching a person must not
    /// change the verdict.
    /// </summary>
    public class GuardTaskHandler : IRoutineTaskHandler, IRoutineSkip
    {
        #region Constants
        const string TASK_COMMAND_ID = "Guard";
        const string CHECK_CLI_ARG = "Check";

        const string KEY_PARAM = "GuardKey";
        const string TEST_PARAM = "GuardTest";
        const string VALUE_PARAM = "GuardValue";
        const string ONFAIL_PARAM = "GuardOnFail";
        const string MESSAGE_PARAM = "GuardMessage";
        const string NOTIFY_PARAM = "GuardNotify";

        const string RESULT_PARAM = "GuardResult";
        const string FOUND_PARAM = "GuardFound";
        const string VERDICT_PARAM = "GuardVerdict";

        /// <summary>
        /// Where the console gets the list of tests and the list of on-fail policies. A Choice names a set in
        /// the handler-values config file rather than a list in this class, so the owner can add a test form
        /// without a redeploy — and so the console and this handler cannot disagree about what is allowed.
        /// </summary>
        public const string FORMS_SOURCE = "guardforms";
        public const string ONFAIL_SOURCE = "guardonfail";

        /// <summary>Where a handler leaves the reason for its own failure. The runner reads
        /// this when a step returns false, and only from the step that failed.</summary>
        public const string RUN_MESSAGE_PARAM = "RunMessage";

        const string ONFAIL_STOP = "Stop";
        const string ONFAIL_CONTINUE = "Continue";
        const string ONFAIL_SKIP = "Skip";

        const string EQUALS_PREFIX = "equals:";
        const string CONTAINS_PREFIX = "contains:";
        const string MATCHES_PREFIX = "matches:";
        const string ATLEAST_PREFIX = "atleast:";
        const string ATMOST_PREFIX = "atmost:";
        const string NONEMPTY_TEST = "nonempty";
        const string EMPTY_TEST = "empty";

        const string PASS = "PASS";
        const string FAIL = "FAIL";
        #endregion

        #region Members
        Dictionary<string, IList<TaskParameter>> _parametersForCliArgs = new Dictionary<string, IList<TaskParameter>>()
        {
            { CHECK_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(KEY_PARAM, "The value to judge. Pick one the run already holds.",
                                     "DiskFreeGB", TaskParameterKind.Keys),
                    TaskParameter.In(TEST_PARAM, "How to judge it.", "atLeast",
                                     TaskParameterKind.Choice, FORMS_SOURCE),
                    TaskParameter.Optional(VALUE_PARAM, "What to compare against — the tests that need one say so "
                                     + "in their name.", "20", TaskParameterKind.Text),
                    TaskParameter.Optional(ONFAIL_PARAM, "Stop the run, or record the failure and carry on.",
                                           ONFAIL_STOP, TaskParameterKind.Choice, ONFAIL_SOURCE),
                    TaskParameter.Optional(MESSAGE_PARAM, "The sentence an operator reads if the check fails.",
                                           "Not enough room to start the export"),
                    TaskParameter.Optional(NOTIFY_PARAM, "Tell this person when the run stops.", "Owner",
                                           TaskParameterKind.Reference, "notifyTargets"),

                    TaskParameter.Out(RESULT_PARAM, "PASS or FAIL."),
                    TaskParameter.Out(FOUND_PARAM, "What the value actually was."),
                    TaskParameter.Out(VERDICT_PARAM, "The sentence, when the check failed.")
                }
            }
        };
        #endregion

        #region Properties
        public string TaskCommandId => TASK_COMMAND_ID;

        public IList<string> AvailableCliArgs => new List<string>() { CHECK_CLI_ARG };

        public IDictionary<string, IList<TaskParameter>> ParametersForCliArg => _parametersForCliArgs;
        #endregion

        #region Task
        /// <summary>
        /// A failed check with GuardOnFail=Skip ends the run as skipped — "not ready yet" is an
        /// answer, not a failure. Passed and Stop do not skip.
        /// </summary>
        public bool TryGetSkip(string taskCommandString, Configuration config, out string note)
        {
            note = string.Empty;

            string[] parts = (taskCommandString ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string method = parts.Length >= 2 ? parts[1] : string.Empty;
            if (!string.Equals(method, CHECK_CLI_ARG, StringComparison.OrdinalIgnoreCase))
                return false;

            string result = (ReadValue(config, RESULT_PARAM) ?? string.Empty).Trim();
            string onFail = (ReadValue(config, ONFAIL_PARAM) ?? string.Empty).Trim();
            if (!string.Equals(result, FAIL, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(onFail, ONFAIL_SKIP, StringComparison.OrdinalIgnoreCase))
                return false;

            note = (ReadValue(config, VERDICT_PARAM) ?? string.Empty).Trim();
            if (note.Length == 0)
                note = "Guard check was not satisfied; skipping the rest of the run.";
            return true;
        }

        /// <summary>
        /// Judge the value, and decide whether the run goes on.
        ///
        /// Pure with respect to the run: everything comes from the command and the tape, and
        /// nothing is held in a field — handler instances come from a class registry and may
        /// be shared between runs.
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

                if (!Judge(config, out string verdict, out bool passed))
                {
                    // The check could not be evaluated, or the value failed it and the routine
                    // said to stop. Either way the run must end as FAILED, with the reason.
                    SetTapeValue(config, RUN_MESSAGE_PARAM, verdict);

                    Logging.Warn($"{TASK_COMMAND_ID} {CHECK_CLI_ARG}: {verdict}");

                    Notify(config, verdict);

                    return false;
                }

                if (passed)
                    Logging.Info($"{TASK_COMMAND_ID} {CHECK_CLI_ARG}: {verdict}");
                else
                    // The check failed and the routine asked to carry on. It is a warning, not
                    // a clean step: "carried on" and "was satisfied" are different things, and
                    // a run whose history cannot tell them apart is a run that lies.
                    Logging.Warn($"{TASK_COMMAND_ID} {CHECK_CLI_ARG} carried on after a failed check: {verdict}");

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to execute {TASK_COMMAND_ID} task command {taskCommandString}", exc);

                return false;
            }
        }
        #endregion

        #region Judging
        /// <summary>
        /// The whole decision, so it can be tested without the tape or the registry.
        ///
        /// Returns FALSE when the run must fail — an unusable guard (a defect in the routine),
        /// or a value that failed its check where <c>GuardOnFail=Stop</c>. Returns TRUE when
        /// the run carries on, and <paramref name="passed"/> then says whether the check was
        /// actually satisfied: "carried on" and "was happy" are different things, and a step
        /// that carried on after a failed check must not read as a clean one.
        /// </summary>
        private static bool Judge(Configuration config, out string verdict, out bool passed)
        {
            verdict = string.Empty;
            passed = false;

            string key = ReadValue(config, KEY_PARAM);

            if (string.IsNullOrWhiteSpace(key))
            {
                verdict = $"{KEY_PARAM} is required and was empty. Name the value to check "
                          + "(e.g. GuardKey=DiskFreeGB).";

                return false;
            }

            key = key.Trim();

            if (!TryReadTapeValue(config, key, out string value))
            {
                // Naming what was looked for is the difference between a message an operator
                // can act on and one they have to go and investigate.
                verdict = $"[{key}] is not on this run's values, so there is nothing to check. "
                          + DescribeTape(config);

                return false;
            }

            string test = Compose(config, out string testError);

            if (testError != null)
            {
                verdict = testError;

                return false;
            }

            if (!Evaluate(test, value, out bool satisfied, out string note))
            {
                // The test itself is unusable — a defect in the routine, not a failed check.
                verdict = $"{TEST_PARAM} [{test.Trim()}] cannot be used: {note}. {DescribeForms()}";

                return false;
            }

            SetTapeValue(config, FOUND_PARAM, value);

            if (satisfied)
            {
                SetTapeValue(config, RESULT_PARAM, PASS);

                verdict = $"[{key}] is [{value}] — {note}";
                passed = true;

                return true;
            }

            string expected = $"[{key}] is [{value}], {note}";
            string sentence = Sentence(config, expected);

            SetTapeValue(config, RESULT_PARAM, FAIL);
            SetTapeValue(config, VERDICT_PARAM, sentence);

            string onFail = (ReadValue(config, ONFAIL_PARAM) ?? string.Empty).Trim();

            if (onFail.Length == 0 || string.Equals(onFail, ONFAIL_STOP, StringComparison.OrdinalIgnoreCase))
            {
                verdict = sentence;

                return false;
            }

            if (!string.Equals(onFail, ONFAIL_CONTINUE, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(onFail, ONFAIL_SKIP, StringComparison.OrdinalIgnoreCase))
            {
                verdict = $"{ONFAIL_PARAM} [{onFail}] is neither {ONFAIL_STOP}, {ONFAIL_CONTINUE} nor {ONFAIL_SKIP}.";

                return false;
            }

            // The check failed and the routine asked to carry on regardless. `satisfied` stays
            // false, so the caller logs a warning rather than a clean step; the sentence is on
            // the tape as GuardVerdict, and it is deliberately NOT written to RunMessage —
            // the runner reads that only from a step that failed, and a stale reason left there
            // would end up attached to some later, unrelated failure.
            verdict = sentence;

            return true;
        }

        /// <summary>
        /// Does the value satisfy the test? Returns FALSE when the test is unusable, so the
        /// caller can tell "the routine is wrong" apart from "the value failed the check".
        ///
        /// ⚠️ <paramref name="note"/> reads as the second half of a sentence —
        /// "[DiskFreeGB] is [5], which is less than 20" — because it is shown to a person.
        /// </summary>
        private static bool Evaluate(string test, string value, out bool passed, out string note)
        {
            passed = false;
            note = string.Empty;

            string trimmed = (value ?? string.Empty).Trim();

            if (string.Equals(test, NONEMPTY_TEST, StringComparison.OrdinalIgnoreCase))
            {
                passed = !string.IsNullOrWhiteSpace(trimmed);
                note = passed ? "which is not empty" : "which is empty";

                return true;
            }

            if (string.Equals(test, EMPTY_TEST, StringComparison.OrdinalIgnoreCase))
            {
                passed = string.IsNullOrWhiteSpace(trimmed);
                note = passed ? "which is empty" : "which is not empty";

                return true;
            }

            if (StartsWith(test, EQUALS_PREFIX, out string equalsWanted))
            {
                string wanted = equalsWanted.Trim();

                passed = string.Equals(trimmed, wanted, StringComparison.OrdinalIgnoreCase);

                note = passed
                    ? $"which equals [{wanted}]"
                    : $"which does not equal [{wanted}] (compared ignoring case and surrounding space)";

                return true;
            }

            if (StartsWith(test, CONTAINS_PREFIX, out string containsWanted))
            {
                string wanted = containsWanted.Trim();

                passed = trimmed.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0;

                note = passed
                    ? $"which contains [{wanted}]"
                    : $"which does not contain [{wanted}]";

                return true;
            }

            if (StartsWith(test, MATCHES_PREFIX, out string pattern))
            {
                if (pattern.Length == 0)
                {
                    note = "no regular expression was given";

                    return false;
                }

                try
                {
                    passed = Regex.IsMatch(trimmed, pattern);

                    note = passed
                        ? $"which matches [{pattern}]"
                        : $"which does not match [{pattern}]";
                }
                catch (ArgumentException exc)
                {
                    note = $"[{pattern}] is not a regular expression I can compile ({exc.Message})";

                    return false;
                }

                return true;
            }

            string boundRaw = null;
            bool atLeast = false;

            if (StartsWith(test, ATLEAST_PREFIX, out string leastBound))
            {
                atLeast = true;
                boundRaw = leastBound;
            }
            else if (StartsWith(test, ATMOST_PREFIX, out string mostBound))
            {
                boundRaw = mostBound;
            }

            if (boundRaw != null)
            {
                if (!double.TryParse(boundRaw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double bound))
                {
                    note = $"[{boundRaw.Trim()}] is not a number to compare against";

                    return false;
                }

                // ⚠️ A value that is not a number is a FAILED CHECK, not an unusable test: the
                // routine asked a fair question and the answer is not one that satisfies it.
                if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double actual))
                {
                    note = "which is not a number, so it cannot be compared";

                    return true;
                }

                passed = atLeast ? actual >= bound : actual <= bound;

                note = atLeast
                    ? (passed ? $"which is at least {Format(bound)}" : $"which is less than {Format(bound)}")
                    : (passed ? $"which is at most {Format(bound)}" : $"which is more than {Format(bound)}");

                return true;
            }

            note = "I do not know that test";

            return false;
        }

        /// <summary>
        /// The test as one `form:argument` string, from the two fields the console draws — or out of a single
        /// field, because that is still how every routine written before the split says it.
        ///
        /// ⚠️ `GuardTest` used to carry both halves (`contains:CONFIRMED`) and that is exactly the thing a
        /// person could not be expected to remember: a form, a colon, and a value, typed into one box with no
        /// list of the forms anywhere in the editor. The value now travels in its own field, drawn with its
        /// own control. A test that still arrives joined is accepted — a routine that works must not stop
        /// working because the console got nicer.
        /// </summary>
        private static string Compose(Configuration config, out string error)
        {
            error = null;

            string test = (ReadValue(config, TEST_PARAM) ?? string.Empty).Trim();

            if (test.Length == 0)
            {
                error = $"{TEST_PARAM} is required and was empty. {DescribeForms()}";

                return string.Empty;
            }

            // The old single-field form, kept working on purpose.
            if (test.IndexOf(':') >= 0)
                return test;

            string argument = RoutineTape.Substitute((ReadValue(config, VALUE_PARAM) ?? string.Empty).Trim(), config, TASK_COMMAND_ID);

            if (argument.Length == 0)
            {
                if (NeedsArgument(test))
                {
                    // Naming the field that is empty beats "I do not know that test", which is what a form
                    // without its argument would otherwise look like.
                    error = $"{TEST_PARAM} [{test}] needs something to compare against. Put it in "
                            + $"{VALUE_PARAM}, or write the test joined (e.g. contains:CONFIRMED).";

                    return string.Empty;
                }

                return test;
            }

            if (IsFormless(test))
            {
                // ⚠️ A value where the form takes none is a mistake worth naming. Composing anyway would
                // produce "{test}:{argument}", which is an unknown test — and that blames the FORM, which is
                // fine, when the stray value is what needs removing.
                error = $"{TEST_PARAM} [{test}] takes no value, but {VALUE_PARAM} is [{argument}]. "
                        + $"Clear {VALUE_PARAM}, or pick a test that compares.";

                return string.Empty;
            }

            return test + ":" + argument;
        }

        /// <summary>The forms that ask something of the value itself rather than comparing it.</summary>
        private static bool IsFormless(string form) =>
            string.Equals(form, NONEMPTY_TEST, StringComparison.OrdinalIgnoreCase)
            || string.Equals(form, EMPTY_TEST, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The forms that are a comparison rather than a property of the value itself.
        ///
        /// ⚠️ Only the forms THIS handler implements, so an unrecognised test falls through to <c>Evaluate</c>,
        /// which says it does not know it and lists what it does. Answering an unknown form with "it needs
        /// something to compare against" sends the operator to the wrong field — the form is the problem, not
        /// the argument.
        /// </summary>
        private static bool NeedsArgument(string form) =>
            string.Equals(form, FormName(EQUALS_PREFIX), StringComparison.OrdinalIgnoreCase)
            || string.Equals(form, FormName(CONTAINS_PREFIX), StringComparison.OrdinalIgnoreCase)
            || string.Equals(form, FormName(MATCHES_PREFIX), StringComparison.OrdinalIgnoreCase)
            || string.Equals(form, FormName(ATLEAST_PREFIX), StringComparison.OrdinalIgnoreCase)
            || string.Equals(form, FormName(ATMOST_PREFIX), StringComparison.OrdinalIgnoreCase);

        /// <summary>The form a prefixed constant names — "contains:" is the form "contains".</summary>
        private static string FormName(string prefix) => prefix.TrimEnd(':');

        /// <summary>The operator's sentence, with what was found attached to it.</summary>
        private static string Sentence(Configuration config, string expected)
        {
            string message = (ReadValue(config, MESSAGE_PARAM) ?? string.Empty).Trim();

            return message.Length == 0 ? expected : $"{message} — {expected}";
        }

        private static string Format(double value) =>
            value == Math.Floor(value)
                ? ((long)value).ToString(CultureInfo.InvariantCulture)
                : value.ToString(CultureInfo.InvariantCulture);

        private static bool StartsWith(string test, string prefix, out string rest)
        {
            if (test.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                rest = test.Substring(prefix.Length);

                return true;
            }

            rest = string.Empty;

            return false;
        }

        /// <summary>
        /// The list of forms, so a typo is answered with the available options.
        ///
        /// Written as literals rather than from the matching constants: the constants are lower
        /// case because comparisons ignore case, and answering an operator with
        /// <c>atleast:</c> when every example says <c>atLeast:</c> is a message that has to be
        /// re-read twice.
        /// </summary>
        private static string DescribeForms() =>
            $"Forms: {NONEMPTY_TEST}, {EMPTY_TEST}, equals:<text>, contains:<text>, matches:<regex>, "
            + "atLeast:<number>, atMost:<number>. (forms are read ignoring case)";

        /// <summary>
        /// What the tape actually holds, for a key that is not on it. Named values only —
        /// printing their contents would put an agent's output (or a credential) in a log line.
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
        #endregion

        #region Notifying
        /// <summary>
        /// Tell someone the run stopped — through Notify's own targets, so who and how stay in
        /// one place. A failure here is logged and swallowed by design: not reaching a person
        /// must not change what the guard decided.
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
                    Logging.Warn($"{TASK_COMMAND_ID} {CHECK_CLI_ARG} could not notify [{target}] of: {message}");
            }
            catch (Exception exc)
            {
                Logging.Error($"{TASK_COMMAND_ID} {CHECK_CLI_ARG} failed to notify [{target}]", exc);
            }
        }
        #endregion

        #region Tape
        /// <summary>
        /// ⚠️ The tape carries every earlier step's PARAMETERS as well as their outputs — the runner
        /// appends each task's parameters as the run reaches it — so a key can appear more than once
        /// and <c>ReadValue</c> takes the LAST one. Taking the first is the bug this was caught by:
        /// a two-step self-test had step 2 read step 1's <c>GuardTest</c> and pass a check it should
        /// have failed. The newest value is the current step's own parameter, which is the one the
        /// step was written with.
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
        /// The most recent value for a key, and whether the key was on the tape at all — the
        /// difference between a failed check and a misconfigured routine.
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
        /// Write an output. The most recent pair for the key is updated in place rather than a second
        /// pair being added, so a run's outputs do not accumulate duplicates of themselves; a key that
        /// is not on the tape yet is appended at the end.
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
        #endregion
    }
}
