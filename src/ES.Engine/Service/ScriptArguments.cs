using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace ES.Engine.Service
{
    /// <summary>
    /// What a skill script is actually given on its command line.
    ///
    /// ⚠️ THE OLD CONTRACT COULD NOT CARRY A SPACE. `args` was split on whitespace before the script
    /// saw it, so `--title PROBE two words` reached argparse as `--title PROBE two` plus a stray
    /// `words`, and `--title PROBE\u00a0two\u00a0words` arrived with the escapes intact. A model writing a
    /// command line by hand gets this wrong often, and every wrong call cost a strike against the run's
    /// failure budget — four of them and the run was dead before the model could correct itself.
    ///
    /// Two shapes are accepted now, and both are ordinary JSON, which is what a model produces
    /// reliably:
    ///
    ///   args:  ["create", "--board", "BT", "--title", "two words"]      -> exact argv, no guessing
    ///   input: {"board":"BT","title":"two words","idempotency":"k"}     -> --board BT --title "two words" --idempotency k
    ///
    /// A plain string `args` still behaves as before, because every shipped skill uses it.
    ///
    /// ⚠️ The object form is BEST EFFORT and deliberately so: a key becomes `--kebab-case`, which is
    /// what nearly every argparse CLI uses, and a key that the script does not define is refused by
    /// the script itself with its own usage text — a correctable message, not a silent wrong run.
    /// Nothing is invented and nothing is dropped; keys are emitted in the order they were written.
    /// </summary>
    internal static class ScriptArguments
    {
        /// <summary>The tokens after the script path: an argv array if one was given, else the old split.</summary>
        public static List<string> Parse(string args)
        {
            List<string> tokens = new List<string>();

            if (string.IsNullOrWhiteSpace(args))
                return tokens;

            string trimmed = args.Trim();

            if (trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                try
                {
                    using (JsonDocument document = JsonDocument.Parse(trimmed))
                    {
                        if (document.RootElement.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement element in document.RootElement.EnumerateArray())
                                tokens.Add(element.ValueKind == JsonValueKind.String
                                               ? element.GetString()
                                               : element.ToString());

                            return tokens;
                        }
                    }
                }
                catch (JsonException)
                {
                    // Not a JSON array after all: fall through to the whitespace split rather than
                    // refusing a call the old contract would have accepted.
                }
            }

            foreach (string token in trimmed.Split(new[] { ' ', '\t', '\r', '\n' },
                                                   StringSplitOptions.RemoveEmptyEntries))
                tokens.Add(token);

            return tokens;
        }

        /// <summary>
        /// The flags an object-shaped <c>input</c> stands for, or null when the input is not an object
        /// (in which case it is content for standard input and must be left alone).
        /// </summary>
        public static List<string> FromInput(string input)
        {
            if (string.IsNullOrWhiteSpace(input) || !input.TrimStart().StartsWith("{", StringComparison.Ordinal))
                return null;

            JsonDocument document;

            try
            {
                document = JsonDocument.Parse(input);
            }
            catch (JsonException)
            {
                return null;
            }

            using (document)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return null;

                List<string> tokens = new List<string>();

                foreach (JsonProperty property in document.RootElement.EnumerateObject())
                {
                    JsonElement value = property.Value;

                    // A null is "not given", not the string "null": emitting --due null would put the
                    // word on the command line and earn another usage error.
                    if (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Undefined)
                        continue;

                    string name = "--" + Kebab(property.Name);

                    if (value.ValueKind == JsonValueKind.True)
                    {
                        tokens.Add(name);

                        continue;
                    }

                    // A false flag is omitted entirely: `--verbose false` is not how argparse reads it.
                    if (value.ValueKind == JsonValueKind.False)
                        continue;

                    tokens.Add(name);

                    tokens.Add(value.ValueKind == JsonValueKind.String
                                   ? value.GetString()
                                   : value.ValueKind == JsonValueKind.Array
                                       ? string.Join(",", Flatten(value))
                                       : value.ToString());
                }

                return tokens.Count == 0 ? null : tokens;
            }
        }

        static IEnumerable<string> Flatten(JsonElement array)
        {
            // Indexed on purpose: JsonElement has no enumerator on netstandard2.0, and ES.Engine is a
            // netstandard2.0 library because the same DLL runs on the Pi.
            for (int index = 0; index < array.GetArrayLength(); index++)
            {
                JsonElement item = array[index];

                yield return item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString();
            }
        }

        /// <summary>idempotencyKey -> idempotency-key, snake_case -> snake-case, already-kebab kept.</summary>
        internal static string Kebab(string name)
        {
            if (string.IsNullOrEmpty(name))
                return name;

            System.Text.StringBuilder text = new System.Text.StringBuilder(name.Length + 4);

            for (int index = 0; index < name.Length; index++)
            {
                char current = name[index];

                if (current == '_' || current == ' ')
                {
                    text.Append('-');

                    continue;
                }

                if (char.IsUpper(current) && index > 0 && text.Length > 0 && text[text.Length - 1] != '-')
                    text.Append('-');

                text.Append(char.ToLower(current, CultureInfo.InvariantCulture));
            }

            return text.ToString();
        }
    }
}
