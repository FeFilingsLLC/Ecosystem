using EPR = ES.Proto.Routine;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ES.Routine.Manager
{
    /// <summary>
    /// The rules for filing routines under groups, with no I/O and no service behind them.
    ///
    /// Why groups at all: a routine list with a hundred entries is one flat collection, and "some of these are
    /// related" is information the list cannot carry. A group is a name the list can be read by.
    ///
    /// ⚠️ Why the manager owns the names rather than the console: the manager is the only writer of
    /// routines.dat and the one service every caller talks to. Two consoles that each invented their own names
    /// would file the same routine two ways, which is worse than a flat list — the list would then be wrong in
    /// a way nobody can see. So the group names live here (routine_groups.dat) and the consoles draw them.
    ///
    /// ⚠️ A group is a NAME, not an object with a lifecycle. It exists because a routine was filed under it and
    /// it stops existing when the last one is removed — so there is no "empty group" state to explain, no
    /// delete-while-referenced rule, and no group that survives its routines and has to be cleaned up by hand.
    ///
    /// A routine MAY be in several groups: a routine that backs up the estate and watches a board is both, and
    /// a rule that forced a single group would put it in neither.
    /// </summary>
    public static class RoutineGroups
    {
        /// <summary>
        /// The longest a group name may be. Long enough for a sentence ("estate maintenance"), short enough
        /// that a name typed by hand is still a name.
        /// </summary>
        public const int MAX_NAME_LENGTH = 64;

        /// <summary>
        /// A name a caller cannot have meant as a group name: blank, only separators, or long. Refused rather
        /// than trimmed into something else, because a name the manager quietly rewrote is a name the console
        /// then cannot find.
        /// </summary>
        public static bool NameIsUsable(string name) =>
            !string.IsNullOrWhiteSpace(name)
            && name.Trim().Length > 0
            && name.Trim().Length <= MAX_NAME_LENGTH;

        /// <summary>The name as it is stored: trimmed, and nothing else about it is changed.</summary>
        public static string Normalise(string name) => (name ?? string.Empty).Trim();

        /// <summary>
        /// The groups a caller has just named on a routine. The same reading <see cref="NamesOf"/> gives, so a
        /// caller and the manager cannot disagree about what "named no groups" means.
        /// </summary>
        public static IList<string> Names(EPR.Routine routine) => NamesOf(routine);

        /// <summary>
        /// Which groups a routine is in, read the way the list wants it: trimmed, in the order they were
        /// written, without duplicates.
        ///
        /// The routine stores its own memberships so a console that already fetches a routine gets them for
        /// free; this is the one place that reads them, so a stray whitespace or a double entry cannot show
        /// two groups that are the same group.
        /// </summary>
        public static IList<string> NamesOf(EPR.Routine routine) // null is "nothing to file", not an error
        {
            List<string> names = new List<string>();

            if (routine?.Groups == null)
                return names;

            foreach (string name in routine.Groups)
            {
                string trimmed = Normalise(name);

                if (trimmed.Length == 0 || names.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    continue;

                names.Add(trimmed);
            }

            return names;
        }

        /// <summary>
        /// Put the routine's own memberships in step with the group store, and return the routine.
        ///
        /// ⚠️ THE STORE IS THE ANSWER, NOT THE ROUTINE. The manager writes both, and a routine whose group list
        /// has drifted from the store would list differently from every other view of it. This is called on
        /// every read of a routine so the two cannot disagree for long.
        /// </summary>
        public static EPR.Routine Sync(EPR.Routine routine, IEnumerable<EPR.RoutineGroup> groups)
        {
            if (routine == null)
                return null;

            routine.Groups.Clear();

            if (groups == null)
                return routine;

            foreach (EPR.RoutineGroup group in groups)
            {
                if (group?.Routineids == null || group.Routineids.Count == 0)
                    continue;

                if (group.Routineids.Any(id => string.Equals(id, routine.Routineid, StringComparison.Ordinal)))
                    routine.Groups.Add(Normalise(group.Groupname));
            }

            return routine;
        }

        /// <summary>
        /// File a routine under the groups it names, creating any group that does not exist yet, and return
        /// the names actually filed (empty when it named nothing usable).
        ///
        /// ⚠️ This is deliberately a function of (routine, store) and nothing else, because the bug it has to
        /// get right is easy to write in a service method: routine.Groups is BOTH the field the caller's
        /// names arrive in and the field this fills, so a "clear it, then read the names" ordering clears the
        /// input first. Filing nothing, refusing nothing and returning success is indistinguishable from a
        /// filing that worked. Snapshot first — see the ordering below and the round-trip test.
        ///
        /// A name is REFUSED rather than fixed up: a group the manager silently renamed is a group the console
        /// then cannot find, and "Estate " and "Estate" becoming two groups is worse than a refusal.
        /// </summary>
        public static IList<string> File(EPR.Routine routine, IDictionary<string, EPR.RoutineGroup> store)
        {
            // Nothing to file into, so the routine keeps what it carries and nothing is invented.
            if (routine == null || store == null)
                return NamesOf(routine);

            // ⚠️ READ BEFORE CLEARING — routine.Groups is the input as well as the output.
            IList<string> named = NamesOf(routine);

            routine.Groups.Clear();

            List<string> filed = new List<string>();

            foreach (string name in named.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!NameIsUsable(name))
                    continue; // the caller logs the refusal; this decides, it does not report

                string key = Normalise(name);

                EPR.RoutineGroup group = store.TryGetValue(key, out EPR.RoutineGroup found)
                    ? found
                    : new EPR.RoutineGroup { Groupname = key };

                if (!group.Routineids.Contains(routine.Routineid, StringComparer.Ordinal))
                    group.Routineids.Add(routine.Routineid);

                store[key] = group;

                routine.Groups.Add(key);

                if (!filed.Contains(key, StringComparer.OrdinalIgnoreCase))
                    filed.Add(key);
            }

            return filed;
        }

        /// <summary>
        /// A copy of the group store, deep enough that restoring it undoes a filing. Taken before a call that
        /// files a routine AND saves, so a save that failed leaves the manager as it was rather than showing a
        /// membership that is on disk but not in the store it just failed to write.
        /// </summary>
        public static Dictionary<string, EPR.RoutineGroup> Snapshot(IEnumerable<EPR.RoutineGroup> groups)
        {
            Dictionary<string, EPR.RoutineGroup> copy =
                new Dictionary<string, EPR.RoutineGroup>(StringComparer.OrdinalIgnoreCase);

            foreach (EPR.RoutineGroup group in groups ?? Enumerable.Empty<EPR.RoutineGroup>())
            {
                if (group == null)
                    continue;

                EPR.RoutineGroup clone = new EPR.RoutineGroup { Groupname = group.Groupname };
                clone.Routineids.AddRange(group.Routineids);

                copy[group.Groupname] = clone;
            }

            return copy;
        }

        /// <summary>Put the store back to a <see cref="Snapshot"/> taken earlier.</summary>
        public static void Restore(IDictionary<string, EPR.RoutineGroup> store,
                                   Dictionary<string, EPR.RoutineGroup> snapshot)
        {
            if (store == null)
                return;

            store.Clear();

            foreach (KeyValuePair<string, EPR.RoutineGroup> kvp in snapshot ?? new Dictionary<string, EPR.RoutineGroup>())
                store[kvp.Key] = kvp.Value;
        }

        /// <summary>
        /// Take a routine out of the groups it no longer names, and drop any group left empty.
        ///
        /// ⚠️ Filing a routine under new names is not only an ADD. An update that names groups means the
        /// routine is filed THERE, so the memberships the previous names gave it have to go as well —
        /// otherwise the next read (which trusts the store) puts the routine back in both, which is the
        /// opposite of what the caller asked for.
        /// </summary>
        public static void UnfileFromGroupsExcept(IDictionary<string, EPR.RoutineGroup> store,
                                                  string routineId, IEnumerable<string> keep)
        {
            if (store == null || string.IsNullOrEmpty(routineId))
                return;

            List<string> kept = (keep ?? Enumerable.Empty<string>())
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(Normalise)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (string name in store.Keys.ToList())
            {
                if (kept.Contains(name, StringComparer.OrdinalIgnoreCase))
                    continue;

                EPR.RoutineGroup group = store[name];

                if (!group.Routineids.Remove(routineId))
                    continue;

                // The last member gone: the group goes with it, so there is no empty group to explain.
                if (group.Routineids.Count == 0)
                    store.Remove(name);
            }
        }
    }
}
