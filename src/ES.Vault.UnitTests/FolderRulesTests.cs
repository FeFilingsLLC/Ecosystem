using System;
using Xunit;

namespace ES.Vault.UnitTests;

/// <summary>
/// The folder rules: what may become an object-key prefix, and what a folder is called.
///
/// ⚠️ Every case here is a path that reaches the bucket verbatim, so the table is the contract. The
/// valid rows are shapes somebody will actually type; the invalid rows are the four ways a paste
/// breaks a key — case, punctuation, doubled separators, and the reserved underscore prefix where
/// the vault keeps its own bookkeeping.
/// </summary>
public sealed class FolderPathTests
{
    [Theory]
    [InlineData("tax")]
    [InlineData("company/acme/tax")]
    [InlineData("a/b/c/d")]                                   // four segments is the ceiling
    [InlineData("tax-records")]
    [InlineData("company/acme-llc/2026-tax")]
    [InlineData("ops/s3")]
    public void A_clean_path_is_accepted(string path)
    {
        Assert.True(Folders.IsValidPath(path, out string why), why);
        Assert.Equal("", why);
    }

    [Theory]
    [InlineData("", "needs a path")]
    [InlineData("   ", "needs a path")]
    [InlineData("_secret/x", "reserved")]                      // vault bookkeeping lives under `_`
    [InlineData("company/acme tax", "lower-case letters")]     // a space cannot be in a key segment
    [InlineData("company/acme/ta+x", "lower-case letters")]
    [InlineData("Company/Acme", "lower-case letters")]         // case is not normalised here
    [InlineData("company//acme", "single forward slashes")]
    [InlineData("/company", "single forward slashes")]
    [InlineData("company/", "single forward slashes")]
    [InlineData("company\\acme", "single forward slashes")]
    [InlineData("a/b/c/d/e", "at most")]                       // five segments
    [InlineData("-lead", "hyphen")]
    [InlineData("trail-", "hyphen")]
    public void A_path_that_could_not_be_a_key_is_refused_with_a_reason(string path, string fragment)
    {
        Assert.False(Folders.IsValidPath(path, out string why));
        Assert.Contains(fragment, why, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_segment_longer_than_the_limit_is_refused()
    {
        string tooLong = new string('a', Folders.MaxSegmentLength + 1);

        Assert.False(Folders.IsValidPath(tooLong, out string why));
        Assert.Contains("1-", why);
    }
}

public sealed class FolderNamingTests
{
    [Theory]
    [InlineData("company/acme/tax-records", "Tax records")]
    [InlineData("company/acme/formation", "Formation")]
    [InlineData("ops", "Ops")]
    [InlineData("2026-tax", "2026 tax")]
    public void A_label_is_derived_from_the_last_segment(string path, string expected)
        => Assert.Equal(expected, Folders.LabelFrom(path));

    [Theory]
    [InlineData("company/acme/tax", "company/acme")]
    [InlineData("company", "")]
    [InlineData("", "")]
    public void The_parent_is_everything_above_the_last_segment(string path, string expected)
        => Assert.Equal(expected, Folders.ParentOf(path));

    [Theory]
    [InlineData("company/acme/tax", "tax")]
    [InlineData("company", "company")]
    [InlineData("", "")]
    public void The_leaf_is_the_last_segment(string path, string expected)
        => Assert.Equal(expected, Folders.LeafOf(path));
}

public sealed class FolderSetTests
{
    private static FolderSet Sample() => new()
    {
        Folders =
        {
            new FolderEntry { Path = "company/acme/tax", Label = "Tax" },
            new FolderEntry { Path = "company/acme/legal", Label = "Legal" },
            new FolderEntry { Path = "ops", Label = "Operations" },
        },
    };

    [Fact]
    public void Membership_is_exact()
    {
        FolderSet set = Sample();

        Assert.True(set.Has("company/acme/tax"));
        Assert.False(set.Has("company/acme"));       // a parent is not itself a folder
        Assert.False(set.Has("Company/Acme/Tax"));   // keys are case-sensitive
    }

    [Fact]
    public void A_parent_reports_children_so_it_cannot_be_removed()
    {
        FolderSet set = Sample();

        Assert.True(set.HasChildren("company/acme"));
        Assert.False(set.HasChildren("ops"));
        Assert.False(set.HasChildren("nope"));
    }

    [Fact]
    public void The_declared_order_is_kept_and_unknown_paths_sort_last()
    {
        FolderSet set = Sample();

        Assert.Equal(0, set.Order("company/acme/tax"));
        Assert.Equal(2, set.Order("ops"));
        Assert.Equal(int.MaxValue, set.Order("gone"));
    }

    [Fact]
    public void A_label_falls_back_to_the_path_for_a_folder_that_no_longer_exists()
    {
        FolderSet set = Sample();

        Assert.Equal("Tax", set.LabelFor("company/acme/tax"));
        Assert.Equal("company/old/thing", set.LabelFor("company/old/thing"));
    }

    [Fact]
    public void A_group_is_the_parent_path_or_general_at_the_top()
    {
        Assert.Equal("company/acme", new FolderEntry { Path = "company/acme/tax" }.Group);
        Assert.Equal("General", new FolderEntry { Path = "ops" }.Group);
    }
}
