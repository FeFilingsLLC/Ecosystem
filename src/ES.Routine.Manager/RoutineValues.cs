using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.IO;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.IO;

namespace ES.Routine.Manager
{
    /// <summary>
    /// The permitted values for Choice parameters, by set name, read from
    /// <c>&lt;LocalAppData&gt;/RoutineValues.cfg</c> — so the owner can change what a dropdown offers WITHOUT a
    /// redeploy, which is the point of putting them here rather than in the handler's C#.
    ///
    /// ⚠️ What a set here CANNOT do: teach a handler a value it does not implement. A handler's behaviour is
    /// code; this decides what is OFFERED and, from step 4, what validation ACCEPTS. The shipped default lists
    /// exactly what each handler implements — adding a value that works needs a change in the handler, and the
    /// set is where you say so.
    ///
    /// ⚠️ One source, two uses. The console offers these and the manager refuses anything else on save. Two
    /// lists would mean the editor offering something the save then rejects, which reads as a broken editor
    /// rather than a rule.
    ///
    /// The file is the same shape as the other handler configs: a JSON Configuration of name → values, values
    /// separated by ';'.
    ///
    ///   {"pairs":[{"key":"guardforms","value":"equals;contains;matches;nonempty;empty;atLeast;atMost"},
    ///             {"key":"guardonfail","value":"Stop;Continue"}]}
    /// </summary>
    public static class RoutineValues
    {
        public const string FILE_NAME = "RoutineValues.cfg";

        /// <summary>
        /// The sets shipped with the estate — each one exactly what its handler implements. A missing file
        /// falls back to these rather than to nothing, so a config the owner has not written yet cannot make
        /// the editor offer an empty dropdown.
        /// </summary>
        public static IDictionary<string, IList<string>> Defaults() =>
            new Dictionary<string, IList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                {
                    "guardforms",
                    new List<string>() { "equals", "contains", "matches", "nonempty", "empty", "atLeast", "atMost" }
                },
                {
                    "guardonfail",
                    new List<string>() { "Stop", "Continue", "Skip" }
                },
                {
                    "changecompare",
                    new List<string>() { "value", "hash" }
                },
                {
                    "changeonnochange",
                    new List<string>() { "Skip", "Stop", "Continue" }
                },
                {
                    "collectformats",
                    new List<string>() { "sections", "table", "json" }
                },
                {
                    "eachonfailure",
                    new List<string>() { "Continue", "Stop" }
                },
                {
                    "eachempty",
                    new List<string>() { "Skip", "Continue" }
                },
                {
                    "httpmethods",
                    new List<string>() { "GET", "POST", "PUT", "PATCH", "DELETE" }
                },
                {
                    "httpbodymodes",
                    new List<string>() { "raw", "json" }
                }
            };

        /// <summary>Every set, the file's values overriding the shipped ones by name.</summary>
        public static IDictionary<string, IList<string>> All()
        {
            IDictionary<string, IList<string>> sets = Defaults();

            string path = PathFor();

            if (path == null)
                return sets;

            if (!Files.TryReadFile(path, out string content, false))
            {
                Logging.Warn($"No {FILE_NAME} for the routine manager — writing an example at {path}");

                SaveExample(path, sets);

                return sets;
            }

            try
            {
                Configuration config = Configuration.Parser.ParseJson(content);

                return Merge(sets, config);
            }
            catch (Exception exc)
            {
                Logging.Error($"Could not read {FILE_NAME} at {path} — keeping the built-in sets", exc);
            }

            return sets;
        }

        /// <summary>
        /// The file's sets over the defaults, by name. Pure, so the rules can be pinned without a file — and
        /// the rules are worth pinning, because this is what both the console's dropdowns and the save-time
        /// refusal will read.
        /// </summary>
        public static IDictionary<string, IList<string>> Merge(
            IDictionary<string, IList<string>> sets, Configuration fromFile)
        {
            if (fromFile == null || fromFile.Pairs == null)
                return sets;

            foreach (ConfigPair pair in fromFile.Pairs)
            {
                if (pair == null || string.IsNullOrWhiteSpace(pair.Key))
                    continue;

                List<string> values = new List<string>();

                foreach (string value in (pair.Value ?? string.Empty).Split(';'))
                {
                    if (!string.IsNullOrWhiteSpace(value))
                        values.Add(value.Trim());
                }

                // ⚠️ An empty set would offer an empty dropdown AND (from step 4) refuse every value: an
                // owner who blanked a line by accident should keep the shipped set, not lose the parameter.
                if (values.Count > 0)
                    sets[pair.Key.Trim()] = values;
            }

            return sets;
        }

        /// <summary>The values for one set, or an empty list if the name is unknown.</summary>
        public static IList<string> Set(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return new List<string>();

            IDictionary<string, IList<string>> sets = All();

            return sets.TryGetValue(name.Trim(), out IList<string> values) ? values : new List<string>();
        }

        public static string PathFor()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                return fs == null ? null : Path.Combine(fs.LocalAppData, FILE_NAME);
            }
            catch (Exception)
            {
                // No file system yet (a unit test, or a host that failed to wire one): the defaults are
                // still true, so this is not worth a log line of its own.
                return null;
            }
        }

        /// <summary>
        /// Write the sets out as an example, so the owner has a file to edit rather than a filename to
        /// discover. Same shape as every other handler config in the estate.
        /// </summary>
        private static void SaveExample(string path, IDictionary<string, IList<string>> sets)
        {
            try
            {
                Configuration config = new Configuration();

                foreach (KeyValuePair<string, IList<string>> set in sets)
                    config.Pairs.Add(new ConfigPair() { Key = set.Key, Value = string.Join(";", set.Value) });

                if (!Files.TrySaveToFile(path, config.ToString()))
                    Logging.Error($"Failed to write the example {FILE_NAME} at {path}");
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to write the example {FILE_NAME} at {path}", exc);
            }
        }
    }
}
