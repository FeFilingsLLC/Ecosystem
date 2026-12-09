using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using ES.Engine.Service;

namespace ES.Engine.Package
{
    /// <summary>A package that cannot be trusted enough to write. The message is shown to a person.</summary>
    internal sealed class SkillPackageException : Exception
    {
        public SkillPackageException(string message) : base(message) { }
    }

    internal sealed class SkillPackageEntry
    {
        public string Path { get; set; }   // relative to the skill directory, '/'-separated
        public byte[] Bytes { get; set; }
    }

    /// <summary>A package, parsed and validated, but not yet written anywhere.</summary>
    internal sealed class SkillPackageContents
    {
        public string Id { get; set; }

        public List<SkillPackageEntry> Files { get; set; } = new List<SkillPackageEntry>();

        public long Bytes { get; set; }

        /// <summary>The runnable files, which the review shows before anything is written.</summary>
        public List<string> Scripts
        {
            get
            {
                List<string> scripts = new List<string>();

                foreach (SkillPackageEntry entry in Files)
                    if (entry.Path.StartsWith("scripts/", StringComparison.OrdinalIgnoreCase))
                        scripts.Add(entry.Path);

                return scripts;
            }
        }
    }

    internal sealed class SkillPackageImportResult
    {
        public string Id { get; set; }
        public List<string> Files { get; set; } = new List<string>();
        public bool Replaced { get; set; }
        public string TrashPath { get; set; }
    }

    /// <summary>
    /// A skill, packaged for carrying to another engine.
    ///
    /// ⚠️ The package is a ZIP OF THE SKILL DIRECTORY: one root folder named after the id, holding
    /// SKILL.md, scripts/ and references/. No manifest — the owner's shape (2026-12-07) is that the
    /// deliberate acts are the export and the import, and the person on each side is the trust
    /// boundary. A manifest can be added later as a file inside the same zip.
    ///
    /// ⚠️ Everything here is validated BEFORE anything is written. A zip is untrusted input: it can
    /// carry an absolute path, a `..` segment, a second root, a script name that is really a path, or
    /// a hundred megabytes of expansion. Each of those is refused with a message a person can act on,
    /// never cleaned up and quietly accepted.
    ///
    /// ⚠️ An import grants nothing. A skill lands in the library and is available to NO agent until
    /// an agent's own SkillIds names it — that list is a permission, not a label.
    /// </summary>
    internal static class SkillPackage
    {
        #region Constants

        /// <summary>Comfortably under gRPC's 32 MB message cap, and far above any real skill (92 KB).</summary>
        public const long MAX_PACKAGE_BYTES = 16 * 1024 * 1024;

        public const int MAX_FILES = 200;

        /// <summary>The trash lives BESIDE skills/, so that directory stays exactly the set that runs.</summary>
        public const string TRASH_DIRECTORY_NAME = "skills-trash";

        private const string SKILL_FILE = "SKILL.md";
        private const string SCRIPTS = "scripts/";
        private const string REFERENCES = "references/";

        #endregion

        #region Export

        /// <summary>
        /// Zip one skill's directory. Returns the bytes; throws <see cref="SkillPackageException"/>
        /// when the skill is not there or is larger than a package may be.
        /// </summary>
        public static byte[] Export(string skillDirectory, string skillId)
        {
            if (!SkillStore.IsValidId(skillId))
                throw new SkillPackageException($"'{skillId}' is not a valid skill id.");

            string source = Path.Combine(skillDirectory, skillId);

            if (!Directory.Exists(source))
                throw new SkillPackageException($"There is no skill '{skillId}' on this engine.");

            string skillFile = Path.Combine(source, SKILL_FILE);

            if (!File.Exists(skillFile))
                throw new SkillPackageException($"'{skillId}' has no {SKILL_FILE}, so it is not a skill to export.");

            // The inventory first, so an oversized package is refused before a byte is compressed.
            List<KeyValuePair<string, string>> inventory = new List<KeyValuePair<string, string>>();
            long total = 0;

            foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
            {
                string relative = ToRelative(source, file);

                if (!IsPackagable(relative, out string why))
                    throw new SkillPackageException($"{skillId}/{relative} cannot travel: {why}");

                long size = new FileInfo(file).Length;

                total += size;

                if (total > MAX_PACKAGE_BYTES)
                    throw new SkillPackageException(
                        $"'{skillId}' is larger than the {MAX_PACKAGE_BYTES / (1024 * 1024)} MB a package may hold.");

                if (inventory.Count >= MAX_FILES)
                    throw new SkillPackageException($"'{skillId}' has more than {MAX_FILES} files.");

                inventory.Add(new KeyValuePair<string, string>(relative, file));
            }

            using (MemoryStream buffer = new MemoryStream())
            {
                using (ZipArchive zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
                {
                    foreach (KeyValuePair<string, string> entry in inventory)
                    {
                        ZipArchiveEntry archived = zip.CreateEntry(skillId + "/" + entry.Key, CompressionLevel.Optimal);

                        using (Stream target = archived.Open())
                        using (FileStream origin = File.OpenRead(entry.Value))
                            origin.CopyTo(target);
                    }
                }

                return buffer.ToArray();
            }
        }

        #endregion

        #region Read

        /// <summary>
        /// Parse and validate a package. Nothing is written; the result is what an import WOULD do.
        /// </summary>
        public static SkillPackageContents Read(byte[] package)
        {
            if (package == null || package.Length == 0)
                throw new SkillPackageException("The file is empty.");

            if (package.Length > MAX_PACKAGE_BYTES)
                throw new SkillPackageException(
                    $"The file is {package.Length / (1024 * 1024)} MB; a package may be at most {MAX_PACKAGE_BYTES / (1024 * 1024)} MB.");

            SkillPackageContents contents = new SkillPackageContents();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using (MemoryStream buffer = new MemoryStream(package))
            using (ZipArchive zip = new ZipArchive(buffer, ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    string name = (entry.FullName ?? string.Empty).Replace('\\', '/');

                    // Directory entries carry no content and no meaning here.
                    if (name.EndsWith("/", StringComparison.Ordinal))
                        continue;

                    string[] segments = name.Split('/');

                    if (segments.Length < 2)
                        throw new SkillPackageException(
                            $"'{name}' sits outside a skill folder — a package holds one folder named after the skill.");

                    if (contents.Id == null)
                        contents.Id = segments[0];

                    if (!string.Equals(segments[0], contents.Id, StringComparison.Ordinal))
                        throw new SkillPackageException(
                            $"The package has two top-level folders ('{contents.Id}' and '{segments[0]}'); it must hold one skill.");

                    for (int i = 0; i < segments.Length; i++)
                    {
                        string segment = segments[i];

                        if (segment.Length == 0)
                            throw new SkillPackageException($"'{name}' has an empty path segment.");

                        if (segment == "." || segment == "..")
                            throw new SkillPackageException($"'{name}' tries to climb out of the skill folder.");

                        if (segment.IndexOf(':') >= 0)
                            throw new SkillPackageException($"'{name}' contains a drive or stream separator.");
                    }

                    string relative = string.Join("/", segments.Skip(1).ToArray());

                    if (!IsPackagable(relative, out string why))
                        throw new SkillPackageException($"{name} cannot be imported: {why}");

                    if (!seen.Add(relative))
                        throw new SkillPackageException($"The package lists '{relative}' twice.");

                    if (contents.Files.Count >= MAX_FILES)
                        throw new SkillPackageException($"The package holds more than {MAX_FILES} files.");

                    contents.Bytes += entry.Length;

                    if (contents.Bytes > MAX_PACKAGE_BYTES)
                        throw new SkillPackageException(
                            $"The package expands beyond {MAX_PACKAGE_BYTES / (1024 * 1024)} MB.");

                    using (Stream origin = entry.Open())
                    using (MemoryStream target = new MemoryStream())
                    {
                        origin.CopyTo(target);

                        contents.Files.Add(new SkillPackageEntry() { Path = relative, Bytes = target.ToArray() });
                    }
                }
            }

            if (contents.Id == null)
                throw new SkillPackageException("The package is empty.");

            if (!SkillStore.IsValidId(contents.Id))
                throw new SkillPackageException(
                    $"'{contents.Id}' is not a usable skill id: letters, digits, dot, dash or underscore, starting with a letter or digit.");

            if (!contents.Files.Any(f => string.Equals(f.Path, SKILL_FILE, StringComparison.OrdinalIgnoreCase)))
                throw new SkillPackageException($"The package has no {SKILL_FILE}, so it is not a skill.");

            return contents;
        }

        #endregion

        #region Import

        /// <summary>
        /// Write a parsed package into the skill library.
        ///
        /// <paramref name="grantedTo"/> is the agents that already grant this id — when it is not
        /// empty the caller must have passed the id as <paramref name="confirm"/>, because replacing
        /// a skill those agents use silently rewrites instructions they are following.
        /// </summary>
        public static SkillPackageImportResult Import(SkillPackageContents contents,
                                                      string skillsDirectory,
                                                      string onConflict,
                                                      string confirm,
                                                      IReadOnlyList<string> grantedTo)
        {
            if (contents == null)
                throw new SkillPackageException("Nothing to import.");

            lock (typeof(SkillPackage))
            {
                string id = contents.Id;
                string target = Path.Combine(skillsDirectory, id);
                SkillPackageImportResult result = new SkillPackageImportResult() { Id = id };

                bool exists = Directory.Exists(target);

                if (exists)
                {
                    string conflict = (onConflict ?? "refuse").Trim().ToLowerInvariant();

                    if (conflict == "rename")
                    {
                        id = NextFreeId(skillsDirectory, id);
                        target = Path.Combine(skillsDirectory, id);
                        result.Id = id;
                    }
                    else if (conflict == "replace")
                    {
                        if (grantedTo != null && grantedTo.Count > 0 &&
                            !string.Equals((confirm ?? string.Empty).Trim(), contents.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new SkillPackageException(
                                $"'{contents.Id}' is granted to {string.Join(", ", grantedTo.ToArray())}. " +
                                $"Type the skill id to confirm replacing it.");
                        }

                        result.TrashPath = MoveToTrash(skillsDirectory, contents.Id);
                        result.Replaced = true;
                    }
                    else
                    {
                        throw new SkillPackageException(
                            $"A skill named '{contents.Id}' already exists on this engine.");
                    }
                }

                // Written into a staging folder inside the library and moved into place, so a failure
                // half-way cannot leave a skill directory that is missing its scripts.
                string staging = Path.Combine(skillsDirectory, ".import-" + Guid.NewGuid().ToString("N").Substring(0, 12));

                try
                {
                    Directory.CreateDirectory(staging);

                    foreach (SkillPackageEntry entry in contents.Files)
                    {
                        string destination = Path.Combine(staging, entry.Path.Replace('/', Path.DirectorySeparatorChar));
                        string parent = Path.GetDirectoryName(destination);

                        if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                            Directory.CreateDirectory(parent);

                        File.WriteAllBytes(destination, entry.Bytes);

                        result.Files.Add(entry.Path);
                    }

                    if (Directory.Exists(target))
                        Directory.Delete(target, true);

                    Directory.Move(staging, target);
                }
                catch
                {
                    try
                    {
                        if (Directory.Exists(staging))
                            Directory.Delete(staging, true);
                    }
                    catch
                    {
                        // A leftover staging folder is untidy, not dangerous: it cannot be loaded
                        // because its name fails IsValidId, and List() ignores it by name.
                    }

                    throw;
                }

                return result;
            }
        }

        /// <summary>Where a replaced skill goes: a sibling of the library, so skills/ is what runs.</summary>
        public static string TrashDirectoryFor(string skillsDirectory)
        {
            string parent = Path.GetDirectoryName(skillsDirectory.TrimEnd(Path.DirectorySeparatorChar));

            return Path.Combine(string.IsNullOrEmpty(parent) ? skillsDirectory : parent, TRASH_DIRECTORY_NAME);
        }

        #endregion

        #region Rules

        /// <summary>
        /// Is this path something a skill directory may hold? Anything else is refused rather than
        /// dropped: a package that quietly loses a file is worse than one that will not import.
        /// </summary>
        private static bool IsPackagable(string relative, out string why)
        {
            why = string.Empty;

            if (string.IsNullOrWhiteSpace(relative))
            {
                why = "the path is empty.";

                return false;
            }

            if (relative.StartsWith("/", StringComparison.Ordinal))
            {
                why = "it is an absolute path.";

                return false;
            }

            if (string.Equals(relative, SKILL_FILE, StringComparison.OrdinalIgnoreCase))
                return true;

            if (relative.StartsWith(SCRIPTS, StringComparison.OrdinalIgnoreCase))
            {
                string name = relative.Substring(SCRIPTS.Length);

                if (name.IndexOf('/') >= 0)
                {
                    why = "a script must sit directly in scripts/, not in a sub-folder of it.";

                    return false;
                }

                if (!SkillStore.IsValidScriptName(name))
                {
                    why = $"'{name}' is not a usable file name.";

                    return false;
                }

                return true;
            }

            if (relative.StartsWith(REFERENCES, StringComparison.OrdinalIgnoreCase))
            {
                if (relative.Length <= REFERENCES.Length)
                {
                    why = "a reference needs a name.";

                    return false;
                }

                return true;
            }

            why = $"a skill may only hold {SKILL_FILE}, scripts/<name> and references/<path>.";

            return false;
        }

        private static string ToRelative(string root, string file)
        {
            string trimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (!file.StartsWith(trimmed, StringComparison.Ordinal))
                return Path.GetFileName(file);

            string relative = file.Substring(trimmed.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            return relative.Replace(Path.DirectorySeparatorChar, '/');
        }

        private static string NextFreeId(string skillsDirectory, string id)
        {
            for (int suffix = 2; suffix < 100; suffix++)
            {
                string candidate = id + "-" + suffix;

                if (SkillStore.IsValidId(candidate) && !Directory.Exists(Path.Combine(skillsDirectory, candidate)))
                    return candidate;
            }

            throw new SkillPackageException($"There is no free name beside '{id}'.");
        }

        private static string MoveToTrash(string skillsDirectory, string id)
        {
            string trash = TrashDirectoryFor(skillsDirectory);

            Directory.CreateDirectory(trash);

            string stamp = DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ");
            string destination = Path.Combine(trash, id + "-" + stamp);

            int attempt = 1;

            while (Directory.Exists(destination))
                destination = Path.Combine(trash, id + "-" + stamp + "-" + (attempt++));

            Directory.Move(Path.Combine(skillsDirectory, id), destination);

            return destination;
        }

        #endregion
    }
}
