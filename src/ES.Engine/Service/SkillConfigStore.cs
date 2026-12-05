using ES.Proto.Skills;
using Fe.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace ES.Engine.Service
{
    /// <summary>
    /// Per-skill configuration, including credentials: one file per skill, outside the
    /// engine's app data.
    ///
    ///   <secrets root>/<skill id>.env        KEY=value lines, mode 0600
    ///
    /// Why a file and not the engine's environment: the engine's environment is shared
    /// by every script, visible through `systemctl show`, and the unit file that sets it
    /// lives in a git repository. A credential there would be readable by any local
    /// user and versioned into the repo, and two skills needing different values of the
    /// same name could not coexist. A per-skill file with 0600 gives isolation by file
    /// permission instead.
    ///
    /// The engine hands a script the PATH (ES_SKILL_SECRETS), never the contents, so a
    /// value cannot reach the model or a session transcript — and a transcript is where
    /// it would otherwise be kept, since a run records everything the model is told.
    ///
    /// Values are never returned by this class's read paths or by the RPCs above it.
    /// There is deliberately no "get the value" method: the engine has no use for one,
    /// and any such method would eventually be called over an unauthenticated wire.
    /// </summary>
    internal class SkillConfigStore
    {
        #region Constants

        /// <summary>The variable a script reads to find its own configuration file.</summary>
        public const string SECRETS_ENVIRONMENT = "ES_SKILL_SECRETS";

        /// <summary>The variable a script reads to know which skill it is.</summary>
        public const string SKILL_ID_ENVIRONMENT = "ES_SKILL_ID";

        /// <summary>
        /// The id that addresses the BOX-WIDE configuration: &lt;secrets root&gt;/common.env, loaded
        /// into every skill's environment. It is not a skill, so it is spelled with a character no
        /// skill id may contain — a skill called "common" is still just a skill.
        /// </summary>
        public const string COMMON_ID = "*";

        /// <summary>Configuration key holding the secrets root, so a deployment can move it.</summary>
        public const string SECRETS_ROOT_CONFIGURATION = "SKILLSECRETS";

        private const string EXTENSION = ".env";
        private const string DEFAULT_ROOT_NAME = "skills";
        private const string SECRETS_ROOT_FOLDER = ".secrets";

        private const int MAX_KEYS = 64;
        private const int MAX_VALUE_LENGTH = 4096;

        // Keys become environment-variable-style names, so they must be ones a shell
        // and every key=value reader can carry.
        private static readonly Regex VALID_KEY =
            new Regex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.Compiled);

        // Bare when nothing needs quoting, so the file stays readable and sourceable.
        private static readonly Regex BARE_VALUE =
            new Regex(@"^[A-Za-z0-9._:/@+=-]*$", RegexOptions.Compiled);

        #endregion

        #region Members

        private readonly object _sync = new object();
        private readonly string _directory;

        #endregion

        #region Properties

        public string Directory
        {
            get { return _directory; }
        }

        #endregion

        #region Constructor

        public SkillConfigStore(string directory)
        {
            _directory = directory;

            try
            {
                if (!System.IO.Directory.Exists(_directory))
                    System.IO.Directory.CreateDirectory(_directory);

                RestrictToOwner(_directory);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to prepare the skill configuration directory [{_directory}]", exc);
            }
        }

        /// <summary>
        /// A store rooted at &lt;secrets root&gt;/skills, or ~/.secrets/skills by default.
        ///
        /// The root is configuration rather than a constant: a deployment may mount
        /// secrets somewhere else, and the same build then needs no code change.
        /// </summary>
        public static SkillConfigStore CreateDefault()
        {
            try
            {
                string root = ESEngineImpl.ConfigurationValue(SECRETS_ROOT_CONFIGURATION, null);

                if (string.IsNullOrWhiteSpace(root))
                {
                    string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

                    if (string.IsNullOrWhiteSpace(home))
                        home = Path.GetTempPath();

                    root = Path.Combine(home, SECRETS_ROOT_FOLDER);
                }

                return new SkillConfigStore(Path.Combine(root, DEFAULT_ROOT_NAME));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to resolve the skill configuration root", exc);

                return new SkillConfigStore(Path.Combine(Path.GetTempPath(), DEFAULT_ROOT_NAME));
            }
        }

        #endregion

        #region Paths

        /// <summary>
        /// The file for one skill. The id is validated first: it becomes a file name,
        /// and it arrives from a client.
        /// </summary>
        public string PathFor(string skillId)
        {
            if (skillId == COMMON_ID)
                return CommonPath;

            if (!SkillStore.IsValidId(skillId))
                throw new ArgumentException($"Not a usable skill id: [{skillId}]");

            return Path.Combine(_directory, skillId + EXTENSION);
        }

        /// <summary>
        /// The box-wide file, one level above the per-skill ones: &lt;secrets root&gt;/common.env.
        ///
        /// Not inside skills/ on purpose — a file named common.env there would be addressed as the
        /// configuration of a skill called "common", and the redaction pass reads the root anyway,
        /// so values in it are covered without a second rule.
        /// </summary>
        public string CommonPath
        {
            get
            {
                string parent = Path.GetDirectoryName(_directory.TrimEnd(Path.DirectorySeparatorChar, '/'));

                return Path.Combine(string.IsNullOrEmpty(parent) ? _directory : parent, "common" + EXTENSION);
            }
        }

        /// <summary>A skill id, or the box-wide marker.</summary>
        public static bool IsAddressable(string skillId) =>
            skillId == COMMON_ID || SkillStore.IsValidId(skillId);

        /// <summary>Whether this skill has a configuration file at all.</summary>
        public bool Exists(string skillId)
        {
            try
            {
                return File.Exists(PathFor(skillId));
            }
            catch (Exception)
            {
                return false;
            }
        }

        #endregion

        #region Queries

        /// <summary>
        /// Every key and value, for placing them in a CHILD PROCESS's environment.
        ///
        /// ⚠️ The one caller is the skill-script runner, and the boundary matters: a skill's script
        /// gets its own values (and the box-wide ones) as environment variables so a script written
        /// by someone else can use them without parsing the file. That child environment dies with
        /// the script. The ENGINE's own environment never carries a value, the terminal tool builds
        /// its child environment from an allow-list, and nothing returns these over the API.
        /// </summary>
        public Dictionary<string, string> Values(string skillId) => ReadLines(skillId);

        /// <summary>
        /// The keys this skill has set, sorted, with no values. This is what an operator
        /// needs: which knobs exist, and whether they are filled in.
        /// </summary>
        public List<SkillConfigKey> Keys(string skillId)
        {
            List<SkillConfigKey> keys = new List<SkillConfigKey>();

            foreach (KeyValuePair<string, string> pair in ReadLines(skillId))
                keys.Add(new SkillConfigKey() { Key = pair.Key, Isset = !string.IsNullOrEmpty(pair.Value) });

            keys.Sort((a, b) => string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase));

            return keys;
        }

        /// <summary>
        /// The file's permissions as an octal string, or what is wrong with it. Reported
        /// rather than silently fixed, because a world-readable secrets file is a finding
        /// an operator should see.
        /// </summary>
        public string FileMode(string skillId)
        {
            try
            {
                if (!File.Exists(PathFor(skillId)))
                    return "";

                string mode = ReadModeOctal(PathFor(skillId));

                if (string.IsNullOrEmpty(mode))
                    return "unknown";

                if (mode == "600")
                    return "0600";

                string padded = mode.Length == 3 ? "0" + mode : mode;

                return $"{padded} — readable or writable beyond the owner; set a key to tighten it";
            }
            catch (Exception exc)
            {
                return $"unreadable ({exc.Message})";
            }
        }

        /// <summary>
        /// The name of the variable the engine sets for a script. Part of the contract
        /// between the engine and a skill, so it is reported through the API rather than
        /// left for someone to discover by reading this class.
        /// </summary>
        public static string SecretsEnvironmentName()
        {
            return SECRETS_ENVIRONMENT;
        }

        #endregion

        #region Writes

        /// <summary>
        /// Set or replace one value. The value is never logged and never returned.
        /// </summary>
        public void Set(string skillId, string key, string value)
        {
            if (!IsAddressable(skillId))
                throw new ArgumentException($"Not a usable skill id: [{skillId}]");

            if (!IsValidKey(key))
                throw new ArgumentException(
                    $"Not a usable key: [{key}] — letters, digits and underscore, starting with a letter or underscore");

            string cleaned = NormalizeValue(value);

            lock (_sync)
            {
                string path = PathFor(skillId);

                List<string> lines = File.Exists(path)
                    ? File.ReadAllLines(path).ToList()
                    : new List<string>();

                if (CountKeys(lines) >= MAX_KEYS && !lines.Any(l => KeyOf(l) == key))
                    throw new ArgumentException($"This skill already has {MAX_KEYS} keys; remove one first");

                int replaced = 0;

                for (int i = 0; i < lines.Count; i++)
                {
                    if (string.Equals(KeyOf(lines[i]), key, StringComparison.Ordinal))
                    {
                        lines[i] = Render(key, cleaned);
                        replaced++;
                    }
                }

                if (replaced == 0)
                    lines.Add(Render(key, cleaned));

                WriteAtomically(path, lines);

                // The key is worth logging; the value never is.
                Logging.Info($"Set skill configuration [{key}] for [{skillId}]");
            }
        }

        /// <summary>
        /// Remove one key. Returns false when the key was not there, so a caller can say
        /// so rather than reporting a delete that did nothing.
        /// </summary>
        public bool Delete(string skillId, string key)
        {
            if (!IsAddressable(skillId))
                throw new ArgumentException($"Not a usable skill id: [{skillId}]");

            if (!IsValidKey(key))
                throw new ArgumentException($"Not a usable key: [{key}]");

            lock (_sync)
            {
                string path = PathFor(skillId);

                if (!File.Exists(path))
                    return false;

                List<string> lines = File.ReadAllLines(path).ToList();
                int before = lines.Count;

                lines = lines.Where(l => !string.Equals(KeyOf(l), key, StringComparison.Ordinal)).ToList();

                if (lines.Count == before)
                    return false;

                WriteAtomically(path, lines.ToList());

                Logging.Info($"Removed skill configuration [{key}] from [{skillId}]");

                return true;
            }
        }

        /// <summary>
        /// Remove a skill's configuration file, used when the skill itself is deleted.
        /// Returns false when there was nothing to remove.
        /// </summary>
        public bool DeleteFile(string skillId)
        {
            if (!SkillStore.IsValidId(skillId))
                throw new ArgumentException($"Not a usable skill id: [{skillId}]");

            lock (_sync)
            {
                try
                {
                    string path = PathFor(skillId);

                    if (!File.Exists(path))
                        return false;

                    File.Delete(path);

                    Logging.Info($"Removed the configuration file for deleted skill [{skillId}]");

                    return true;
                }
                catch (Exception exc)
                {
                    Logging.Error($"Failed to remove the configuration file for [{skillId}]", exc);

                    return false;
                }
            }
        }

        #endregion

        #region Helpers

        /// <summary>
        /// Read the file's keys and values. Values stay inside this class; only Keys()
        /// and the file itself expose them, and Keys() drops the value.
        /// </summary>
        private Dictionary<string, string> ReadLines(string skillId)
        {
            Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.Ordinal);

            if (!IsAddressable(skillId))
                return values;

            lock (_sync)
            {
                try
                {
                    string path = PathFor(skillId);

                    if (!File.Exists(path))
                        return values;

                    foreach ( string line in File.ReadAllLines(path) )
                    {
                        string key = KeyOf(line);

                        if (key != null)
                            values[key] = ValueOf(line);
                    }
                }
                catch (Exception exc)
                {
                    Logging.Error($"Failed to read the skill configuration for [{skillId}]", exc);
                }
            }

            return values;
        }

        /// <summary>The key on a KEY=value line, or null for a comment, a blank, or junk.</summary>
        private static string KeyOf(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return null;

            string trimmed = line.TrimStart();

            if (trimmed.StartsWith("#") || trimmed.StartsWith(";"))
                return null;

            if (trimmed.StartsWith("export "))
                trimmed = trimmed.Substring("export ".Length).TrimStart();

            int equals = trimmed.IndexOf('=');

            if (equals <= 0)
                return null;

            string key = trimmed.Substring(0, equals).Trim();

            return IsValidKey(key) ? key : null;
        }

        private static string ValueOf(string line)
        {
            string trimmed = line.TrimStart();

            if (trimmed.StartsWith("export "))
                trimmed = trimmed.Substring("export ".Length).TrimStart();

            int equals = trimmed.IndexOf('=');

            if (equals < 0)
                return "";

            string value = trimmed.Substring(equals + 1).Trim();

            if (value.Length >= 2 && ((value.StartsWith("\"") && value.EndsWith("\""))
                                   || (value.StartsWith("'") && value.EndsWith("'"))))
                value = value.Substring(1, value.Length - 2);

            return value;
        }

        private static int CountKeys(IEnumerable<string> lines)
        {
            return lines.Count(l => KeyOf(l) != null);
        }

        public static bool IsValidKey(string key)
        {
            return !string.IsNullOrEmpty(key) && VALID_KEY.IsMatch(key);
        }

        /// <summary>
        /// A value must be one line: a newline would let a value write further keys into
        /// the file, which turns "set a password" into "set any configuration you like".
        /// </summary>
        private static string NormalizeValue(string value)
        {
            string cleaned = value ?? "";

            if (cleaned.Contains("\n") || cleaned.Contains("\r"))
                throw new ArgumentException("A configuration value cannot contain a line break");

            if (cleaned.Length > MAX_VALUE_LENGTH)
                throw new ArgumentException($"A configuration value cannot exceed {MAX_VALUE_LENGTH} characters");

            // Trailing whitespace is invisible and breaks nothing, but leading
            // whitespace in a password is real and must survive.
            return cleaned.TrimEnd();
        }

        private static string Render(string key, string value)
        {
            if (BARE_VALUE.IsMatch(value))
                return $"{key}={value}";

            string escaped = value.Replace("\\", "\\\\").Replace("\"", "\\\"");

            return $"{key}=\"{escaped}\"";
        }

        /// <summary>
        /// Write through a temporary file in the same directory, so an interrupted write
        /// leaves the old file intact rather than a half-written one.
        /// </summary>
        private static void WriteAtomically(string path, List<string> lines)
        {
            string temporary = path + ".tmp";
            StringBuilder content = new StringBuilder();

            foreach (string line in lines)
                content.AppendLine(line);

            File.WriteAllText(temporary, content.ToString());
            RestrictToOwner(temporary);

            // File.Move(…, overwrite) and File.Replace are the two-argument-only world of
            // netstandard2.0, so: replace when there is something to replace, otherwise
            // move. File.Replace is a rename, so a reader never sees a partial file.
            if (File.Exists(path))
                File.Replace(temporary, path, null);
            else
                File.Move(temporary, path);

            RestrictToOwner(path);
        }

        /// <summary>
        /// Owner-only. A secrets file that anyone can read is the failure this whole
        /// design exists to avoid, so the mode is set explicitly after every write
        /// rather than inherited from a umask.
        /// </summary>
        internal static void RestrictToOwner(string path)
        {
            try
            {
                if (IsWindows())
                    return;

                bool directory = System.IO.Directory.Exists(path);

                if (!directory && !File.Exists(path))
                    return;

                if (chmod(path, directory ? MODE_DIRECTORY : MODE_FILE) != 0)
                    Logging.Warn($"chmod failed on [{path}] (errno {Marshal.GetLastWin32Error()})");
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to restrict permissions on [{path}]", exc);
            }
        }

        /// <summary>
        /// The file's mode as octal digits, or null. This needs `stat` because
        /// ES.Engine targets netstandard2.0, where File.GetUnixFileMode does not exist
        /// even though the service host is net8.0. It is only used for an operator-facing
        /// report, so a failure here is reported as unknown rather than raised.
        /// </summary>
        internal static string ReadModeOctal(string path)
        {
            if (IsWindows())
                return null;

            try
            {
                ProcessStartInfo start = new ProcessStartInfo()
                {
                    FileName = "stat",
                    Arguments = "-c %a \"" + path.Replace("\"", "") + "\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };

                using (Process process = new Process() { StartInfo = start })
                {
                    process.Start();

                    string mode = process.StandardOutput.ReadToEnd().Trim();

                    if (!process.WaitForExit(3000))
                    {
                        try { process.Kill(); } catch (Exception) { }

                        return null;
                    }

                    if (process.ExitCode != 0 || mode.Length == 0)
                        return null;

                    return mode;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool IsWindows()
        {
            return RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        }

        // 0600 for the file, 0700 for the directory that holds it.
        private const uint MODE_FILE = 0x180;
        private const uint MODE_DIRECTORY = 0x1C0;

        [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern int chmod(string pathname, uint mode);

        #endregion
    }
}