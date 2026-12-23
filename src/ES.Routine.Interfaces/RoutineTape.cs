using System;
using System.Text;
using Fe.Core;
using Fe.Proto.Config;

namespace ES.Routine.Interfaces
{
    /// <summary>
    /// <c>{Name}</c> substitution against a run's tape.
    ///
    /// This lived inside the AgentRun handler, which meant exactly ONE handler could put a run's values
    /// into what it produced. Everything else sent the placeholder literally: a Notify step configured
    /// with <c>Message={AgentReport}</c> emailed the words "{AgentReport}" as both subject and body —
    /// found live on 2026-10-28 the first time a real routine told a person anything.
    ///
    /// The tape belongs to the run, not to a handler, so the rule lives here where every handler can
    /// reach it. An unknown name is left as written: it is text the author wrote, and a missing value
    /// must not silently delete a sentence.
    /// </summary>
    public static class RoutineTape
    {
        /// <summary>
        /// Replace every <c>{Name}</c> that names a value on the tape. <paramref name="caller"/> only
        /// labels the log line, so a run's transcript says which step used the values.
        /// </summary>
        public static string Substitute(string text, Configuration config, string caller)
            => SubstituteCore(text, config, caller, null);

        /// <summary>
        /// Substitute like <see cref="Substitute"/>, but JSON-escape every substituted value so an agent's
        /// prose can be placed inside a JSON string template without breaking the document.
        /// </summary>
        public static string SubstituteJson(string text, Configuration config, string caller)
            => SubstituteCore(text, config, caller, EscapeJson);

        static string SubstituteCore(string text, Configuration config, string caller, Func<string, string> transform)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('{') < 0 || config == null || config.Pairs == null)
                return text;

            StringBuilder result = new StringBuilder();
            int index = 0;
            int replaced = 0;

            while (index < text.Length)
            {
                int open = text.IndexOf('{', index);

                if (open < 0)
                {
                    result.Append(text, index, text.Length - index);

                    break;
                }

                int close = text.IndexOf('}', open + 1);

                if (close < 0)
                {
                    result.Append(text, index, text.Length - index);

                    break;
                }

                string name = text.Substring(open + 1, close - open - 1).Trim();

                // A JSON document starts with an outer `{` whose first matching `}` can belong to a
                // nested placeholder. A name holding quotes/colons/braces is not a placeholder: keep
                // the brace as text and keep scanning, so `{TriageVerdict}` inside a JSON body is
                // still found. Unknown simple names are left exactly as written.
                if (!IsPlaceholderName(name))
                {
                    result.Append(text, index, open - index + 1);
                    index = open + 1;

                    continue;
                }

                result.Append(text, index, open - index);

                string value = ReadValue(config, name);

                if (value != null)
                {
                    result.Append(transform == null ? value : transform(value));
                    replaced++;
                }
                else
                {
                    // Not a value on this run: it is text the author wrote, and it stays.
                    result.Append(text, open, close - open + 1);
                }

                index = close + 1;
            }

            if (replaced > 0)
                Logging.Info($"{caller} used {replaced} value(s) from the run");

            return result.ToString();
        }

        /// <summary>A placeholder name is a simple tape key, not the text of a JSON object.</summary>
        static bool IsPlaceholderName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;

            foreach (char ch in name)
            {
                if (!(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == '.'))
                    return false;
            }

            return true;
        }

        /// <summary>Escape a value for use inside a JSON string (without the surrounding quotes).</summary>
        static string EscapeJson(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;

            StringBuilder escaped = new StringBuilder(value.Length + 16);

            foreach (char ch in value)
            {
                switch (ch)
                {
                    case '\\': escaped.Append("\\\\"); break;
                    case '"': escaped.Append("\\\""); break;
                    case '\n': escaped.Append("\\n"); break;
                    case '\r': escaped.Append("\\r"); break;
                    case '\t': escaped.Append("\\t"); break;
                    case '\b': escaped.Append("\\b"); break;
                    case '\f': escaped.Append("\\f"); break;
                    default:
                        if (ch < ' ')
                            escaped.Append("\\u").Append(((int)ch).ToString("x4"));
                        else
                            escaped.Append(ch);
                        break;
                }
            }

            return escaped.ToString();
        }

        /// <summary>
        /// The value for a name, NEWEST WINNING.
        ///
        /// The tape can legitimately hold the same key twice — a trigger payload sets one, a step writes
        /// another — and the run's rule is that the last one is current. Returning the first match was a
        /// regression this very test caught: <c>AgentRunSubstituteTests.The_newest_value_for_a_name_wins</c>
        /// went red the moment the algorithm moved here.
        /// </summary>
        private static string ReadValue(Configuration config, string name)
        {
            string found = null;

            foreach (ConfigPair pair in config.Pairs)
            {
                if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                    found = pair.Value ?? string.Empty;
            }

            return found;
        }
    }
}
