using ES.Routine.Interfaces;
using ES.Routine.TaskHandlers.NotifyTask;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.IO;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ES.Routine.TaskHandlers.CollectTask
{
    /// <summary>
    /// Gathers values into one document, so a person reads one thing instead of N runs.
    ///
    /// This is a routine's ability to CONCLUDE. The per-host KB split traded one unreadable run for five runs
    /// nobody aggregates, and every summary in this estate — the KB digest, the weekly review, the estate sweep,
    /// the mail triage — is "N answers, one document" that today gets assembled by a person or by an agent paid
    /// to concatenate text.
    ///
    /// <code>
    /// Collect Into   CollectFrom=KbVerifyFrontDoor,KbVerifyKbHost,KbVerifyEngineHost
    ///                CollectFormat=sections
    ///                CollectOutputKey=KbVerifyDigest
    ///                CollectNotify=Owner
    /// </code>
    ///
    /// ⚠️ <b>It never omits a named value silently.</b> A value that is empty and left out is NAMED in the
    /// document ("not shown (empty): …") and counted in <c>CollectOmitted</c>, because the most dangerous
    /// artifact this estate could produce is a digest that quietly drops the thing that failed. A name that is
    /// not on the tape at all is a DEFECT and fails the run, naming what the run does hold.
    ///
    /// ⚠️ <b>What this CANNOT see, and why that is honest:</b> a digest assembled after a step failed is
    /// unreachable — a failing step ends the run, so <c>Collect</c> never runs. That means the "include a child's
    /// failure" question is not a decision this handler can make, and it is not pretended here: it belongs to
    /// the JOIN that <c>ForEach Over</c> will need (see the open questions). What Collect can do today, and does,
    /// is surface the other shape of the same danger — a value that came back EMPTY — by name.
    ///
    /// ⚠️ <b>Five steps writing one key is not five values.</b> The tape keeps one pair per key, so five host
    /// steps that all write <c>KbVerifyResult</c> leave only the last one. Name the values distinctly per step
    /// (<c>KbVerifyKbHost</c>, <c>KbVerifyEngineHost</c>, …) and collect the names.
    /// </summary>
    public class CollectTaskHandler : IRoutineTaskHandler
    {
        #region Constants
        const string TASK_COMMAND_ID = "Collect";
        const string INTO_CLI_ARG = "Into";

        const string FROM_PARAM = "CollectFrom";
        const string FORMAT_PARAM = "CollectFormat";
        const string HEADER_PARAM = "CollectHeader";
        const string OUTPUT_KEY_PARAM = "CollectOutputKey";
        const string PATH_PARAM = "CollectPath";
        const string INCLUDE_EMPTY_PARAM = "CollectIncludeEmpty";
        const string NOTIFY_PARAM = "CollectNotify";

        const string COUNT_PARAM = "CollectCount";
        const string OMITTED_PARAM = "CollectOmitted";
        const string ARTIFACT_PARAM = "CollectArtifact";
        const string VERDICT_PARAM = "CollectVerdict";

        /// <summary>
        /// Where the console gets the list of formats. A Choice names a set in the handler-values config file
        /// rather than a list in this class, so the owner can change what is offered without a redeploy — and so
        /// the console and this handler cannot disagree about what is allowed.
        /// </summary>
        public const string FORMATS_SOURCE = "collectformats";

        /// <summary>Where a handler leaves the reason for its own failure. The runner reads this when a step
        /// returns false, and only from the step that failed.</summary>
        public const string RUN_MESSAGE_PARAM = "RunMessage";

        const string FORMAT_SECTIONS = "sections";
        const string FORMAT_TABLE = "table";
        const string FORMAT_JSON = "json";

        /// <summary>The name for "what the enclosing ForEach produced". Not implemented — see ExecuteTask.</summary>
        const string CHILDREN = "children";

        const string DEFAULT_OUTPUT_KEY = "Collected";
        const string DEFAULT_HEADER = "Collected results";
        const string EMPTY_NOTE = "(empty)";
        #endregion

        #region Members
        Dictionary<string, IList<TaskParameter>> _parametersForCliArgs = new Dictionary<string, IList<TaskParameter>>()
        {
            { INTO_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(FROM_PARAM, "The values to gather, comma-separated — or children for everything a "
                                     + "ForEach Over step produced earlier in this run. Pick one the run already "
                                     + "holds and add the rest by hand — ⚠️ steps writing the SAME name leave only "
                                     + "the last one, so name each result distinctly.",
                                     "children", TaskParameterKind.Keys),
                    TaskParameter.Optional(FORMAT_PARAM, "How to write the document.", FORMAT_SECTIONS,
                                           TaskParameterKind.Choice, FORMATS_SOURCE),
                    TaskParameter.Optional(HEADER_PARAM, "The document's first line.", DEFAULT_HEADER,
                                           TaskParameterKind.Text),
                    TaskParameter.Optional(OUTPUT_KEY_PARAM, "The name the document lands on, for a later step to "
                                           + "use.", DEFAULT_OUTPUT_KEY, TaskParameterKind.Text),
                    TaskParameter.Optional(PATH_PARAM, "Also write the document to this file. Its directory has to "
                                           + "exist.", "/rt/pubDocs/kb-digest.md", TaskParameterKind.Text),
                    TaskParameter.Optional(INCLUDE_EMPTY_PARAM, "Include values that came back empty. Off by "
                                           + "default, and anything left out is still named in the document.",
                                           "false", TaskParameterKind.Toggle),
                    TaskParameter.Optional(NOTIFY_PARAM, "Send the document to this person when it is built.",
                                           "Owner", TaskParameterKind.Reference, "notifyTargets"),

                    TaskParameter.Out(ARTIFACT_PARAM, "The name the document was written to."),
                    TaskParameter.Out(COUNT_PARAM, "How many values went in."),
                    TaskParameter.Out(OMITTED_PARAM, "How many were left out for being empty."),
                    TaskParameter.Out(VERDICT_PARAM, "The sentence describing what was gathered.")
                }
            }
        };
        #endregion

        #region Properties
        public string TaskCommandId => TASK_COMMAND_ID;

        public IList<string> AvailableCliArgs => new List<string>() { INTO_CLI_ARG };

        public IDictionary<string, IList<TaskParameter>> ParametersForCliArg => _parametersForCliArgs;
        #endregion

        #region Task
        /// <summary>
        /// Gather the named values into one document and put it on the tape.
        ///
        /// Pure with respect to the run: everything comes from the command and the tape, and nothing is held in
        /// a field — handler instances come from a class registry and may be shared between runs.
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

                if (!TryReadNames(config, out IList<string> names, out string fromError))
                    return Fail(config, fromError);

                List<KeyValuePair<string, string>> included = new List<KeyValuePair<string, string>>();
                List<string> omitted = new List<string>();

                bool includeEmpty = IsTrue(ReadValue(config, INCLUDE_EMPTY_PARAM));

                foreach (string name in names)
                {
                    // The results of a ForEach Over step earlier in this run, one line per item.
                    if (string.Equals(name, CHILDREN, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!TryReadChildren(config, included, out string childrenError))
                            return Fail(config, childrenError);

                        continue;
                    }

                    if (!TryReadTapeValue(config, name, out string value))
                    {
                        // A named value that is not there is a DEFECT, not an empty section: the routine asked
                        // for something that does not exist, and saying which names DO exist is the difference
                        // between a message an operator acts on and one they investigate.
                        return Fail(config, $"[{name}] is named in {FROM_PARAM} but is not on this run's values. "
                                            + DescribeTape(config));
                    }

                    if (string.IsNullOrWhiteSpace(value) && !includeEmpty)
                        omitted.Add(name);
                    else
                        included.Add(new KeyValuePair<string, string>(name, value));
                }

                string format = (ReadValue(config, FORMAT_PARAM) ?? string.Empty).Trim();

                if (format.Length == 0)
                    format = FORMAT_SECTIONS;

                if (!IsKnownFormat(format))
                {
                    return Fail(config, $"{FORMAT_PARAM} [{format}] is none of {FORMAT_SECTIONS}, {FORMAT_TABLE} "
                                        + $"or {FORMAT_JSON}.");
                }

                string header = (ReadValue(config, HEADER_PARAM) ?? string.Empty).Trim();

                if (header.Length == 0)
                    header = DEFAULT_HEADER;

                string document = Compose(format, header, included, omitted);

                string outputKey = (ReadValue(config, OUTPUT_KEY_PARAM) ?? string.Empty).Trim();

                if (outputKey.Length == 0)
                    outputKey = DEFAULT_OUTPUT_KEY;

                string verdict = omitted.Count == 0
                    ? $"Gathered {included.Count} value(s) into [{outputKey}]"
                    : $"Gathered {included.Count} value(s) into [{outputKey}], leaving out {omitted.Count} that "
                      + $"came back empty: {string.Join(", ", omitted)}";

                SetTapeValue(config, outputKey, document);
                SetTapeValue(config, ARTIFACT_PARAM, outputKey);
                SetTapeValue(config, COUNT_PARAM, included.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                SetTapeValue(config, OMITTED_PARAM, omitted.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                SetTapeValue(config, VERDICT_PARAM, verdict);

                // The file is the author's request, so failing to write it is a defect and fails the run — the
                // document is still on the tape, and the reason says which part did not happen.
                string path = (ReadValue(config, PATH_PARAM) ?? string.Empty).Trim();

                if (path.Length > 0 && !Files.TrySaveToFile(path, document))
                    return Fail(config, $"I could not write the document to [{path}]. Its directory has to exist.");

                if (omitted.Count > 0)
                    Logging.Warn($"{TASK_COMMAND_ID} {INTO_CLI_ARG}: {verdict}");
                else
                    Logging.Info($"{TASK_COMMAND_ID} {INTO_CLI_ARG}: {verdict}");

                Notify(config, document);

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to execute {TASK_COMMAND_ID} task command {taskCommandString}", exc);

                return false;
            }
        }
        #endregion

        #region Gathering
        /// <summary>
        /// The names to gather, from one comma-separated field.
        ///
        /// ⚠️ <c>children</c> is accepted here and resolved in <see cref="TryReadChildren"/>: it means the results
        /// of a <c>ForEach Over</c> step earlier in this run, which the join wrote onto this run's own tape.
        /// </summary>
        private static bool TryReadNames(Configuration config, out IList<string> names, out string error)
        {
            names = new List<string>();
            error = null;

            string raw = (ReadValue(config, FROM_PARAM) ?? string.Empty).Trim();

            if (raw.Length == 0)
            {
                error = $"{FROM_PARAM} is required and was empty. Name the values to gather "
                        + "(e.g. CollectFrom=KbVerifyKbHost,KbVerifyEngineHost, or CollectFrom=children after a "
                        + "ForEach Over step).";

                return false;
            }

            foreach (string part in raw.Split(new char[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string name = part.Trim();

                if (name.Length > 0)
                    names.Add(name);
            }

            if (names.Count == 0)
            {
                error = $"{FROM_PARAM} [{raw}] named no values to gather.";

                return false;
            }

            return true;
        }

        /// <summary>
        /// The results of a <c>ForEach Over</c> step earlier in this run, which the runner's JOIN wrote onto THIS
        /// run's tape as one line per item — <c>item | state | value</c>.
        ///
        /// ⚠️ It has to come from this run's tape: a parent cannot read its children's values, they have their own
        /// runs. Naming nothing is a DEFECT with the reason, because a digest that silently came out empty is the
        /// thing this handler exists to prevent — and "no ForEach Over step ran" is a different fact from "the
        /// children produced nothing", so the message says which.
        /// </summary>
        private static bool TryReadChildren(Configuration config, List<KeyValuePair<string, string>> included, out string error)
        {
            error = null;

            if (!TryReadTapeValue(config, FanOutTape.RESULTS_KEY, out string block) || string.IsNullOrWhiteSpace(block))
            {
                error = $"{FROM_PARAM}={CHILDREN} needs a ForEach Over step earlier in this run: nothing named "
                        + $"[{FanOutTape.RESULTS_KEY}] is on this run's values. " + DescribeTape(config);

                return false;
            }

            foreach (string line in block.Split('\n'))
            {
                string trimmed = line.Trim();

                if (trimmed.Length == 0)
                    continue;

                string[] parts = trimmed.Split(new string[] { FanOutTape.LINE_SEPARATOR }, 3, StringSplitOptions.None);

                string item = parts.Length > 0 ? parts[0].Trim() : string.Empty;
                string state = parts.Length > 1 ? parts[1].Trim() : string.Empty;
                string value = parts.Length > 2 ? parts[2].Trim() : string.Empty;

                if (item.Length == 0)
                    item = "item";

                // ⚠️ The state is part of the NAME only when it is not the ordinary one: a digest of five good
                // hosts should read as five hosts, and the one that did not finish cleanly still says so in its own
                // heading. "done" is the ordinary one.
                included.Add(new KeyValuePair<string, string>(
                    string.Equals(state, "done", StringComparison.OrdinalIgnoreCase) || state.Length == 0
                        ? item
                        : $"{item} ({state})",
                    value));
            }

            return true;
        }

        private static bool IsKnownFormat(string format) =>
            string.Equals(format, FORMAT_SECTIONS, StringComparison.OrdinalIgnoreCase)
            || string.Equals(format, FORMAT_TABLE, StringComparison.OrdinalIgnoreCase)
            || string.Equals(format, FORMAT_JSON, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The document.
        ///
        /// ⚠️ Whatever the format, what was LEFT OUT is written into it. A digest that omits a value because it
        /// was empty, and does not say so, is the failure this handler exists to avoid.
        /// </summary>
        private static string Compose(string format, string header,
                                      IList<KeyValuePair<string, string>> included, IList<string> omitted)
        {
            if (string.Equals(format, FORMAT_JSON, StringComparison.OrdinalIgnoreCase))
                return ComposeJson(included, omitted);

            if (string.Equals(format, FORMAT_TABLE, StringComparison.OrdinalIgnoreCase))
                return ComposeTable(header, included, omitted);

            return ComposeSections(header, included, omitted);
        }

        private static string ComposeSections(string header, IList<KeyValuePair<string, string>> included,
                                              IList<string> omitted)
        {
            StringBuilder text = new StringBuilder(header);

            foreach (KeyValuePair<string, string> item in included)
            {
                text.Append("\n\n## ").Append(item.Key).Append('\n');

                text.Append(string.IsNullOrWhiteSpace(item.Value) ? EMPTY_NOTE : item.Value.TrimEnd());
            }

            if (omitted.Count > 0)
                text.Append("\n\n⚠️ not shown (empty): ").Append(string.Join(", ", omitted));

            return text.ToString();
        }

        private static string ComposeTable(string header, IList<KeyValuePair<string, string>> included,
                                           IList<string> omitted)
        {
            StringBuilder text = new StringBuilder(header);

            text.Append("\n\n| Value | Content |\n|---|---|");

            foreach (KeyValuePair<string, string> item in included)
            {
                string value = string.IsNullOrWhiteSpace(item.Value) ? EMPTY_NOTE : item.Value;

                // A newline would break the table into something that is no longer a table, so the line break is
                // shown rather than obeyed — the content is not changed, it is displayed in one cell.
                text.Append("\n| ").Append(item.Key).Append(" | ")
                    .Append(value.Replace("\r\n", " ⏎ ").Replace("\n", " ⏎ ").Replace("|", "\\|").Trim())
                    .Append(" |");
            }

            if (omitted.Count > 0)
                text.Append("\n\n⚠️ not shown (empty): ").Append(string.Join(", ", omitted));

            return text.ToString();
        }

        private static string ComposeJson(IList<KeyValuePair<string, string>> included, IList<string> omitted)
        {
            StringBuilder text = new StringBuilder("{\n");

            for (int i = 0; i < included.Count; i++)
            {
                text.Append("  \"").Append(JsonEscape(included[i].Key)).Append("\": \"")
                    .Append(JsonEscape(included[i].Value ?? string.Empty)).Append('"');

                if (i + 1 < included.Count || omitted.Count > 0)
                    text.Append(',');

                text.Append('\n');
            }

            if (omitted.Count > 0)
            {
                text.Append("  \"_not_shown_empty\": [");

                for (int i = 0; i < omitted.Count; i++)
                {
                    if (i > 0)
                        text.Append(", ");

                    text.Append('"').Append(JsonEscape(omitted[i])).Append('"');
                }

                text.Append("]\n");
            }

            return text.Append('}').ToString();
        }

        private static string JsonEscape(string value)
        {
            StringBuilder text = new StringBuilder();

            foreach (char c in value ?? string.Empty)
            {
                switch (c)
                {
                    case '"': text.Append("\\\""); break;
                    case '\\': text.Append("\\\\"); break;
                    case '\n': text.Append("\\n"); break;
                    case '\r': text.Append("\\r"); break;
                    case '\t': text.Append("\\t"); break;
                    default:
                        if (c < ' ')
                            text.Append("\\u").Append(((int)c).ToString("x4"));
                        else
                            text.Append(c);
                        break;
                }
            }

            return text.ToString();
        }
        #endregion

        #region Notifying
        /// <summary>
        /// Send the document to a person, through Notify's own targets, so who and how stay in one place. A
        /// failure here is logged and swallowed by design: the document is on the tape either way, and not
        /// reaching a person must not change what the step produced.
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
                    Logging.Warn($"{TASK_COMMAND_ID} {INTO_CLI_ARG} could not notify [{target}]");
            }
            catch (Exception exc)
            {
                Logging.Error($"{TASK_COMMAND_ID} {INTO_CLI_ARG} failed to notify [{target}]", exc);
            }
        }
        #endregion

        #region Tape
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
        /// a value to gather and a misconfigured routine.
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
        /// What the tape actually holds, for a key that is not on it. Named values only — printing their contents
        /// would put an agent's output (or a credential) in a log line.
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

        /// <summary>Is a Toggle parameter on? Absent means the handler's own default, which is off.</summary>
        private static bool IsTrue(string value) =>
            !string.IsNullOrWhiteSpace(value)
            && (string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value.Trim(), "yes", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value.Trim(), "on", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value.Trim(), "1", StringComparison.OrdinalIgnoreCase));

        /// <summary>A defect in the routine: the reason goes where the runner looks, and the run fails.</summary>
        private static bool Fail(Configuration config, string reason)
        {
            SetTapeValue(config, RUN_MESSAGE_PARAM, reason);

            Logging.Warn($"{TASK_COMMAND_ID} {INTO_CLI_ARG}: {reason}");

            return false;
        }
        #endregion
    }
}