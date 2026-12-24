using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.IO;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ES.Routine.Manager
{
    /// <summary>
    /// The group names a routine may be filed under, owned by the routine manager and read from
    /// <c>&lt;LocalAppData&gt;/RoutineGroups.cfg</c> — the same place, in the same shape, as RoutineValues.cfg.
    ///
    /// Why the manager owns the names at all: `Routine.group` is a free-form string on the stored routine, and
    /// without ONE list of names there is no way to tell a typo ("estate ") from a real group. The consoles
    /// offer these names, the HTTP surface lists them, and the manager is the process that writes
    /// routines.dat — so it is the right home, exactly as it is for the permitted parameter values.
    ///
    /// ⚠️ Unlike RoutineValues, an UNKNOWN name is not refused. A group is a filing label, not a capability:
    /// the first routine filed into a new group is how that group is born, and refusing it would mean an owner
    /// had to create the group by hand on the manager's own box before the first routine could name it.
    /// `IsKnown` therefore answers the question the consoles ask (what do you offer?), never the one the
    /// writer must not ask (may I file this?).
    ///
    /// ⚠️ Removing a NAME does not re-file the routines under it. A routine keeps the `group` string it was
    /// given; this list is what the consoles OFFER. Moving routines out of a removed group is the owner's act,
    /// through SetRoutineGroup, and this class must not guess where they should go.
    ///
    /// The file is the same shape as the other handler configs — a JSON Configuration of name → ';'-separated
    /// values — with one pair holding the names:
    ///
    ///   {"pairs":[{"key":"groups","value":"estate;billing;daily"}]}
    /// </summary>
    public static class RoutineGroups
    {
        public const string FILE_NAME = "RoutineGroups.cfg";

        /// <summary>The pair the file stores the names under.</summary>
        public const string SET_NAME = "groups";

        /// <summary>
        /// The groups shipped with the estate: none. An estate that has never grouped its routines should keep
        /// offering nothing rather than a made-up group nobody has filed anything into.
        /// </summary>
        public static IList<string> Defaults() => new List<string>();

        /// <summary>Every known group name, in the order the file lists them.</summary>
        public static IList<string> All()
        {
            string path = PathFor();

            if (path == null)
                return Defaults();

            // ⚠️ No file yet is the NORMAL case, not a fault: the manager writes RoutineGroups.cfg the first
            // time a routine is filed into a group nobody has named, so an empty answer here is the truth and
            // is not worth a warning — unlike RoutineValues, which has built-in sets an example file shows.
            if (!Files.TryReadFile(path, out string content, false))
                return Defaults();

            try
            {
                Configuration config = Configuration.Parser.ParseJson(content);

                return Read(config);
            }
            catch (Exception exc)
            {
                Logging.Error($"Could not read {FILE_NAME} at {path} — offering no group names", exc);
            }

            return Defaults();
        }

        /// <summary>
        /// The names in the file. Pure, so the rules can be pinned without a file — the same reasoning as
        /// RoutineValues.Merge: what the file says is what every console offers.
        /// </summary>
        public static IList<string> Read(Configuration fromFile)
        {
            if (fromFile == null || fromFile.Pairs == null)
                return Defaults();

            // ⚠️ EVERY pair is read, not just the one named `groups`. An owner editing the file by hand may
            // well put the names under another key, and a group that is in the file but offered nowhere reads
            // as "the manager lost it".
            List<string> names = new List<string>();

            foreach (ConfigPair pair in fromFile.Pairs)
            {
                foreach (string name in Split(pair == null ? null : pair.Value))
                {
                    if (!names.Contains(name, StringComparer.OrdinalIgnoreCase))
                        names.Add(name);
                }
            }

            return names;
        }

        /// <summary>The names in one ';'-separated value: trimmed, blanks dropped, repeats removed.</summary>
        public static IList<string> Split(string value)
        {
            List<string> names = new List<string>();

            foreach (string name in (value ?? string.Empty).Split(';'))
            {
                string trimmed = name.Trim();

                if (trimmed.Length > 0 && !names.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    names.Add(trimmed);
            }

            return names;
        }

        /// <summary>
        /// Add a name and write the file. False when the manager could not persist it, which a caller has to
        /// report rather than swallow — a group that will not be there tomorrow is worse than one never got.
        /// </summary>
        public static bool Add(string name)
        {
            string trimmed = (name ?? string.Empty).Trim();

            if (trimmed.Length == 0)
                return false;

            string path = PathFor();

            if (path == null)
                return false;

            List<string> names = new List<string>(All());

            if (names.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                return true;

            names.Add(trimmed);

            if (!Write(path, names))
                return false;

            Logging.Info($"Routine group [{trimmed}] added by the manager");

            return true;
        }

        /// <summary>
        /// Remove a name from the list the consoles offer. ⚠️ It does NOT re-file the routines under it — see
        /// the class note. False when the name was not there, so a caller can say "no such group".
        /// </summary>
        public static bool Remove(string name)
        {
            string trimmed = (name ?? string.Empty).Trim();

            if (trimmed.Length == 0)
                return false;

            string path = PathFor();

            if (path == null)
                return false;

            List<string> names = new List<string>(All());

            string existing = names.FirstOrDefault(
                n => string.Equals(n, trimmed, StringComparison.OrdinalIgnoreCase));

            if (existing == null)
                return false;

            // ⚠️ A write only when something actually changed: rewriting the file for a name that was never
            // in it would be a change the owner did not ask for, in a file the owner may be watching.
            List<string> remaining = names.Where(
                n => !string.Equals(n, existing, StringComparison.OrdinalIgnoreCase)).ToList();

            return Write(path, remaining);
        }

        /// <summary>Whether a name is one the manager has seen. Used for a warning, never for a refusal.</summary>
        public static bool IsKnown(string name)
        {
            string trimmed = (name ?? string.Empty).Trim();

            return trimmed.Length > 0 && All().Contains(trimmed, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Retire a group name that has just lost its LAST routine — the one act that can make a name dead.
        ///
        /// ⚠️ WHY THIS EXISTS AND WHY IT IS THE ONLY TIME. `Add` grows the list the consoles offer, and nothing
        /// in this class shrinks it: without this, the last member of a group is deleted (or re-filed out of it)
        /// and the name stays offered forever, so `GET /groups` and every console dropdown keep suggesting a
        /// group with nothing in it. That is the drift the "the manager owns the names" rule exists to prevent,
        /// arriving by the other door.
        ///
        /// ⚠️ IT ONLY EVER REMOVES A NAME WHEN THE SET IS EMPTY. <paramref name="members"/> is every routine's
        /// group, as it looks AFTER the change: a name another routine still uses is left alone even when the
        /// caller asked about it, because the caller is talking about one routine and the file lists names.
        /// A name nobody has is retired; one that was never in the list is a no-op returning false.
        ///
        /// ⚠️ NOT a re-file. Removing a name never moves a routine — see the class note — so this asks the
        /// question the manager can answer honestly (is anything still filed here?) and does nothing else.
        /// </summary>
        /// <returns>True when the name was in the manager's list and the file was rewritten without it.
        /// False means NOTHING changed — not a fault, and the usual answer on a machine whose file system
        /// cannot be reached (a unit test), which is why every caller treats false as ordinary.</returns>
        public static bool RetireIfEmpty(string name, IEnumerable<string> members)
        {
            string trimmed = (name ?? string.Empty).Trim();

            if (trimmed.Length == 0)
                return false;

            // Anything still filed here is a live group, whoever is asking. The comparison is the file's own
            // (case-insensitive), so "Estate " and "estate" are one group and not two.
            if (members != null && members.Any(m => string.Equals((m ?? string.Empty).Trim(), trimmed,
                                                                  StringComparison.OrdinalIgnoreCase)))
                return false;

            if (!IsKnown(trimmed))
                return false;

            if (!Remove(trimmed))
                return false;

            Logging.Info($"Routine group [{trimmed}] retired — its last routine is gone");

            return true;
        }

        /// <summary>Write the names back as one ';'-separated pair. The only writer of this file.</summary>
        static bool Write(string path, IList<string> names)
        {
            try
            {
                Configuration config = new Configuration();

                config.Pairs.Add(new ConfigPair() { Key = SET_NAME, Value = string.Join(";", names) });

                if (!Files.TrySaveToFile(path, config.ToString()))
                {
                    Logging.Error($"Failed to write {FILE_NAME} at {path}");

                    return false;
                }

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to write {FILE_NAME} at {path}", exc);

                return false;
            }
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
                // No file system yet (a unit test, or a host that failed to wire one): there is nothing to
                // offer, so an empty list is the honest answer.
                return null;
            }
        }
    }
}
