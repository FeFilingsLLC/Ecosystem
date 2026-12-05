using ES.Proto.Engine;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ES.Engine.Service
{
    /// <summary>
    /// The file browser: one directory at a time, for the console to draw.
    ///
    /// ⚠️ Bounded by the SAME roots as the shell and the file tools (`~/repos` and `/tmp`), resolved by
    /// the same code (`EngineTerminal.TryResolveWithinRoots`), so a path cannot mean one thing to an
    /// agent and another thing to the console. The console's own `~/.secrets` and `/etc` are unreachable
    /// even by mistake, and the blast radius of a mistake here is a checkout and a scratch directory.
    ///
    /// One directory at a time rather than a whole tree, deliberately: the engine never walks a tree it
    /// was not asked to draw, and the answer is the same size whether the directory holds one file or a
    /// hundred thousand. A client opens a directory, draws it, and asks again to go deeper.
    ///
    /// Three rules of its own, on top of the roots:
    ///
    ///   * A SYMBOLIC LINK IS NEVER FOLLOWED. Links are listed — a client should be able to see that one
    ///     is there — but marked blocked, and refused for opening, download, write or delete.
    ///     This is not hypothetical: the ecosystem's signing key is a symlink inside the SB checkout
    ///     pointing at `~/.secrets/signing/`, and a browser that followed links would serve the estate's
    ///     signing key over the internet.
    ///
    ///     ⚠️ Stricter than it needs to be, on purpose and for a reason: this assembly targets
    ///     netstandard2.0, which has no way to read a link's target (`LinkTarget` is .NET 6, and the
    ///     P/Invoke would be Linux-only in an engine that also builds for Windows). So a link inside the
    ///     roots is refused too. One rule that cannot be wrong beats a rule that needs a resolution API
    ///     this platform does not have — and the shell is still there for the case where someone really
    ///     does need to browse through a link.
    ///
    ///   * DELETE IS A MOVE — a file OR a directory. It goes to `/rt/appData/trash/<date>/` with its path
    ///     preserved, so a mistake is recoverable by hand, and there is no erase in this file at all. A
    ///     directory is moved WHOLE, its contents with it, which is why the console asks twice and names
    ///     the consequence before it acts. A root itself is never deleted from here.
    ///
    ///   * AN UPLOAD DOES NOT REPLACE. A name that already exists is refused unless the caller says so
    ///     in so many words.
    /// </summary>
    internal static class EngineBrowser
    {
        /// <summary>How many entries a listing returns when the client does not say.</summary>
        public const int DEFAULT_MAX_ENTRIES = 500;

        /// <summary>The most a client can ask for. A directory bigger than this is narrowed, not paged.</summary>
        public const int MAX_ENTRIES = 2000;

        /// <summary>
        /// 24 MB. Deliberately under the 32 MB ceiling the console's gRPC channel carries, so an oversized
        /// upload is refused by the engine with a sentence rather than by the transport with a stack trace.
        /// </summary>
        public const long MAX_UPLOAD_BYTES = 25165824;

        /// <summary>
        /// 32 MB — the channel's own ceiling, for the same reason as above: the refusal should come from
        /// here, in words.
        /// </summary>
        public const long MAX_DOWNLOAD_BYTES = 33554432;

        /// <summary>Where deleted files go. They are moved here, never removed.</summary>
        public const string TRASH_ROOT = "/rt/appData/trash";

        /// <summary>
        /// List one directory inside the roots.
        /// </summary>
        internal static bool ListDirectory(string requested, int maxEntries, out FileListReply reply, out string error)
        {
            reply = new FileListReply();
            error = null;

            List<string> roots = EngineTerminal.Roots();

            foreach (string root in roots)
                reply.Roots.Add(root);

            string wanted = (requested ?? string.Empty).Trim();

            if (wanted.Length == 0 && roots.Count > 0)
                wanted = roots[0];      // an empty path means the first root, so a cold client has nothing to know

            if (wanted.Length == 0)
            {
                error = "There is nowhere to browse: this engine has no roots configured.";
                return false;
            }

            if (!EngineTerminal.TryResolveWithinRoots(wanted, out string resolved, out error))
                return false;

            if (!Directory.Exists(resolved))
            {
                error = $"There is no directory at [{resolved}].";
                return false;
            }

            reply.Path = resolved;
            reply.Parent = ParentWithinRoots(resolved, roots);

            string[] names;

            try
            {
                names = Directory.GetFileSystemEntries(resolved);
            }
            catch (Exception exc)
            {
                error = $"That directory could not be read: {exc.Message}";
                return false;
            }

            List<FileEntry> directories = new List<FileEntry>();
            List<FileEntry> files = new List<FileEntry>();

            foreach (string full in names)
            {
                FileEntry entry = Describe(full);

                (entry.Isdirectory ? directories : files).Add(entry);
            }

            // Directories first, then by name: the shape a person expects from a file browser, and the
            // same order every time so the cap below always cuts in the same place.
            Comparison<FileEntry> byName = (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);

            directories.Sort(byName);
            files.Sort(byName);

            int total = directories.Count + files.Count;
            int cap = maxEntries <= 0 ? DEFAULT_MAX_ENTRIES : Math.Min(maxEntries, MAX_ENTRIES);

            reply.Totalentries = total;

            foreach (FileEntry entry in directories.Concat(files).Take(cap))
                reply.Entries.Add(entry);

            // Said out loud rather than quietly cut: a listing that shows 500 of 3,412 files and says
            // nothing is a listing that lies about the directory.
            reply.Truncated = total > cap;

            return true;
        }

        /// <summary>
        /// Read a file inside the roots, to hand to a browser.
        /// </summary>
        internal static bool Download(string requested, out byte[] content, out string name, out string error)
        {
            content = null;
            name = null;
            error = null;

            List<string> roots = EngineTerminal.Roots();

            if (!ResolveForUse(requested, roots, out string resolved, out error))
                return false;

            if (Directory.Exists(resolved))
            {
                error = $"Refused: [{resolved}] is a directory. This downloads files, one at a time.";
                return false;
            }

            if (!File.Exists(resolved))
            {
                error = $"There is no file at [{resolved}].";
                return false;
            }

            FileInfo info = new FileInfo(resolved);

            if (info.Length > MAX_DOWNLOAD_BYTES)
            {
                error = $"Refused: that file is {info.Length / 1048576} MB, over the "
                      + $"{MAX_DOWNLOAD_BYTES / 1048576} MB the browser will hand over. Read it with the "
                      + "file tools instead.";
                return false;
            }

            try
            {
                content = File.ReadAllBytes(resolved);
            }
            catch (Exception exc)
            {
                error = $"That file could not be read: {exc.Message}";
                return false;
            }

            name = Path.GetFileName(resolved);

            return true;
        }

        /// <summary>
        /// Write a file into the roots. Refuses to replace a file that is already there unless the caller
        /// asks for it by name.
        /// </summary>
        internal static bool Upload(string requested, byte[] content, bool overwrite, out string message, out string error)
        {
            message = null;
            error = null;

            content = content ?? Array.Empty<byte>();

            if (content.Length > MAX_UPLOAD_BYTES)
            {
                error = $"Refused: that upload is {content.Length / 1048576} MB, over the "
                      + $"{MAX_UPLOAD_BYTES / 1048576} MB limit.";
                return false;
            }

            List<string> roots = EngineTerminal.Roots();

            if (!ResolveForUse(requested, roots, out string resolved, out error))
                return false;

            if (Directory.Exists(resolved))
            {
                error = $"Refused: [{resolved}] is a directory. An upload names the file to write, "
                      + "directory and file together.";
                return false;
            }

            string directory = Path.GetDirectoryName(resolved);

            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            {
                error = $"Refused: there is no directory at [{directory}] to write into. The browser "
                      + "writes into a directory that exists rather than building one.";
                return false;
            }

            if (File.Exists(resolved) && !overwrite)
            {
                error = $"Refused: there is already a file at [{resolved}]. Ask to replace it, or choose "
                      + "another name.";
                return false;
            }

            try
            {
                // Staged, then moved: a half-written file in a checkout is worse than a refusal. The
                // delete is only reached when the caller asked to replace, and the window between the two
                // is the price of netstandard2.0 having no three-argument Move.
                string staging = resolved + ".upload-part";

                File.WriteAllBytes(staging, content);

                if (File.Exists(resolved))
                    File.Delete(resolved);

                File.Move(staging, resolved);
            }
            catch (Exception exc)
            {
                error = $"That file could not be written: {exc.Message}";
                return false;
            }

            message = $"wrote {content.Length} bytes to {resolved}";

            return true;
        }

        /// <summary>
        /// Move a file OR a directory inside the roots to the trash. Never an erase.
        ///
        /// A directory goes whole — its contents with it — because that is what deleting a directory
        /// means; the console asks twice and names the consequence first. A root is refused: "delete
        /// ~/repos" is a typo with no undo worth risking. A symbolic link never reaches here
        /// (<see cref="ResolveForUse"/> refuses one), and a directory that IS a link is refused the same
        /// way.
        /// </summary>
        internal static bool Delete(string requested, out string message, out string error)
        {
            message = null;
            error = null;

            List<string> roots = EngineTerminal.Roots();

            if (!ResolveForUse(requested, roots, out string resolved, out error))
                return false;

            if (DeleteRefusal(resolved, roots) is string refused)
            {
                error = refused;
                return false;
            }

            bool isDirectory = Directory.Exists(resolved);

            if (!isDirectory && !File.Exists(resolved))
            {
                error = $"There is nothing at [{resolved}].";
                return false;
            }

            string trash = UniqueTrashPath(TrashPath(resolved, TRASH_ROOT, DateTime.Now));

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(trash));

                MoveToTrash(resolved, trash, isDirectory);
            }
            catch (Exception exc)
            {
                error = $"That {(isDirectory ? "directory" : "file")} could not be moved to the trash: {exc.Message}";
                return false;
            }

            message = $"moved to {trash}";

            return true;
        }

        /// <summary>
        /// The part of a delete that is a decision rather than a filesystem fact, so it can be tested
        /// without a root that happens to exist: why this path may not be deleted, or null.
        ///
        /// ⚠️ A root is the one path a browser must never delete — it is the whole checkout (or the whole
        /// scratch directory), and the trash would faithfully keep a copy nobody meant to make.
        /// </summary>
        internal static string DeleteRefusal(string resolved, List<string> roots)
        {
            if (IsRoot(resolved, roots))
            {
                return $"Refused: [{resolved}] is a root this browser works in, and a root is not deleted "
                     + "from here — empty it file by file if that is really the intent.";
            }

            return null;
        }

        /// <summary>Whether a resolved path IS one of the roots (not merely under one).</summary>
        internal static bool IsRoot(string resolved, List<string> roots)
        {
            string here = (resolved ?? string.Empty).TrimEnd('/');

            foreach (string root in roots)
            {
                if (string.Equals(here, (root ?? string.Empty).TrimEnd('/'), StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Put a file or a whole directory at the trash path.
        ///
        /// A plain rename where that works — atomic, and it moves a symlink INSIDE the directory as a
        /// link rather than following it. Across a filesystem boundary it cannot rename, so it copies and
        /// then removes: the trash lives on the root filesystem while `/tmp` is a tmpfs, and without this
        /// a `/tmp` delete simply failed.
        ///
        /// ⚠️ The copy path REFUSES a tree that holds a symbolic link. This assembly targets
        /// netstandard2.0 and cannot re-create a link, and following one is the single thing this
        /// browser must never do — so it stops rather than guessing.
        /// </summary>
        internal static void MoveToTrash(string resolved, string trash, bool isDirectory)
        {
            try
            {
                if (isDirectory)
                    Directory.Move(resolved, trash);
                else
                    File.Move(resolved, trash);

                return;
            }
            catch (IOException)
            {
                // Most likely a cross-device rename; the copy below reports its own failure if it is
                // something else (a permission, a mount that went away).
            }

            if (!isDirectory)
            {
                File.Copy(resolved, trash, false);
                File.Delete(resolved);

                return;
            }

            if (ContainsLink(resolved))
            {
                throw new IOException($"it holds a symbolic link, and this browser will not copy one across "
                                    + "a filesystem boundary — move it with the shell instead");
            }

            CopyTree(resolved, trash);
            Directory.Delete(resolved, true);
        }

        /// <summary>Whether a directory (or anything under it) holds a symbolic link. Never follows one.</summary>
        internal static bool ContainsLink(string directory)
        {
            string[] entries;

            try
            {
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch
            {
                // Unreadable: refuse rather than copy half a tree on a guess.
                return true;
            }

            foreach (string entry in entries)
            {
                if (IsLink(entry))
                    return true;

                if (Directory.Exists(entry) && ContainsLink(entry))
                    return true;
            }

            return false;
        }

        /// <summary>Copy a directory tree. Callers have already refused any tree holding a symbolic link.</summary>
        static void CopyTree(string source, string destination)
        {
            Directory.CreateDirectory(destination);

            foreach (string entry in Directory.GetFileSystemEntries(source))
            {
                string target = Path.Combine(destination, Path.GetFileName(entry));

                if (Directory.Exists(entry))
                    CopyTree(entry, target);
                else
                    File.Copy(entry, target, false);
            }
        }

        /// <summary>
        /// Where a deleted file goes: the trash root, then the date, then the file's own path.
        ///
        /// The path is preserved rather than flattened, so two files with the same name from different
        /// directories stay apart, and a file can be put back by hand without guessing where it came from.
        /// </summary>
        internal static string TrashPath(string resolvedFile, string trashRoot, DateTime when)
        {
            // Trim the leading slash before joining: `/home/x` becomes `home/x` inside the trash, so an
            // absolute source path can never escape the trash directory it is being joined onto.
            string relative = (resolvedFile ?? string.Empty).TrimStart('/');

            return Path.Combine(trashRoot, when.ToString("yyyy-MM-dd"), relative);
        }

        /// <summary>
        /// A trash path that is not already taken.
        ///
        /// The same file deleted twice in one day is not a reason to lose the first copy.
        /// </summary>
        internal static string UniqueTrashPath(string trashPath)
        {
            if (!File.Exists(trashPath) && !Directory.Exists(trashPath))
                return trashPath;

            for (int n = 2; ; n++)
            {
                string candidate = $"{trashPath}.{n}";

                if (!File.Exists(candidate) && !Directory.Exists(candidate))
                    return candidate;
            }
        }

        /// <summary>
        /// The directory above, or nothing when the path IS a root: a browser has to be able to stop at
        /// the top rather than wander off into the rest of the machine.
        /// </summary>
        internal static string ParentWithinRoots(string resolvedDirectory, List<string> roots)
        {
            string here = (resolvedDirectory ?? string.Empty).TrimEnd('/');

            foreach (string root in roots)
            {
                string r = root.TrimEnd('/');

                if (string.Equals(here, r, StringComparison.Ordinal))
                    return string.Empty;

                if (here.StartsWith(r + "/", StringComparison.Ordinal))
                    return Path.GetDirectoryName(here);
            }

            return string.Empty;
        }

        /// <summary>
        /// Whether a path is a symbolic link.
        ///
        /// `FileAttributes.ReparsePoint` is how .NET on Unix marks one, and it is the only test available
        /// in this assembly: netstandard2.0 has no way to read a link's target (`LinkTarget` arrived in
        /// .NET 6, and a P/Invoke would be Linux-only in an engine that also builds for Windows). So the
        /// rule is the strict one — a link is never followed at all — rather than the careful one that
        /// would resolve the target and compare it against the roots.
        /// </summary>
        internal static bool IsLink(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;
            }
            catch
            {
                // Vanished, unreadable, or a link whose target is gone: nothing to follow either way.
                return false;
            }
        }

        /// <summary>
        /// The one rule every path operation passes through: the path must be inside the roots, and
        /// following the links along it must not leave them.
        /// </summary>
        internal static bool ResolveForUse(string requested, List<string> roots, out string resolved, out string error)
        {
            resolved = null;

            if (!EngineTerminal.TryResolveWithinRoots(requested, out resolved, out error))
                return false;

            if (EscapesRoots(resolved, roots))
            {
                error = $"Refused: [{resolved}] goes through a symbolic link. This browser does not follow "
                      + "links at all — the link is shown in the listing, and the shell can open it.";

                resolved = null;

                return false;
            }

            return true;
        }

        /// <summary>
        /// Whether a path goes through a symbolic link, or leaves the roots entirely.
        ///
        /// Every component below the root is checked, not only the last one: a link in the middle of a
        /// path is just as good an escape route as a link at the end, and `/root/link/etc/passwd` looks
        /// perfectly ordinary written down.
        /// </summary>
        internal static bool EscapesRoots(string resolvedPath, List<string> roots)
        {
            string path = (resolvedPath ?? string.Empty).TrimEnd('/');

            foreach (string root in roots)
            {
                string r = root.TrimEnd('/');

                if (string.Equals(path, r, StringComparison.Ordinal))
                    return false;       // the root itself is the root, whatever it points at

                if (!path.StartsWith(r + "/", StringComparison.Ordinal))
                    continue;

                string current = path;

                while (current.Length > r.Length)
                {
                    if (IsLink(current))
                        return true;

                    string parent = Path.GetDirectoryName(current);

                    if (string.IsNullOrEmpty(parent))
                        break;

                    current = parent;
                }

                return false;
            }

            return true;    // not under any root at all, which the resolver above should have caught
        }

        /// <summary>
        /// One entry, as the console should draw it.
        /// </summary>
        static FileEntry Describe(string full)
        {
            FileEntry entry = new FileEntry()
            {
                Name = Path.GetFileName(full),
                Path = full
            };

            if (IsLink(full))
            {
                // A link is drawn, and drawn as blocked: the listing should show that it is there, and the
                // browser must not walk through it. The signing key linked into the SB checkout is what
                // this rule is for.
                entry.Islink = true;
                entry.Blocked = true;
                entry.Blockedreason = "a symbolic link — this browser does not follow links; the shell can";

                return entry;
            }

            bool isDirectory;

            try
            {
                isDirectory = (File.GetAttributes(full) & FileAttributes.Directory) == FileAttributes.Directory;
            }
            catch
            {
                // Gone between the listing and the stat, or unreadable: drawn as a file with no size
                // rather than dropped, so the listing still matches the directory it claims to show.
                isDirectory = false;
            }

            entry.Isdirectory = isDirectory;

            try
            {
                if (isDirectory)
                {
                    entry.Modified = Directory.GetLastWriteTime(full).ToString("yyyy-MM-dd HH:mm");
                }
                else
                {
                    FileInfo info = new FileInfo(full);

                    entry.Size = info.Length;
                    entry.Modified = info.LastWriteTime.ToString("yyyy-MM-dd HH:mm");
                }
            }
            catch
            {
                // No size and no time, but the entry stands.
            }

            return entry;
        }
    }
}
