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
    /// A group is named by its manager's group name. The Ungrouped grid's own name is empty, so it is given a
    /// key of its own: without one it would share a key with a group whose name is also empty, and closing one
    /// would close the other.
    /// </summary>
    public static class RoutineGroupCollapse
    {
        /// <summary>The key the Ungrouped grid is collapsed under. Empty is a real group name; this is not.</summary>
        public const string UngroupedKey = "ungrouped";

        /// <summary>The key a group's collapse state is kept under.</summary>
        public static string KeyOf(string groupName, bool isUngrouped) =>
            isUngrouped ? UngroupedKey : groupName ?? string.Empty;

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
