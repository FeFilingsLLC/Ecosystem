using ES.Routine.Interfaces;
using Fe.Core;
using Fe.Core.Interfaces;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace ES.Routine.TaskHandlers.Text
{
    /// <summary>
    /// Read a value out of text that is not JSON: a PR number from a comment, a verdict from a report.
    /// The handler only extracts; a later Guard decides whether the value is acceptable.
    /// </summary>
    public class TextTaskHandler : IRoutineTaskHandler
    {
        #region Constants
        const string TASK_COMMAND_ID = "Text";
        const string EXTRACT_CLI_ARG = "Extract";
        const string COUNT_CLI_ARG = "Count";

        const string INPUT_PARAM = "TextInput";
        const string PATTERN_PARAM = "TextPattern";
        const string OUTPUT_PARAM = "TextOutput";
        const string GROUP_PARAM = "TextGroup";
        const string OPTIONS_PARAM = "TextOptions";

        const string DEFAULT_OUTPUT = "TextResult";
        const string DEFAULT_GROUP = "1";
        const string RUN_MESSAGE_PARAM = "RunMessage";
        #endregion

        #region Members
        readonly Dictionary<string, IList<TaskParameter>> _parametersForCliArgs = new Dictionary<string, IList<TaskParameter>>()
        {
            {
                EXTRACT_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(INPUT_PARAM, "The run value holding the text to read.", "IssueComments", TaskParameterKind.Keys),
                    TaskParameter.In(PATTERN_PARAM, "The regular expression. The selected group is the result.", @"PR #(\d+)"),
                    TaskParameter.Optional(OUTPUT_PARAM, "The run value the match lands on.", DEFAULT_OUTPUT),
                    TaskParameter.Optional(GROUP_PARAM, "Which capture group to return; 0 is the whole match.", DEFAULT_GROUP),
                    TaskParameter.Optional(OPTIONS_PARAM, "Regex options: none, ignorecase, multiline, singleline, or comma-separated.", "none", TaskParameterKind.Text),

                    TaskParameter.Out(OUTPUT_PARAM, "The extracted text, empty when nothing matched."),
                    TaskParameter.Out("TextMatched", "true when the pattern matched.")
                }
            },
            {
                COUNT_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(INPUT_PARAM, "The run value holding the text to count in.", "AssetNames", TaskParameterKind.Keys),
                    TaskParameter.In(PATTERN_PARAM, "The regular expression whose matches are counted.", @"(?m)\.deb$"),
                    TaskParameter.Optional(OUTPUT_PARAM, "The run value the count lands on.", "TextCount"),
                    TaskParameter.Optional(OPTIONS_PARAM, "Regex options: none, ignorecase, multiline, singleline, or comma-separated.", "none", TaskParameterKind.Text),

                    TaskParameter.Out(OUTPUT_PARAM, "The number of matches."),
                    TaskParameter.Out("TextMatched", "true when at least one match was found.")
                }
            }
        };
        #endregion

        #region Properties
        public string TaskCommandId => TASK_COMMAND_ID;

        public IList<string> AvailableCliArgs => new List<string>() { EXTRACT_CLI_ARG, COUNT_CLI_ARG };

        public IDictionary<string, IList<TaskParameter>> ParametersForCliArg => _parametersForCliArgs;
        #endregion

        #region Task
        public bool ExecuteTask(string taskCommandString, Configuration config)
        {
            try
            {
                if (config == null)
                {
                    Logging.Error($"{TASK_COMMAND_ID} task has no configuration to read from.");
                    return false;
                }

                string method = Method(taskCommandString);
                if (string.Equals(method, COUNT_CLI_ARG, StringComparison.OrdinalIgnoreCase))
                    return DoCount(config);
                if (!string.Equals(method, EXTRACT_CLI_ARG, StringComparison.OrdinalIgnoreCase))
                    return Fail(config, $"[{method}] is not a Text verb. Use {EXTRACT_CLI_ARG} or {COUNT_CLI_ARG}.");

                string inputKey = ReadValue(config, INPUT_PARAM);
                if (string.IsNullOrWhiteSpace(inputKey))
                    return Fail(config, $"{INPUT_PARAM} is required and was empty.");

                string input = ReadValue(config, inputKey.Trim()) ?? string.Empty;
                string pattern = ReadValue(config, PATTERN_PARAM);
                if (string.IsNullOrEmpty(pattern))
                    return Fail(config, $"{PATTERN_PARAM} is required and was empty.");

                string output = ReadValue(config, OUTPUT_PARAM);
                if (string.IsNullOrWhiteSpace(output))
                    output = DEFAULT_OUTPUT;
                output = output.Trim();

                string groupText = ReadValue(config, GROUP_PARAM);
                if (string.IsNullOrWhiteSpace(groupText))
                    groupText = DEFAULT_GROUP;
                if (!int.TryParse(groupText.Trim(), out int group) || group < 0)
                    return Fail(config, $"{GROUP_PARAM} [{groupText}] is not a non-negative integer.");

                RegexOptions options = ParseOptions(ReadValue(config, OPTIONS_PARAM));
                Match match;
                try
                {
                    match = Regex.Match(input, pattern, options);
                }
                catch (ArgumentException exc)
                {
                    return Fail(config, $"{PATTERN_PARAM} is not a valid regular expression: {exc.Message}");
                }

                string value = string.Empty;
                bool matched = match.Success && group <= match.Groups.Count - 1;
                if (matched)
                    value = match.Groups[group].Value;

                SetTapeValue(config, output, value);
                SetTapeValue(config, "TextMatched", matched ? "true" : "false");
                Logging.Info($"{TASK_COMMAND_ID} {EXTRACT_CLI_ARG}: [{inputKey}] -> [{output}] matched={matched} ({value.Length} characters)");
                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to execute {TASK_COMMAND_ID} task command {taskCommandString}", exc);
                return Fail(config, exc.Message);
            }
        }

        bool DoCount(Configuration config)
        {
            string inputKey = ReadValue(config, INPUT_PARAM);
            if (string.IsNullOrWhiteSpace(inputKey))
                return Fail(config, $"{INPUT_PARAM} is required and was empty.");

            string input = ReadValue(config, inputKey.Trim()) ?? string.Empty;
            string pattern = ReadValue(config, PATTERN_PARAM);
            if (string.IsNullOrEmpty(pattern))
                return Fail(config, $"{PATTERN_PARAM} is required and was empty.");

            string output = ReadValue(config, OUTPUT_PARAM);
            if (string.IsNullOrWhiteSpace(output))
                output = "TextCount";
            output = output.Trim();

            RegexOptions options = ParseOptions(ReadValue(config, OPTIONS_PARAM));
            int count;
            try
            {
                count = Regex.Matches(input, pattern, options).Count;
            }
            catch (ArgumentException exc)
            {
                return Fail(config, $"{PATTERN_PARAM} is not a valid regular expression: {exc.Message}");
            }

            SetTapeValue(config, output, count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            SetTapeValue(config, "TextMatched", count > 0 ? "true" : "false");
            Logging.Info($"{TASK_COMMAND_ID} {COUNT_CLI_ARG}: [{inputKey}] -> [{output}] count={count}");
            return true;
        }

        static RegexOptions ParseOptions(string text)
        {
            RegexOptions options = RegexOptions.None;
            if (string.IsNullOrWhiteSpace(text)) return options;
            foreach (string raw in text.Split(','))
            {
                switch (raw.Trim().ToLowerInvariant())
                {
                    case "ignorecase": options |= RegexOptions.IgnoreCase; break;
                    case "multiline": options |= RegexOptions.Multiline; break;
                    case "singleline": options |= RegexOptions.Singleline; break;
                    case "none":
                    case "": break;
                    default: break;
                }
            }
            return options;
        }

        static string Method(string taskCommandString)
        {
            string[] parts = (taskCommandString ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 ? parts[1] : string.Empty;
        }

        static string ReadValue(Configuration config, string key)
        {
            if (config == null || config.Pairs == null) return string.Empty;
            foreach (ConfigPair pair in config.Pairs)
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value ?? string.Empty;
            return string.Empty;
        }

        static void SetTapeValue(Configuration config, string key, string value)
        {
            if (config == null) return;
            foreach (ConfigPair pair in config.Pairs)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    pair.Value = value ?? string.Empty;
                    return;
                }
            }
            ConfigPair added = new ConfigPair();
            added.Key = key;
            added.Value = value ?? string.Empty;
            config.Pairs.Add(added);
        }

        static bool Fail(Configuration config, string message)
        {
            SetTapeValue(config, RUN_MESSAGE_PARAM, message);
            Logging.Error($"{TASK_COMMAND_ID}: {message}");
            return false;
        }
        #endregion
    }
}
