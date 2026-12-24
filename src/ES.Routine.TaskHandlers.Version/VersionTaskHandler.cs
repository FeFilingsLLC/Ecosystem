using ES.Routine.Interfaces;
using Fe.Core;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace ES.Routine.TaskHandlers.VersionTask
{
    /// <summary>
    /// Reads a release version and returns the next patch tag/number. Kept in code so a routine
    /// does not have to do arithmetic in prose.
    /// </summary>
    public class VersionTaskHandler : IRoutineTaskHandler
    {
        #region Constants
        const string TASK_COMMAND_ID = "Version";
        const string NEXT_PATCH_CLI_ARG = "NextPatch";

        const string INPUT_PARAM = "VersionInput";
        const string TAG_OUTPUT_PARAM = "VersionTagOutput";
        const string NUMBER_OUTPUT_PARAM = "VersionNumberOutput";
        const string RUN_MESSAGE_PARAM = "RunMessage";

        const string DEFAULT_TAG_OUTPUT = "NextTag";
        const string DEFAULT_NUMBER_OUTPUT = "NextVersion";
        #endregion

        #region Members
        readonly Dictionary<string, IList<TaskParameter>> _parametersForCliArgs = new Dictionary<string, IList<TaskParameter>>()
        {
            {
                NEXT_PATCH_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(INPUT_PARAM, "The current release tag, e.g. v0.1.6", "LatestTag", TaskParameterKind.Keys),
                    TaskParameter.Optional(TAG_OUTPUT_PARAM, "Where the next vX.Y.Z tag lands.", DEFAULT_TAG_OUTPUT),
                    TaskParameter.Optional(NUMBER_OUTPUT_PARAM, "Where the next X.Y.Z number lands.", DEFAULT_NUMBER_OUTPUT),

                    TaskParameter.Out(TAG_OUTPUT_PARAM, "The next patch tag."),
                    TaskParameter.Out(NUMBER_OUTPUT_PARAM, "The next patch version without v.")
                }
            }
        };
        #endregion

        #region Properties
        public string TaskCommandId => TASK_COMMAND_ID;

        public IList<string> AvailableCliArgs => new List<string>() { NEXT_PATCH_CLI_ARG };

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
                if (!string.Equals(method, NEXT_PATCH_CLI_ARG, StringComparison.OrdinalIgnoreCase))
                    return Fail(config, $"[{method}] is not a Version verb. Use {NEXT_PATCH_CLI_ARG}.");

                string inputKey = ReadValue(config, INPUT_PARAM);
                if (string.IsNullOrWhiteSpace(inputKey))
                    return Fail(config, $"{INPUT_PARAM} is required and was empty.");

                string input = (ReadValue(config, inputKey.Trim()) ?? string.Empty).Trim();
                Match match = Regex.Match(input, @"^v?(\d+)\.(\d+)\.(\d+)$");
                if (!match.Success)
                    return Fail(config, $"Version input [{input}] is not a vX.Y.Z tag.");

                int major = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                int minor = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                int patch = int.Parse(match.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture) + 1;
                string tag = $"v{major}.{minor}.{patch}";
                string number = $"{major}.{minor}.{patch}";

                string tagOutput = OutputName(ReadValue(config, TAG_OUTPUT_PARAM), DEFAULT_TAG_OUTPUT);
                string numberOutput = OutputName(ReadValue(config, NUMBER_OUTPUT_PARAM), DEFAULT_NUMBER_OUTPUT);
                SetTapeValue(config, tagOutput, tag);
                SetTapeValue(config, numberOutput, number);
                Logging.Info($"{TASK_COMMAND_ID} {NEXT_PATCH_CLI_ARG}: [{input}] -> [{tagOutput}]={tag}, [{numberOutput}]={number}");
                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to execute {TASK_COMMAND_ID} task command {taskCommandString}", exc);
                return Fail(config, exc.Message);
            }
        }

        static string OutputName(string value, string fallback)
            => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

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
