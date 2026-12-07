using System.Collections.Generic;

namespace ES.Central.Ui
{
    // ---------------------------------------------------------------- skills, as a page edits them

    /// <summary>One row in the skill list.</summary>
    public sealed record SkillRow(string Id, string Name, string Description,
                                  IReadOnlyList<string> Tags, int ScriptCount, int ReferenceCount,
                                  string Directory, bool Valid, string Error);

    /// <summary>
    /// A script that ships with a skill. A class with settable properties: the editor adds blank rows and
    /// fills them in, which a record's init-only properties would refuse.
    /// </summary>
    public class SkillScriptInfo
    {
        public string Name { get; set; } = string.Empty;

        /// <summary>Path relative to the skill directory.</summary>
        public string Path { get; set; } = string.Empty;

        /// <summary>Derived from the extension: sh, py, ps1, ...</summary>
        public string Language { get; set; } = string.Empty;

        public long Size { get; set; }

        /// <summary>Only populated when the caller asks for it.</summary>
        public string Content { get; set; } = string.Empty;

        /// <summary>Set to runnable on the host.</summary>
        public bool Executable { get; set; }
    }

    /// <summary>
    /// A skill, as the editor holds it. A class with settable properties rather than a record: the page edits
    /// fields in place and saves the whole thing, which is what the engine's UpdateSkill expects.
    /// </summary>
    public class SkillDetail
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;

        /// <summary>SKILL.md with the frontmatter removed.</summary>
        public string Body { get; set; } = string.Empty;

        /// <summary>Where it lives on the engine host.</summary>
        public string Directory { get; set; } = string.Empty;

        public List<string> Tags { get; set; } = new();
        public List<SkillScriptInfo> Scripts { get; set; } = new();

        /// <summary>Paths relative to the skill directory.</summary>
        public List<string> References { get; set; } = new();

        public bool Valid { get; set; } = true;

        /// <summary>Why it is not usable, when <see cref="Valid"/> is false.</summary>
        public string Error { get; set; } = string.Empty;

        public SkillDetail Clone() => new()
        {
            Id = Id, Name = Name, Description = Description, Body = Body, Directory = Directory,
            Tags = new List<string>(Tags), Scripts = new List<SkillScriptInfo>(Scripts),
            References = new List<string>(References), Valid = Valid, Error = Error
        };
    }

    /// <summary>A configured key, without its value — the API never returns one.</summary>
    public sealed record SkillKeyState(string Key, bool IsSet);

    /// <summary>What a skill's credential store holds, and where it lives.</summary>
    public sealed record SkillConfigView(IReadOnlyList<SkillKeyState> Keys, string Path, string Mode,
                                         string SearchEnvironment, string Error = null)
    {
        public bool Ok => string.IsNullOrEmpty(Error);
    }

    /// <summary>The outcome of a skill write. A refusal is a result, not an exception.</summary>
    public sealed record SkillOpResult(bool Ok, string Message, SkillDetail Skill = null);

    /// <summary>
    /// What importing a package WOULD do: the id, every file, the runnable ones, whether the id is
    /// already here, and which agents grant it (a replace rewrites what those agents follow).
    /// Nothing has been written when a page receives this.
    /// </summary>
    public sealed record SkillPackageView(string SkillId, IReadOnlyList<string> Files,
                                         IReadOnlyList<string> Scripts, bool Exists,
                                         IReadOnlyList<string> GrantedTo, long Bytes);
}
