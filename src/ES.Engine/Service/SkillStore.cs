using ES.Proto.Skills;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ES.Engine.Service
{
    /// <summary>
    /// The skills an engine carries.
    ///
    /// One directory per skill under &lt;LocalAppData&gt;/skills/:
    ///
    ///   skills/&lt;id&gt;/SKILL.md       frontmatter (name, description, tags) + the procedure
    ///   skills/&lt;id&gt;/scripts/        shipped scripts, run on request
    ///   skills/&lt;id&gt;/references/     further reading
    ///
    /// The layout matches the harness skills the business already writes, so a
    /// skill can be shipped into an engine image by copying a directory in — no
    /// conversion step, which is the whole point of choosing it.
    ///
    /// Skills are per engine and engines are internal tooling: only the business
    /// writes them and only the business talks to an engine. Content is trusted.
    /// The paths are not, though — a skill id arrives from a client and becomes a
    /// directory name, so ids and script names are validated before use.
    /// </summary>
    internal class SkillStore
    {
        #region Constants

        public const string SKILL_DIRECTORY_NAME = "skills";
        public const string SKILL_FILE_NAME = "SKILL.md";
        public const string SCRIPTS_DIRECTORY_NAME = "scripts";
        public const string REFERENCES_DIRECTORY_NAME = "references";

        /// <summary>
        /// Extensions treated as runnable. The host's executable bit is not used:
        /// a skill directory is copied into an image by a build, which does not
        /// preserve modes, so the engine runs a script by invoking an interpreter.
        /// </summary>
        private static readonly Dictionary<string, string> RUNNABLE_EXTENSIONS =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { ".sh", "sh" },
                { ".bash", "bash" },
                { ".py", "py" },
                { ".ps1", "ps1" },
                { ".bat", "bat" },
                { ".cmd", "cmd" },
                { ".js", "js" },
            };

        // A skill id becomes a directory name. Leading character must be
        // alphanumeric so ".", ".." and any path separator are impossible.
        private static readonly Regex VALID_ID =
            new Regex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.Compiled);

        // A script name becomes a file name inside the skill's scripts/ folder.
        private static readonly Regex VALID_SCRIPT_NAME =
            new Regex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.Compiled);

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

        public SkillStore(string directory)
        {
            _directory = directory;

            try
            {
                if (!System.IO.Directory.Exists(_directory))
                    System.IO.Directory.CreateDirectory(_directory);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to create the skill directory [{_directory}]", exc);
            }
        }

        /// <summary>
        /// A store rooted at LocalAppData/skills, next to agents.json.
        /// </summary>
        public static SkillStore CreateDefault()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                return new SkillStore(Path.Combine(fs.LocalAppData, SKILL_DIRECTORY_NAME));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to resolve the local app data folder for skills", exc);

                return new SkillStore(Path.Combine(Path.GetTempPath(), SKILL_DIRECTORY_NAME));
            }
        }

        #endregion

        #region Queries

        /// <summary>
        /// Every skill on the engine, by id. A directory holding something but no
        /// SKILL.md is reported as invalid rather than hidden, because a skill
        /// dropped into an image that silently does not load is worse than an
        /// error message.
        /// </summary>
        public List<SkillSummary> List()
        {
            List<SkillSummary> summaries = new List<SkillSummary>();

            try
            {
                if (!System.IO.Directory.Exists(_directory))
                    return summaries;

                foreach (string dir in System.IO.Directory.GetDirectories(_directory).OrderBy(d => d))
                {
                    string id = Path.GetFileName(dir);

                    if (!IsValidId(id))
                    {
                        Logging.Warn($"Ignoring skill directory with an unusable name [{id}]");

                        continue;
                    }

                    try
                    {
                        summaries.Add(Summarize(id, dir));
                    }
                    catch (Exception exc)
                    {
                        Logging.Warn($"Failed to read skill [{id}]", exc);

                        summaries.Add(new SkillSummary()
                        {
                            Id = id,
                            Name = id,
                            Directory = dir,
                            Valid = false,
                            Error = exc.Message,
                        });
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to list skills", exc);
            }

            return summaries;
        }

        /// <summary>
        /// One skill, with its inventory. Script bodies come back only when
        /// includeContent is set — a library of skills should not drag every
        /// script through the wire to draw a list.
        /// </summary>
        public Skill Get(string skillId, bool includeContent)
        {
            if (!IsValidId(skillId))
                return null;

            try
            {
                string dir = PathFor(skillId);

                if (!System.IO.Directory.Exists(dir))
                    return null;

                return Read(skillId, dir, includeContent);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to read skill [{skillId}]", exc);

                return null;
            }
        }

        /// <summary>
        /// Just what the agent loop needs to advertise a skill: id, name,
        /// description.
        /// </summary>
        public List<SkillSummary> Library()
        {
            return List().Where(s => s.Valid).ToList();
        }

        /// <summary>
        /// The body of a skill, or null. Used when an agent pins a skill or the
        /// model asks to load one.
        /// </summary>
        public string Body(string skillId)
        {
            Skill skill = Get(skillId, false);

            return skill == null ? null : skill.Body;
        }

        #endregion

        #region Writes

        /// <summary>
        /// Create or replace a skill.
        ///
        /// Scripts supplied WITH content are written; scripts not mentioned are
        /// left alone, so a partial edit cannot silently delete a shipped script.
        /// </summary>
        public Skill Save(Skill skill)
        {
            if (skill == null)
                throw new ArgumentNullException(nameof(skill));

            if (!IsValidId(skill.Id))
                throw new ArgumentException($"A skill needs an id: letters, digits, dot, dash or underscore, starting with a letter or digit (got [{skill.Id}])");

            lock (_sync)
            {
                string dir = PathFor(skill.Id);

                if (!System.IO.Directory.Exists(dir))
                    System.IO.Directory.CreateDirectory(dir);

                string name = SingleLine(skill.Name);
                string description = SingleLine(skill.Description);

                if (string.IsNullOrWhiteSpace(name))
                    name = skill.Id;

                System.IO.File.WriteAllText(Path.Combine(dir, SKILL_FILE_NAME), BuildSkillFile(name, description, skill.Tags, skill.Body));

                foreach (SkillScript script in skill.Scripts)
                {
                    // A row with neither name nor content is an unfinished form, not
                    // a file: ignore it. Content sent WITHOUT a name is a mistake,
                    // and discarding it silently would lose what someone wrote.
                    if (string.IsNullOrWhiteSpace(script.Name))
                    {
                        if (!string.IsNullOrEmpty(script.Content))
                            throw new ArgumentException("A script needs a name: content was supplied for a script with no name");

                        continue;
                    }

                    if (!IsValidScriptName(script.Name))
                        throw new ArgumentException($"Invalid script name [{script.Name}]: letters, digits, dot, dash or underscore only");

                    // A script listed without content is metadata, not a write.
                    if (script.Content == null)
                        continue;

                    string scriptDir = Path.Combine(dir, SCRIPTS_DIRECTORY_NAME);

                    if (!System.IO.Directory.Exists(scriptDir))
                        System.IO.Directory.CreateDirectory(scriptDir);

                    AtomicFile.Write(Path.Combine(scriptDir, script.Name), script.Content);
                }

                Logging.Info($"Saved skill [{skill.Id}] to [{dir}]");

                return Read(skill.Id, dir, false);
            }
        }

        /// <summary>
        /// Remove a skill and everything with it.
        /// </summary>
        public bool Delete(string skillId)
        {
            if (!IsValidId(skillId))
                return false;

            try
            {
                lock (_sync)
                {
                    string dir = PathFor(skillId);

                    if (!System.IO.Directory.Exists(dir))
                        return false;

                    System.IO.Directory.Delete(dir, true);

                    Logging.Info($"Deleted skill [{skillId}] from [{dir}]");

                    return true;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to delete skill [{skillId}]", exc);

                return false;
            }
        }

        #endregion

        #region Validation

        /// <summary>True when the id is safe to use as a directory name.</summary>
        public static bool IsValidId(string skillId)
        {
            return !string.IsNullOrEmpty(skillId) && VALID_ID.IsMatch(skillId);
        }

        /// <summary>True when the name is safe to use as a file name in scripts/.</summary>
        public static bool IsValidScriptName(string name)
        {
            return !string.IsNullOrEmpty(name) && VALID_SCRIPT_NAME.IsMatch(name);
        }

        #endregion

        #region Helpers

        private string PathFor(string skillId)
        {
            return Path.Combine(_directory, skillId);
        }

        private static SkillSummary Summarize(string id, string dir)
        {
            string skillFile = Path.Combine(dir, SKILL_FILE_NAME);

            if (!System.IO.File.Exists(skillFile))
            {
                return new SkillSummary()
                {
                    Id = id,
                    Name = id,
                    Directory = dir,
                    Valid = false,
                    Error = $"No {SKILL_FILE_NAME} in the skill directory",
                };
            }

            Skill skill = Read(id, dir, false);

            return new SkillSummary()
            {
                Id = skill.Id,
                Name = skill.Name,
                Description = skill.Description,
                Directory = dir,
                Valid = skill.Valid,
                Error = skill.Error,
                Scriptcount = skill.Scripts.Count,
                Referencecount = skill.References.Count,
                Tags = { skill.Tags },
            };
        }

        private static Skill Read(string id, string dir, bool includeContent)
        {
            Skill skill = new Skill()
            {
                Id = id,
                Name = id,
                Directory = dir,
            };

            string skillFile = Path.Combine(dir, SKILL_FILE_NAME);

            if (System.IO.File.Exists(skillFile))
            {
                string raw = System.IO.File.ReadAllText(skillFile);

                string name, description, body;
                List<string> tags;

                ParseSkillFile(raw, out name, out description, out tags, out body);

                skill.Name = string.IsNullOrWhiteSpace(name) ? id : name;
                skill.Description = description ?? "";
                skill.Body = body ?? "";
                skill.Tags.AddRange(tags);

                skill.Valid = true;
            }
            else
            {
                skill.Valid = false;
                skill.Error = $"No {SKILL_FILE_NAME} in the skill directory";
            }

            foreach (SkillScript script in ReadScripts(dir, includeContent))
                skill.Scripts.Add(script);

            foreach (string reference in ReadReferences(dir))
                skill.References.Add(reference);

            return skill;
        }

        private static IEnumerable<SkillScript> ReadScripts(string dir, bool includeContent)
        {
            List<SkillScript> scripts = new List<SkillScript>();

            string scriptDir = Path.Combine(dir, SCRIPTS_DIRECTORY_NAME);

            if (!System.IO.Directory.Exists(scriptDir))
                return scripts;

            foreach (string file in System.IO.Directory.GetFiles(scriptDir).OrderBy(f => f))
            {
                try
                {
                    FileInfo info = new FileInfo(file);
                    string extension = Path.GetExtension(file);

                    string language;
                    bool runnable = RUNNABLE_EXTENSIONS.TryGetValue(extension ?? "", out language);

                    scripts.Add(new SkillScript()
                    {
                        Name = Path.GetFileName(file),
                        Path = SCRIPTS_DIRECTORY_NAME + "/" + Path.GetFileName(file),
                        Language = runnable ? language : extension.TrimStart('.'),
                        Size = info.Length,
                        Executable = runnable,
                        Content = includeContent ? System.IO.File.ReadAllText(file) : "",
                    });
                }
                catch (Exception exc)
                {
                    Logging.Warn($"Failed to read script [{file}]", exc);
                }
            }

            return scripts;
        }

        private static IEnumerable<string> ReadReferences(string dir)
        {
            string referenceDir = Path.Combine(dir, REFERENCES_DIRECTORY_NAME);

            if (!System.IO.Directory.Exists(referenceDir))
                return new string[0];

            return System.IO.Directory
                .GetFiles(referenceDir, "*", SearchOption.AllDirectories)
                .OrderBy(f => f)
                .Select(f => f.Substring(dir.Length + 1).Replace('\\', '/'))
                .ToList();
        }

        /// <summary>
        /// Split a SKILL.md into its frontmatter and its body. Absent frontmatter
        /// is not an error: the whole file becomes the body and the id is the name.
        /// </summary>
        private static void ParseSkillFile(string raw, out string name, out string description, out List<string> tags, out string body)
        {
            name = null;
            description = null;
            tags = new List<string>();
            body = raw;

            if (string.IsNullOrEmpty(raw))
                return;

            string text = raw.Replace("\r\n", "\n").Replace("\r", "\n");

            if (!text.StartsWith("---\n", StringComparison.Ordinal) && !text.StartsWith("---\r", StringComparison.Ordinal))
                return;

            int end = text.IndexOf("\n---", 4, StringComparison.Ordinal);

            if (end < 0)
                return;

            string front = text.Substring(4, end - 4);
            int bodyStart = text.IndexOf('\n', end + 1);

            body = bodyStart < 0 ? "" : text.Substring(bodyStart + 1).TrimStart('\n');

            foreach (string line in front.Split('\n'))
            {
                int colon = line.IndexOf(':');

                if (colon <= 0)
                    continue;

                string key = line.Substring(0, colon).Trim().ToLowerInvariant();
                string value = Unquote(line.Substring(colon + 1).Trim());

                switch (key)
                {
                    case "name":
                        name = value;
                        break;

                    case "description":
                        description = value;
                        break;

                    case "tags":
                        tags = value
                            .Trim('[', ']')
                            .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(t => t.Trim().Trim('"', '\''))
                            .Where(t => t.Length > 0)
                            .ToList();
                        break;
                }
            }
        }

        private static string BuildSkillFile(string name, string description, IEnumerable<string> tags, string body)
        {
            StringBuilder sb = new StringBuilder();

            sb.AppendLine("---");
            sb.AppendLine($"name: {SingleLine(name)}");

            if (!string.IsNullOrWhiteSpace(description))
                sb.AppendLine($"description: {SingleLine(description)}");

            List<string> tagList = (tags ?? Enumerable.Empty<string>())
                .Select(SingleLine)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();

            if (tagList.Count > 0)
                sb.AppendLine($"tags: {string.Join(", ", tagList)}");

            sb.AppendLine("---");
            sb.AppendLine();

            if (!string.IsNullOrWhiteSpace(body))
                sb.AppendLine(body.Replace("\r\n", "\n").TrimEnd());

            return sb.ToString();
        }

        /// <summary>Frontmatter values must stay on one line.</summary>
        private static string SingleLine(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "";

            return value.Replace("\r", " ").Replace("\n", " ").Trim();
        }

        private static string Unquote(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length < 2)
                return value;

            char first = value[0];

            if ((first == '"' || first == '\'') && value[value.Length - 1] == first)
                return value.Substring(1, value.Length - 2);

            return value;
        }

        #endregion
    }
}
