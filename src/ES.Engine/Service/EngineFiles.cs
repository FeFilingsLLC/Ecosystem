using Fe.Core;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ES.Engine.Service
{
    /// <summary>
    /// The file tools: read, search, write and a single-piece edit, inside the terminal's roots.
    ///
    /// Why these exist at all: an agent's hands were a shell, so reading code meant `cat` (a whole file
    /// into the context, no line numbers) and searching meant `grep` typed out fresh each time. Editing
    /// meant `sed` or a heredoc — which is the class of edit this estate already refused for estate
    /// files, done anyway because there was nothing else. Architecture work is *reading a lot*, and
    /// reading is what an engine could not do well.
    ///
    /// Four tools, TWO grants:
    ///
    ///   * `file_read` — <see cref="READ_TOOL"/>, <see cref="SEARCH_TOOL"/>. Reading inside the roots an
    ///     agent already works in.
    ///   * `file_edit` — <see cref="WRITE_TOOL"/>, <see cref="PATCH_TOOL"/>. Changing a file. A power,
    ///     and one worth granting on its own: an agent that should look at code is not thereby an agent
    ///     that should rewrite it.
    ///
    /// Neither grant comes from the empty-tool-list default — the same rule as a shell, and for the same
    /// reason: "all of them" would hand a writer to every agent on the engine.
    ///
    /// ⚠️ Bounded by the SAME roots as the shell (`TERMINALROOTS`, and the same resolution, so `~` and a
    /// bare relative path behave identically here and in `run_command`). A file tool that could reach
    /// anywhere would be a wider door than the shell it is meant to make pleasant, and it would be the
    /// one door with no policy written down.
    ///
    /// ⚠️ What this is not: a boundary against a hostile model. It is bounded to roots and it refuses the
    /// shapes that cannot be undone quietly (see <see cref="PatchFile"/>) — it stops a mistake.
    /// </summary>
    internal static class EngineFiles
    {
        #region Constants

        public const string READ_TOOL = "read_file";
        public const string SEARCH_TOOL = "search_files";
        public const string WRITE_TOOL = "write_file";
        public const string PATCH_TOOL = "patch";

        /// <summary>The two grants. They are not tool names: two tools share each one.</summary>
        public const string READ_GRANT = "file_read";
        public const string EDIT_GRANT = "file_edit";

        const string PATH_PARAM = "path";
        const string OFFSET_PARAM = "offset";
        const string LIMIT_PARAM = "limit";
        const string PATTERN_PARAM = "pattern";
        const string TARGET_PARAM = "target";
        const string GLOB_PARAM = "file_glob";
        const string MODE_PARAM = "output_mode";
        const string CONTENT_PARAM = "content";
        const string OLD_PARAM = "old_string";
        const string NEW_PARAM = "new_string";
        const string REPLACE_ALL_PARAM = "replace_all";

        const int DEFAULT_READ_LIMIT = 2000;
        const int MAX_READ_LIMIT = 4000;
        const int MAX_SEARCH_MATCHES = 200;

        /// <summary>A file bigger than this is not code, and reading it is not a plan.</summary>
        const long MAX_FILE_BYTES = 2000000;

        /// <summary>Directories a search never descends into. Not a policy — noise.</summary>
        static readonly string[] SKIP_DIRECTORIES =
        {
            ".git", "node_modules", "bin", "obj", "packages", ".venv", "venv", "__pycache__",
            ".terraform", "dist", "build", ".vs", ".idea", ".dotnet", ".nuget"
        };

        #endregion

        #region read_file

        internal static bool ReadFile(Configuration inputs, out string output)
        {
            output = string.Empty;

            string path = ReadValue(inputs, PATH_PARAM);

            if (!EngineTerminal.TryResolveWithinRoots(path, out string resolved, out string pathError))
            {
                output = pathError;

                return false;
            }

            if (!File.Exists(resolved))
            {
                output = $"No file at [{resolved}]. Search for it with {SEARCH_TOOL}, or check the path.";

                return false;
            }

            try
            {
                FileInfo info = new FileInfo(resolved);

                if (info.Length > MAX_FILE_BYTES)
                {
                    output = $"[{resolved}] is {info.Length / 1024}KB — too big to read whole. Search it with "
                             + $"{SEARCH_TOOL} and read the region you need.";

                    return false;
                }

                string text = ReadText(resolved);

                if (LooksBinary(text))
                {
                    output = $"[{resolved}] is not text (it contains a null byte). It cannot be read as source.";

                    return false;
                }

                string[] lines = SplitLines(text);

                int offset = ReadInt(inputs, OFFSET_PARAM, 1);
                int limit = Math.Min(ReadInt(inputs, LIMIT_PARAM, DEFAULT_READ_LIMIT), MAX_READ_LIMIT);

                if (offset < 1)
                    offset = 1;

                output = FormatLines(lines, offset, limit, resolved);

                return true;
            }
            catch (Exception exc)
            {
                output = $"Could not read [{resolved}]: {exc.Message}";

                return false;
            }
        }

        /// <summary>
        /// Line-numbered output, with the line count said out loud so a caller can page rather than
        /// guess. Numbered because every instruction that follows ("read the caller on line 84") needs
        /// a number to name.
        /// </summary>
        internal static string FormatLines(string[] lines, int offset, int limit, string resolved)
        {
            StringBuilder text = new StringBuilder();

            int total = lines.Length;
            int first = Math.Min(offset, Math.Max(total, 1));
            int last = Math.Min(first + limit - 1, total);

            for (int i = first; i <= last; i++)
                text.AppendLine($"{i}|{lines[i - 1]}");

            text.AppendLine();
            text.Append($"[{resolved}: lines {first}-{last} of {total}");

            if (last < total)
                text.Append($"; continue with offset={last + 1}");
            else if (total == 0)
                text.Append("; the file is empty");

            text.Append(']');

            return text.ToString();
        }

        #endregion

        #region search_files

        internal static bool SearchFiles(Configuration inputs, out string output)
        {
            output = string.Empty;

            string pattern = ReadValue(inputs, PATTERN_PARAM);

            if (string.IsNullOrWhiteSpace(pattern))
            {
                output = $"'{PATTERN_PARAM}' is required: give the regex to look for.";

                return false;
            }

            string target = ReadValue(inputs, TARGET_PARAM);
            string mode = ReadValue(inputs, MODE_PARAM);
            string glob = ReadValue(inputs, GLOB_PARAM);
            string requested = ReadValue(inputs, PATH_PARAM);

            bool filesOnly = string.Equals(target, "files", StringComparison.OrdinalIgnoreCase);

            // A search that is not told where to look starts at the first root, which is the checkout an
            // agent works in — not at "/", which would be a filesystem tour and a slow one.
            if (string.IsNullOrWhiteSpace(requested))
            {
                List<string> roots = EngineTerminal.Roots();

                if (roots.Count == 0)
                {
                    output = "No roots are configured, so there is nowhere to search.";

                    return false;
                }

                requested = roots[0];
            }

            if (!EngineTerminal.TryResolveWithinRoots(requested, out string root, out string pathError))
            {
                output = pathError;

                return false;
            }

            if (!Directory.Exists(root) && !File.Exists(root))
            {
                output = $"No directory or file at [{root}].";

                return false;
            }

            Regex matcher;

            try
            {
                matcher = filesOnly ? null : new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
            }
            catch (Exception exc)
            {
                output = $"That is not a usable regex: {exc.Message}";

                return false;
            }

            try
            {
                List<string> files = EnumerateFiles(root, glob).ToList();

                List<string> results = new List<string>();
                int matchCount = 0;
                int truncated = 0;

                foreach (string file in files)
                {
                    FileInfo info = new FileInfo(file);

                    if (info.Length > MAX_FILE_BYTES)
                        continue;

                    if (filesOnly)
                    {
                        if (matcher == null || matcher.IsMatch(Path.GetFileName(file)) || matcher.IsMatch(file))
                        {
                            results.Add(Relative(file));
                            matchCount++;
                        }

                        if (matchCount >= MAX_SEARCH_MATCHES) { truncated = 1; break; }

                        continue;
                    }

                    string text = ReadText(file);

                    if (LooksBinary(text))
                        continue;

                    string[] lines = SplitLines(text);
                    int perFile = 0;

                    for (int i = 0; i < lines.Length; i++)
                    {
                        if (!matcher.IsMatch(lines[i]))
                            continue;

                        perFile++;
                        matchCount++;

                        if (string.Equals(mode, "count", StringComparison.OrdinalIgnoreCase))
                            break;

                        results.Add($"{Relative(file)}:{i + 1}: {Trim(lines[i], 200)}");

                        if (matchCount >= MAX_SEARCH_MATCHES) { truncated = 1; break; }
                    }

                    if (string.Equals(mode, "count", StringComparison.OrdinalIgnoreCase) && perFile > 0)
                        results.Add($"{Relative(file)}: {perFile}");

                    if (truncated == 1)
                        break;
                }

                if (results.Count == 0)
                {
                    output = $"No match for [{pattern}] in [{Relative(root)}]"
                             + (string.IsNullOrWhiteSpace(glob) ? string.Empty : $" (files matching {glob})") + ".";

                    return true;
                }

                StringBuilder report = new StringBuilder();

                report.AppendLine($"{matchCount} match(es) for [{pattern}] in [{Relative(root)}]"
                                  + (string.IsNullOrWhiteSpace(glob) ? string.Empty : $" (files matching {glob})") + ":");

                foreach (string line in results.Take(MAX_SEARCH_MATCHES))
                    report.AppendLine("  " + line);

                if (truncated == 1)
                    report.AppendLine($"  … stopped at {MAX_SEARCH_MATCHES}; narrow the pattern or the path.");

                output = report.ToString().TrimEnd();

                return true;
            }
            catch (Exception exc)
            {
                output = $"Search failed: {exc.Message}";

                return false;
            }
        }

        private static IEnumerable<string> EnumerateFiles(string root, string glob)
        {
            if (File.Exists(root))
            {
                yield return root;

                yield break;
            }

            Stack<string> pending = new Stack<string>();
            pending.Push(root);

            while (pending.Count > 0)
            {
                string directory = pending.Pop();

                string[] entries;

                try
                {
                    entries = Directory.GetFileSystemEntries(directory);
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (string entry in entries)
                {
                    if (Directory.Exists(entry))
                    {
                        string name = Path.GetFileName(entry);

                        if (SKIP_DIRECTORIES.Any(skip => string.Equals(skip, name, StringComparison.OrdinalIgnoreCase)))
                            continue;

                        pending.Push(entry);

                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(glob) && !MatchGlob(Path.GetFileName(entry), glob))
                        continue;

                    yield return entry;
                }
            }
        }

        /// <summary>
        /// `*.cs`, `*Test*`, `*.py` — the three shapes anyone actually types. A full glob engine would be
        /// more code than it is worth here, and a pattern this does not understand matches nothing rather
        /// than everything, which is the safe direction to be wrong in.
        /// </summary>
        internal static bool MatchGlob(string name, string glob)
        {
            string expression = "^" + Regex.Escape(glob).Replace("\\*", ".*").Replace("\\?", ".") + "$";

            return Regex.IsMatch(name, expression, RegexOptions.IgnoreCase);
        }

        #endregion

        #region write_file

        internal static bool WriteFile(Configuration inputs, out string output)
        {
            output = string.Empty;

            string path = ReadValue(inputs, PATH_PARAM);

            if (string.IsNullOrWhiteSpace(path))
            {
                output = $"'{PATH_PARAM}' is required: give the file to write.";

                return false;
            }

            if (!EngineTerminal.TryResolveWithinRoots(path, out string resolved, out string pathError))
            {
                output = pathError;

                return false;
            }

            if (!TryReadWriteContent(inputs, out string content, out string contentError))
            {
                output = contentError;

                return false;
            }

            try
            {
                string directory = Path.GetDirectoryName(resolved);

                if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
                    Directory.CreateDirectory(directory);

                bool existed = File.Exists(resolved);

                File.WriteAllText(resolved, content);

                output = $"{(existed ? "Replaced" : "Wrote")} [{resolved}] — {content.Length} character(s), "
                         + $"{SplitLines(content).Length} line(s). Read it back before you rely on it.";

                return true;
            }
            catch (Exception exc)
            {
                output = $"Could not write [{resolved}]: {exc.Message}";

                return false;
            }
        }

        /// <summary>
        /// Reads the <c>content</c> parameter for <see cref="WriteFile"/>. A missing or empty
        /// parameter must be refused, not silently coerced to an empty string: models occasionally
        /// emit a call with only a path, and reporting success on a 0-byte file loops until the
        /// repeated-turn ceiling. Use the shell if an empty file is genuinely wanted.
        /// </summary>
        internal static bool TryReadWriteContent(Configuration inputs, out string content, out string error)
        {
            content = ReadValue(inputs, CONTENT_PARAM);
            error = string.Empty;

            if (string.IsNullOrEmpty(content))
            {
                error = $"'{CONTENT_PARAM}' is required and must not be empty: give the full content to write (write_file will not create a missing/0-byte file from an absent value).";
                return false;
            }

            return true;
        }

        #endregion

        #region patch

        /// <summary>
        /// Replace one piece of text in one file.
        ///
        /// The rule that matters: the text must match **exactly once**, or the edit does not happen. No
        /// match means the file has moved on since it was read; two matches means the caller was not
        /// specific enough and the *wrong* line is about to change — and a wrong edit to working code is
        /// invisible until something breaks. `replace_all` is the caller saying it meant all of them.
        ///
        /// A whitespace-only mismatch is retried trimmed, because a model re-typing an indented block gets
        /// the indentation wrong far more often than it gets the code wrong — but a trimmed match that is
        /// itself ambiguous is still refused.
        /// </summary>
        internal static bool PatchFile(Configuration inputs, out string output)
        {
            output = string.Empty;

            string path = ReadValue(inputs, PATH_PARAM);
            string oldText = ReadValue(inputs, OLD_PARAM);
            string newText = ReadValue(inputs, NEW_PARAM) ?? string.Empty;
            bool replaceAll = ReadBool(inputs, REPLACE_ALL_PARAM);

            if (string.IsNullOrWhiteSpace(path))
            {
                output = $"'{PATH_PARAM}' is required: give the file to change.";

                return false;
            }

            if (string.IsNullOrEmpty(oldText))
            {
                output = $"'{OLD_PARAM}' is required: give the exact text to replace "
                         + $"(read it first with {READ_TOOL}). {WRITE_TOOL} replaces a whole file.";

                return false;
            }

            if (!EngineTerminal.TryResolveWithinRoots(path, out string resolved, out string pathError))
            {
                output = pathError;

                return false;
            }

            if (!File.Exists(resolved))
            {
                output = $"No file at [{resolved}] — {PATCH_TOOL} changes a file that exists; "
                         + $"{WRITE_TOOL} creates one.";

                return false;
            }

            try
            {
                string original = ReadText(resolved);

                if (!ApplyPatch(original, oldText, newText, replaceAll, out string patched, out string error))
                {
                    output = error;

                    return false;
                }

                File.WriteAllText(resolved, patched);

                string confirmation = ReadText(resolved) == patched
                    ? "written and read back"
                    : "⚠️ the file on disk does not match what was written";

                output = $"Patched [{resolved}] — {confirmation}.\n\n"
                         + Describe(original, patched);

                return true;
            }
            catch (Exception exc)
            {
                output = $"Could not patch [{resolved}]: {exc.Message}";

                return false;
            }
        }

        /// <summary>
        /// The matching rules, as a pure function so they can be tested without a filesystem — this is
        /// the part that must not be wrong, and a rule that only holds when a fixture happens to exist is
        /// not pinned.
        /// </summary>
        internal static bool ApplyPatch(string content, string oldText, string newText, bool replaceAll,
            out string patched, out string error)
        {
            patched = content;
            error = string.Empty;

            if (string.IsNullOrEmpty(oldText))
            {
                error = "There is nothing to look for: the text to replace is empty.";

                return false;
            }

            int occurrences = CountOccurrences(content, oldText);

            if (occurrences == 1)
            {
                patched = ReplaceOnce(content, oldText, newText);

                return true;
            }

            if (occurrences > 1)
            {
                if (replaceAll)
                {
                    patched = content.Replace(oldText, newText);

                    return true;
                }

                error = $"That text appears {occurrences} times in the file, so changing it would change "
                        + "the wrong one. Include more of the surrounding text to make it unique, or pass "
                        + $"'{REPLACE_ALL_PARAM}' to change every occurrence.";

                return false;
            }

            // Exact match failed: try again ignoring leading and trailing whitespace per line.
            if (TryTrimmedMatch(content, oldText, newText, out patched, out int trimmedMatches, out error))
                return true;

            error = string.IsNullOrEmpty(error)
                ? $"That text is not in the file any more — read it again with {READ_TOOL} before changing it, "
                  + "the file has moved on."
                : error;

            return false;
        }

        private static bool TryTrimmedMatch(string content, string oldText, string newText, out string patched,
            out int matches, out string error)
        {
            patched = content;
            matches = 0;
            error = string.Empty;

            string[] contentLines = SplitLines(content);
            string[] oldLines = SplitLines(oldText).Where(l => l.Trim().Length > 0).ToArray();

            if (oldLines.Length == 0)
                return false;

            List<int> starts = new List<int>();

            for (int i = 0; i + oldLines.Length <= contentLines.Length; i++)
            {
                bool same = true;

                for (int j = 0; j < oldLines.Length; j++)
                {
                    if (!string.Equals(contentLines[i + j].Trim(), oldLines[j].Trim(), StringComparison.Ordinal))
                    {
                        same = false;

                        break;
                    }
                }

                if (same)
                    starts.Add(i);
            }

            matches = starts.Count;

            if (starts.Count == 0)
                return false;

            if (starts.Count > 1)
            {
                error = $"That text matches {starts.Count} places once indentation is ignored, so it is not "
                        + "specific enough. Include more of the surrounding text.";

                return false;
            }

            // One match: replace exactly those lines, keeping everything around them.
            List<string> result = new List<string>();
            result.AddRange(contentLines.Take(starts[0]));
            result.AddRange(SplitLines(newText));
            result.AddRange(contentLines.Skip(starts[0] + oldLines.Length));

            patched = string.Join("\n", result);

            return true;
        }

        /// <summary>
        /// What changed, in the shape a reviewer reads: the replaced lines out, the new lines in. Not a
        /// full unified diff — the caller just made this change and needs to see it was the right one.
        /// </summary>
        internal static string Describe(string original, string patched)
        {
            string[] before = SplitLines(original);
            string[] after = SplitLines(patched);

            int first = 0;

            while (first < before.Length && first < after.Length
                   && string.Equals(before[first], after[first], StringComparison.Ordinal))
            {
                first++;
            }

            int tail = 0;

            while (tail < before.Length - first && tail < after.Length - first
                   && string.Equals(before[before.Length - 1 - tail], after[after.Length - 1 - tail], StringComparison.Ordinal))
            {
                tail++;
            }

            int removed = before.Length - first - tail;
            int added = after.Length - first - tail;

            StringBuilder diff = new StringBuilder();

            diff.AppendLine(removed == 0 && added == 0
                ? "No change — the new text is the old text."
                : $"lines {first + 1}..{first + Math.Max(removed, 1)} of {before.Length} changed:");

            for (int i = 0; i < removed; i++)
                diff.AppendLine("- " + before[first + i]);

            for (int i = 0; i < added; i++)
                diff.AppendLine("+ " + after[first + i]);

            return diff.ToString().TrimEnd();
        }

        #endregion

        #region Helpers

        private static int CountOccurrences(string content, string text)
        {
            int count = 0;
            int index = content.IndexOf(text, StringComparison.Ordinal);

            while (index >= 0)
            {
                count++;
                index = content.IndexOf(text, index + text.Length, StringComparison.Ordinal);
            }

            return count;
        }

        private static string ReplaceOnce(string content, string oldText, string newText)
        {
            int index = content.IndexOf(oldText, StringComparison.Ordinal);

            return content.Substring(0, index) + newText + content.Substring(index + oldText.Length);
        }

        internal static string[] SplitLines(string text) =>
            (text ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');

        private static string ReadText(string path)
        {
            string text = File.ReadAllText(path, Encoding.UTF8);

            return text.Replace("\r\n", "\n");
        }

        private static bool LooksBinary(string text)
        {
            int examined = Math.Min(text.Length, 8000);

            for (int i = 0; i < examined; i++)
            {
                if (text[i] == '\0')
                    return true;
            }

            return false;
        }

        private static string Trim(string text, int max) =>
            text.Length <= max ? text : text.Substring(0, max) + "…";

        /// <summary>Paths are reported relative to a root: shorter, and it hides nothing that matters.</summary>
        private static string Relative(string path)
        {
            foreach (string root in EngineTerminal.Roots())
            {
                if (path.StartsWith(root, StringComparison.Ordinal))
                {
                    string trimmed = path.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar);

                    return string.IsNullOrEmpty(trimmed) ? "." : trimmed;
                }
            }

            return path;
        }

        private static string ReadValue(Configuration config, string key)
        {
            if (config == null || string.IsNullOrWhiteSpace(key))
                return string.Empty;

            foreach (ConfigPair pair in config.Pairs)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value;
            }

            return string.Empty;
        }

        private static int ReadInt(Configuration config, string key, int fallback) =>
            int.TryParse(ReadValue(config, key), out int parsed) && parsed != 0 ? parsed : fallback;

        private static bool ReadBool(Configuration config, string key)
        {
            string raw = ReadValue(config, key);

            return string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase) || raw == "1";
        }

        #endregion
    }
}
