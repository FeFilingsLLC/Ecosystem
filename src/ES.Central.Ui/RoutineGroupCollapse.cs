using System;
using System.Collections.Generic;

namespace ES.Central.Ui
{
    /// <summary>
    /// Which routine groups the Routine page draws closed.
    ///
    /// ⚠️ THE STATE LIVES ON THE PAGE, NOT IN &lt;details open&gt;. A bound attribute is re-emitted on every
    /// re-render, which silently re-opens a group the user just collapsed — the lesson KbTree.razor:4-6 already
    /// records for the KB tree, and the reason this is a set of keys rather than markup.
    ///
    /// ⚠️ KEYS ARE NAMED SPACES, NOT BARE NAMES. Any string is a legal group name — RoutineGroups.NameIsUsable
    /// refuses only blank or over-long ones — so a sentinel like "ungrouped" can be collided with by a real group
    /// the user happens to name that way. Prefixing every key ("u:" for the Ungrouped grid, "g:" for a group)
    /// puts the two in different spaces and no name can reach across; collapsing one closes only the one.
    /// </summary>
    public static class RoutineGroupCollapse
    {
        /// <summary>The prefix marking a key as belonging to a named group.</summary>
        public const string GroupPrefix = "g:";

        /// <summary>The prefix marking a key as belonging to the Ungrouped grid.</summary>
        public const string UngroupedPrefix = "u:";

        /// <summary>
        /// The key a grid's collapse state is kept under. The prefix carries which space the name lives in, so a
        /// group named "u:nightly" still cannot collide with the Ungrouped grid.
        /// </summary>
        public static string KeyOf(string groupName, bool isUngrouped) =>
            (isUngrouped ? UngroupedPrefix : GroupPrefix) + (groupName ?? string.Empty);

        /// <summary>Whether a group with this key is currently closed.</summary>
        public static bool IsCollapsed(IEnumerable<string> collapsed, string key) =>
            key != null && collapsed != null && collapsed.Contains(key);

        /// <summary>
        /// Close a group, or open it again. One add/remove pair, so a click cannot leave it half-changed.
        /// </summary>
        public static void Toggle(HashSet<string> collapsed, string key)
        {
            if (collapsed == null || key == null)
                return;

            if (!collapsed.Add(key))
                collapsed.Remove(key);
        }
    }
}
