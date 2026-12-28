using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// The /board page (card #50) is a kanban strip, and that is a LAYOUT invariant rather than a visual
/// one: five fixed-width columns must stay in ONE row and scroll sideways instead of wrapping, and each
/// card must be its own tile with a visible keyboard focus ring. There is no browser in this project, so
/// the declarations that guarantee it are asserted against the stylesheet and the page source as text.
///
/// Deliberately narrow: it checks the rules that would silently undo the layout if someone "tidied"
/// them — not colours, not pixel-perfect spacing.
/// </summary>
public sealed class BoardKanbanLayoutTests
{
    private const int ExpectedColumnPx = 320;

    [Fact]
    public void The_column_strip_is_one_nowrapping_horizontally_scrolling_row()
    {
        string strip = Rule(stylesheet(), @"\.board-strip");

        Assert.Contains("flex-wrap: nowrap", strip, StringComparison.Ordinal);
        Assert.Contains("overflow-x: auto", strip, StringComparison.Ordinal);
        Assert.Contains("align-items: flex-start", strip, StringComparison.Ordinal);
        // Columns in one row, 16px apart: 5 × 320 + 4 × 16 = 1664px, which exceeds a 1280px viewport —
        // that is why the strip scrolls rather than wraps.
        Assert.Contains("gap: 16px", strip, StringComparison.Ordinal);
    }

    [Fact]
    public void A_column_has_a_fixed_width_and_cannot_grow_or_shrink()
    {
        string column = Rule(stylesheet(), @"\.panel\.board-col");

        // `flex: 1` (the old rule) is what stretched and wrapped the columns. Fixed width, or this fails.
        Assert.Contains($"flex: 0 0 {ExpectedColumnPx}px", column, StringComparison.Ordinal);
        Assert.Contains($"max-width: {ExpectedColumnPx}px", column, StringComparison.Ordinal);
        Assert.DoesNotContain("flex: 1", column, StringComparison.Ordinal);
    }

    [Fact]
    public void A_card_is_a_tile_with_a_border_radius_padding_and_its_own_background()
    {
        string tile = Rule(stylesheet(), @"\.card-row");

        Assert.Contains("border: 1px solid", tile, StringComparison.Ordinal);
        Assert.Contains("border-radius:", tile, StringComparison.Ordinal);
        Assert.Contains("padding:", tile, StringComparison.Ordinal);
        Assert.Contains("background-color: var(--panel-2)", tile, StringComparison.Ordinal);
    }

    [Fact]
    public void A_card_tile_shows_a_visible_keyboard_focus_ring_and_its_title_wraps()
    {
        string css = stylesheet();

        Match ring = Regex.Match(css, @"\.card-row\s+\.card-link:focus-visible\s*\{(?<d>[^}]*)\}",
            RegexOptions.Singleline);
        Assert.True(ring.Success, "No :focus-visible rule for the card's title control was found.");
        // An outline, not a colour change: a colour change alone is not a focus indicator.
        Assert.Contains("outline:", ring.Groups["d"].Value, StringComparison.Ordinal);

        string title = Rule(css, @"\.card-row\s+\.card-link");
        Assert.Contains("white-space: normal", title, StringComparison.Ordinal);
        Assert.Contains("overflow-wrap: anywhere", title, StringComparison.Ordinal);
    }

    [Fact]
    public void The_board_page_renders_the_strip_and_a_card_count_per_column()
    {
        string razor = File.ReadAllText(Path.Combine(RepoRoot(),
            "src", "ES.Central.Ui", "Pages", "Board.razor"));

        Assert.Contains("class=\"board-strip\"", razor, StringComparison.Ordinal);
        Assert.Contains("panel board-col", razor, StringComparison.Ordinal);
        // No inline flex/min-width may creep back into the column: it would beat the stylesheet.
        Assert.DoesNotContain("min-width:260px;flex:1", razor, StringComparison.Ordinal);

        // The column header carries its own card count ("3 cards" / "1 card").
        Assert.Contains("@group.Cards.Count", razor, StringComparison.Ordinal);
        Assert.Contains("\"cards\"", razor, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_board_page_is_let_past_the_1200px_content_cap()
    {
        string css = stylesheet();

        // Every page keeps the 1200px cap; the lift is scoped to a page that holds a .board-strip.
        Assert.Contains("max-width: 1200px", Rule(css, @"\.content"), StringComparison.Ordinal);
        Assert.Contains(".content:has(.board-strip) { max-width: none; }", css, StringComparison.Ordinal);
        // Hidden navigation must still give the page the full width, cap or no cap.
        Assert.Contains(".layout.nav-hidden .content { max-width: none; }", css, StringComparison.Ordinal);
    }

    /// <summary>The body of the first rule whose selector matches <paramref name="selector"/>.</summary>
    private static string Rule(string css, string selector)
    {
        Match match = Regex.Match(css, selector + @"\s*\{(?<d>[^}]*)\}", RegexOptions.Singleline);
        Assert.True(match.Success, $"No '{selector}' rule was found in site.css.");

        return match.Groups["d"].Value;
    }

    private static string stylesheet() =>
        File.ReadAllText(Path.Combine(RepoRoot(), "src", "ES.Central.Ui", "wwwroot", "css", "site.css"));

    private static string RepoRoot()
    {
        DirectoryInfo directory = new(AppContext.BaseDirectory);

        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Ecosystem.sln")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not find Ecosystem.sln above {AppContext.BaseDirectory}; the layout contract needs the checkout root.");
    }
}
