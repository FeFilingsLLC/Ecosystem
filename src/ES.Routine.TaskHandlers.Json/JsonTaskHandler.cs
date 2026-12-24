using ES.Routine.Interfaces;
using Fe.Core;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Text.Json;

namespace ES.Routine.TaskHandlers.JsonTask
{
    /// <summary>
    /// Reads fields and lists out of a JSON value already on the run's tape.
    ///
    /// <code>
    /// Json Field   JsonInput=IssueJson JsonPath=user.login JsonOutput=IssueAuthor
    /// Json Fields  JsonInput=IssueJson JsonMap=IssueTitle=title;IssueBody=body
    /// Json List    JsonInput=SearchJson JsonPath=items JsonField=number JsonOutput=PendingIssues
    /// </code>
    ///
    /// The handler is deliberately small and deterministic: API responses and agent JSON are parsed
    /// the same way, so no step needs a model call just to read a field.
    /// </summary>
    public class JsonTaskHandler : IRoutineTaskHandler
    {
        #region Constants

        const string TASK_COMMAND_ID = "Json";

        const string FIELD_CLI_ARG = "Field";
        const string FIELDS_CLI_ARG = "Fields";
        const string LIST_CLI_ARG = "List";

        const string INPUT_PARAM = "JsonInput";
        const string PATH_PARAM = "JsonPath";
        const string OUTPUT_PARAM = "JsonOutput";
        const string MAP_PARAM = "JsonMap";
        const string FIELD_PARAM = "JsonField";
        const string SEPARATOR_PARAM = "JsonSeparator";

        const string DEFAULT_OUTPUT = "JsonValue";
        const string DEFAULT_LIST_OUTPUT = "JsonList";
        const string DEFAULT_SEPARATOR = ",";

        public const string RUN_MESSAGE_PARAM = "RunMessage";

        #endregion

        #region Members

        readonly Dictionary<string, IList<TaskParameter>> _parametersForCliArg =
            new Dictionary<string, IList<TaskParameter>>(StringComparer.OrdinalIgnoreCase)
        {
            { FIELD_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(INPUT_PARAM, "The run value holding the JSON document.", "IssueJson", TaskParameterKind.Keys),
                    TaskParameter.In(PATH_PARAM, "Dot-separated path to the field, e.g. user.login.", "user.login"),
                    TaskParameter.Optional(OUTPUT_PARAM, "The run value to write the field into.", DEFAULT_OUTPUT, TaskParameterKind.Text),
                    TaskParameter.Out(OUTPUT_PARAM, "The field, as text (empty when absent or null).")
                }
            },
            { FIELDS_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(INPUT_PARAM, "The run value holding the JSON document.", "IssueJson", TaskParameterKind.Keys),
                    TaskParameter.In(MAP_PARAM, "Semicolon-separated OutputKey=path entries.", "IssueTitle=title;IssueBody=body")
                }
            },
            { LIST_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(INPUT_PARAM, "The run value holding the JSON document.", "SearchJson", TaskParameterKind.Keys),
                    TaskParameter.In(PATH_PARAM, "Dot-separated path to the array.", "items"),
                    TaskParameter.Optional(FIELD_PARAM, "Field in each object to collect; empty for primitive items.", "number", TaskParameterKind.Text),
                    TaskParameter.Optional(OUTPUT_PARAM, "The run value to write the joined values into.", DEFAULT_LIST_OUTPUT, TaskParameterKind.Text),
                    TaskParameter.Optional(SEPARATOR_PARAM, "Separator between values.", DEFAULT_SEPARATOR, TaskParameterKind.Text),
                    TaskParameter.Out(OUTPUT_PARAM, "The joined values (empty when the array is empty).")
                }
            }
        };

        #endregion

        #region Properties

        public string TaskCommandId => TASK_COMMAND_ID;

        public IList<string> AvailableCliArgs => new List<string>() { FIELD_CLI_ARG, FIELDS_CLI_ARG, LIST_CLI_ARG };

        public IDictionary<string, IList<TaskParameter>> ParametersForCliArg => _parametersForCliArg;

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

                if (string.Equals(method, FIELD_CLI_ARG, StringComparison.OrdinalIgnoreCase))
                    return DoField(config);

                if (string.Equals(method, FIELDS_CLI_ARG, StringComparison.OrdinalIgnoreCase))
                    return DoFields(config);

                if (string.Equals(method, LIST_CLI_ARG, StringComparison.OrdinalIgnoreCase))
                    return DoList(config);

                return Fail(config, $"[{method}] is not a Json verb. Use {FIELD_CLI_ARG}, {FIELDS_CLI_ARG} or {LIST_CLI_ARG}.");
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to execute {TASK_COMMAND_ID} task command {taskCommandString}", exc);
                return Fail(config, exc.Message);
            }
        }

        bool DoField(Configuration config)
        {
            if (!TryParseInput(config, out JsonElement root, out string error))
                return Fail(config, error);

            string path = (ReadValue(config, PATH_PARAM) ?? string.Empty).Trim();
            if (path.Length == 0)
                return Fail(config, $"{PATH_PARAM} is required and was empty.");

            string output = (ReadValue(config, OUTPUT_PARAM) ?? string.Empty).Trim();
            if (output.Length == 0)
                output = DEFAULT_OUTPUT;

            string value = TryNavigate(root, path, out JsonElement found) ? AsText(found) : string.Empty;
            SetTapeValue(config, output, value);
            Logging.Info($"{TASK_COMMAND_ID} {FIELD_CLI_ARG}: [{path}] -> [{output}] ({value.Length} characters)");
            return true;
        }

        bool DoFields(Configuration config)
        {
            if (!TryParseInput(config, out JsonElement root, out string error))
                return Fail(config, error);

            string map = (ReadValue(config, MAP_PARAM) ?? string.Empty).Trim();
            if (map.Length == 0)
                return Fail(config, $"{MAP_PARAM} is required and was empty.");

            int count = 0;

            foreach (string entry in map.Split(';'))
            {
                int equals = entry.IndexOf('=');
                if (equals <= 0)
                    continue;

                string output = entry.Substring(0, equals).Trim();
                string path = entry.Substring(equals + 1).Trim();
                if (output.Length == 0 || path.Length == 0)
                    continue;

                string value = TryNavigate(root, path, out JsonElement found) ? AsText(found) : string.Empty;
                SetTapeValue(config, output, value);
                count++;
            }

            if (count == 0)
                return Fail(config, $"{MAP_PARAM} named no OutputKey=path entries.");

            Logging.Info($"{TASK_COMMAND_ID} {FIELDS_CLI_ARG}: wrote {count} field(s)");
            return true;
        }

        bool DoList(Configuration config)
        {
            if (!TryParseInput(config, out JsonElement root, out string error))
                return Fail(config, error);

            string path = (ReadValue(config, PATH_PARAM) ?? string.Empty).Trim();
            if (path.Length == 0)
                return Fail(config, $"{PATH_PARAM} is required and was empty.");

            if (!TryNavigate(root, path, out JsonElement array) || array.ValueKind != JsonValueKind.Array)
                return Fail(config, $"[{path}] is not a JSON array in the input.");

            string field = (ReadValue(config, FIELD_PARAM) ?? string.Empty).Trim();
            string output = (ReadValue(config, OUTPUT_PARAM) ?? string.Empty).Trim();
            if (output.Length == 0)
                output = DEFAULT_LIST_OUTPUT;

            string separator = ReadValue(config, SEPARATOR_PARAM);
            if (string.IsNullOrEmpty(separator))
                separator = DEFAULT_SEPARATOR;

            List<string> values = new List<string>();

            foreach (JsonElement item in array.EnumerateArray())
            {
                if (field.Length > 0)
                {
                    if (item.ValueKind == JsonValueKind.Object && TryNavigate(item, field, out JsonElement fieldValue))
                        values.Add(AsText(fieldValue));
                }
                else
                {
                    values.Add(AsText(item));
                }
            }

            string joined = string.Join(separator, values);
            SetTapeValue(config, output, joined);
            Logging.Info($"{TASK_COMMAND_ID} {LIST_CLI_ARG}: [{path}] -> {values.Count} value(s) in [{output}]");
            return true;
        }

        #endregion

        #region Helpers

        bool TryParseInput(Configuration config, out JsonElement root, out string error)
        {
            root = default;
            error = null;

            string key = (ReadValue(config, INPUT_PARAM) ?? string.Empty).Trim();
            if (key.Length == 0)
            {
                error = $"{INPUT_PARAM} is required and was empty — name the run value holding the JSON.";
                return false;
            }

            string raw = ReadValue(config, key);

            if (string.IsNullOrWhiteSpace(raw))
            {
                error = $"run value [{key}] is empty — there is no JSON to read.";
                return false;
            }

            try
            {
                string json = raw.Trim();

                // Agents still wrap JSON in a fenced code block often enough that refusing it
                // would burn the whole poll cycle for formatting alone.
                if (json.StartsWith("```", StringComparison.Ordinal))
                {
                    int firstLine = json.IndexOf('\n');
                    if (firstLine >= 0)
                        json = json.Substring(firstLine + 1);
                    else if (json.Length > 3)
                        json = json.Substring(3);

                    json = json.TrimEnd();
                    if (json.EndsWith("```", StringComparison.Ordinal))
                        json = json.Substring(0, json.Length - 3).TrimEnd();
                }

                if (TryParseElement(json, out root))
                    return true;

                // An agent can put a few lines of prose BEFORE the JSON even when the prompt asks
                // for JSON only. Find the largest valid JSON object or array in the text.
                if (TryExtractJson(json, out root))
                    return true;

                using (JsonDocument document = JsonDocument.Parse(json))
                {
                    root = document.RootElement.Clone();
                    return true;
                }
            }
            catch (JsonException exc)
            {
                error = $"run value [{key}] is not valid JSON: {exc.Message}";
                return false;
            }
        }

        static bool TryParseElement(string json, out JsonElement root)
        {
            root = default;

            try
            {
                using (JsonDocument document = JsonDocument.Parse(json))
                {
                    root = document.RootElement.Clone();
                    return true;
                }
            }
            catch (JsonException)
            {
                return false;
            }
        }

        static bool TryExtractJson(string text, out JsonElement root)
        {
            root = default;
            int bestLength = 0;

            for (int start = 0; start < text.Length; start++)
            {
                char open = text[start];
                if (open != '{' && open != '[')
                    continue;

                char close = open == '{' ? '}' : ']';
                int end = text.LastIndexOf(close);
                if (end <= start)
                    continue;

                int length = end - start + 1;
                if (length <= bestLength)
                    continue;

                if (TryParseElement(text.Substring(start, length), out JsonElement candidate))
                {
                    root = candidate;
                    bestLength = length;
                }
            }

            return bestLength > 0;
        }

        static bool TryNavigate(JsonElement element, string path, out JsonElement found)
        {
            found = element;

            if (string.IsNullOrWhiteSpace(path) || path.Trim() == "." || path.Trim() == "$")
                return true;

            foreach (string rawPart in path.Split('.'))
            {
                string part = rawPart.Trim();
                if (part.Length == 0)
                    return false;

                string property = part;
                int bracket = part.IndexOf('[');
                if (bracket >= 0)
                    property = part.Substring(0, bracket);

                if (property.Length > 0)
                {
                    if (found.ValueKind != JsonValueKind.Object || !found.TryGetProperty(property, out JsonElement child))
                        return false;

                    found = child;
                }

                if (bracket >= 0 && part.EndsWith("]", StringComparison.Ordinal))
                {
                    string inner = part.Substring(bracket + 1, part.Length - bracket - 2);
                    if (!int.TryParse(inner, out int index))
                        return false;
                    if (index < 0)
                        index = found.GetArrayLength() + index;
                    if (found.ValueKind != JsonValueKind.Array || index < 0 || index >= found.GetArrayLength())
                        return false;

                    found = found[index];
                }
            }

            return true;
        }

        static string AsText(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    return element.GetString() ?? string.Empty;
                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                    return element.GetRawText();
                case JsonValueKind.Null:
                case JsonValueKind.Undefined:
                    return string.Empty;
                default:
                    return element.GetRawText();
            }
        }

        static string ReadValue(Configuration config, string key)
        {
            if (config == null || config.Pairs == null)
                return string.Empty;

            string found = null;
            foreach (ConfigPair pair in config.Pairs)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    found = pair.Value ?? string.Empty;
            }

            return found;
        }

        static void SetTapeValue(Configuration config, string key, string value)
        {
            config.Pairs.Add(new ConfigPair() { Key = key, Value = value ?? string.Empty });
        }

        static string Method(string taskCommandString)
        {
            string[] parts = (taskCommandString ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 1 ? parts[1] : string.Empty;
        }

        static bool Fail(Configuration config, string reason)
        {
            Logging.Error($"{TASK_COMMAND_ID}: {reason}");
            SetTapeValue(config, RUN_MESSAGE_PARAM, reason);
            return false;
        }

        #endregion
    }
}
