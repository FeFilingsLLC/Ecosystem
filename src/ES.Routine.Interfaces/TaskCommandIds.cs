using System;
using System.Collections.Generic;
using System.Linq;

namespace ES.Routine.Interfaces
{
    /// <summary>
    /// Renamed task commands, and the ids they used to answer to.
    ///
    /// A routine stores its steps as strings ("Agent Run", "Git Sync"). Renaming a handler therefore breaks
    /// every routine already written against the old name — a failure that surfaces as "no handler for task
    /// [Run]" long after the renaming change, on a box nobody was thinking about. The alias table is the
    /// cheap half of the fix: the data gets migrated, and anything that was missed keeps running.
    ///
    /// Add a row here whenever a handler's id changes, and never remove one — the cost is a string compare
    /// on a cold path, and the alternative is a routine that silently stopped being valid.
    /// </summary>
    public static class TaskCommandIds
    {
        /// <summary>current id → ids it replaced.</summary>
        private static readonly Dictionary<string, string[]> Aliases =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                // 2026-11-11: "Run Run" read as nothing next to "Git Sync" and "Notify Send".
                { "Agent", new[] { "Run" } }
            };

        /// <summary>Does <paramref name="handlerId"/> answer to <paramref name="requested"/>?</summary>
        public static bool Matches(string handlerId, string requested)
        {
            if (string.IsNullOrWhiteSpace(handlerId) || string.IsNullOrWhiteSpace(requested))
                return false;

            if (string.Equals(handlerId, requested, StringComparison.OrdinalIgnoreCase))
                return true;

            if (!Aliases.TryGetValue(handlerId, out string[] previous) || previous == null)
                return false;

            return previous.Any(alias => string.Equals(alias, requested, StringComparison.OrdinalIgnoreCase));
        }
    }
}
