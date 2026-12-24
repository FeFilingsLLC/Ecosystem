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
    }
}
