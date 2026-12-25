using System.Collections.Generic;
using ES.Central.Ui;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// Routine groups on the Routine tab collapse (issue #81). The page keeps the closed groups in a set of keys
/// (RoutineGroupCollapse) so nothing can reset the state between renders; these are the rules that set is built on.
///
/// The rendering half is presentation: Routines.razor draws a group's grid only when its key is not in the set,
/// and keeps the head — name, count and drop target — outside that branch so a closed group is still a target
/// for a dragged routine.
/// </summary>
public sealed class RoutineGroupCollapseTests
{
    [Fact]
    public void A_group_is_open_until_it_is_collapsed()
    {
        HashSet<string> collapsed = new(StringComparer.OrdinalIgnoreCase);

        Assert.False(RoutineGroupCollapse.IsCollapsed(collapsed, RoutineGroupCollapse.KeyOf("nightly", isUngrouped: false)));

        RoutineGroupCollapse.Toggle(collapsed, RoutineGroupCollapse.KeyOf("nightly", isUngrouped: false));

        Assert.True(RoutineGroupCollapse.IsCollapsed(collapsed, RoutineGroupCollapse.KeyOf("nightly", isUngrouped: false)));
    }

    [Fact]
    public void Toggling_twice_reopens_the_group()
    {
        HashSet<string> collapsed = new(StringComparer.OrdinalIgnoreCase);
        string nightly = RoutineGroupCollapse.KeyOf("nightly", isUngrouped: false);

        RoutineGroupCollapse.Toggle(collapsed, nightly);
        RoutineGroupCollapse.Toggle(collapsed, nightly);

        Assert.False(RoutineGroupCollapse.IsCollapsed(collapsed, nightly));
        Assert.Empty(collapsed);
    }

    /// <summary>
    /// The Ungrouped grid's own name is empty. Collapsing it must not touch a real group, and a real group
    /// must not be collapsed by closing Ungrouped.
    /// </summary>
    [Fact]
    public void The_ungrouped_grid_has_its_own_key()
    {
        HashSet<string> collapsed = new(StringComparer.OrdinalIgnoreCase);

        string ungrouped = RoutineGroupCollapse.KeyOf(string.Empty, isUngrouped: true);

        RoutineGroupCollapse.Toggle(collapsed, ungrouped);

        Assert.True(RoutineGroupCollapse.IsCollapsed(collapsed, ungrouped));
        Assert.False(RoutineGroupCollapse.IsCollapsed(collapsed, RoutineGroupCollapse.KeyOf(string.Empty, isUngrouped: false)));
        Assert.False(RoutineGroupCollapse.IsCollapsed(collapsed, RoutineGroupCollapse.KeyOf("nightly", isUngrouped: false)));
    }

    /// <summary>
    /// ⚠️ THE COLLISION THIS KEY SPACE EXISTS FOR. Any bare string is a legal group name (RoutineGroups.NameIsUsable
    /// refuses only blank or over-long ones), so a user can create a group named exactly like the Ungrouped
    /// sentinel — including with a prefix from another key space, since "u:" and "g:" are ordinary characters in a
    /// name. A sentinel shared with names would close both grids; separate prefixes cannot collide.
    /// </summary>
    [Fact]
    public void A_group_named_like_the_sentinel_does_not_share_its_key()
    {
        HashSet<string> collapsed = new(StringComparer.OrdinalIgnoreCase);

        // The manager rejects only blank/over-long names, so this group can exist alongside the Ungrouped grid.
        string namedLikeSentinel = RoutineGroupCollapse.KeyOf("u:", isUngrouped: false);
        string ungrouped = RoutineGroupCollapse.KeyOf(string.Empty, isUngrouped: true);

        Assert.NotEqual(ungrouped, namedLikeSentinel);

        RoutineGroupCollapse.Toggle(collapsed, ungrouped);

        Assert.True(RoutineGroupCollapse.IsCollapsed(collapsed, ungrouped));
        Assert.False(RoutineGroupCollapse.IsCollapsed(collapsed, namedLikeSentinel));

        // And the reverse: closing the odd-named group leaves Ungrouped open.
        HashSet<string> other = new(StringComparer.OrdinalIgnoreCase);
        RoutineGroupCollapse.Toggle(other, namedLikeSentinel);

        Assert.False(RoutineGroupCollapse.IsCollapsed(other, ungrouped));
    }

    /// <summary>
    /// Group names reach the page from the manager, so a name that differs only in case is the same group —
    /// the same way the page files a routine under one.
    /// </summary>
    [Fact]
    public void A_group_name_is_matched_without_regard_to_case()
    {
        HashSet<string> collapsed = new(StringComparer.OrdinalIgnoreCase);

        RoutineGroupCollapse.Toggle(collapsed, RoutineGroupCollapse.KeyOf("Nightly", isUngrouped: false));

        Assert.True(RoutineGroupCollapse.IsCollapsed(
            collapsed, RoutineGroupCollapse.KeyOf("nightly", isUngrouped: false)));
    }

    /// <summary>Nothing is collapsed by default: a first load shows every group's routines.</summary>
    [Fact]
    public void A_null_or_missing_key_is_never_collapsed()
    {
        HashSet<string> collapsed = new(StringComparer.OrdinalIgnoreCase);

        Assert.False(RoutineGroupCollapse.IsCollapsed(collapsed, null));
        Assert.False(RoutineGroupCollapse.IsCollapsed(null, "nightly"));

        // A toggle with nothing to work on does not throw; the page renders before its state exists.
        RoutineGroupCollapse.Toggle(null, "nightly");
        RoutineGroupCollapse.Toggle(collapsed, null);

        Assert.Empty(collapsed);
    }
}
