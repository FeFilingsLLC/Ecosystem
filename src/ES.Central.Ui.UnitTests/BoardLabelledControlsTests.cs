using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// Card #52 requires every board action to say what it does. There is no browser in this project, so
/// these source contracts pin the visible labels, accessible names and existing handlers on both board
/// surfaces, alongside the wrapping rules that keep the longer labels inside a narrow column.
/// </summary>
public sealed class BoardLabelledControlsTests
{
    private static readonly string[] ActionGlyphs =
        { "◀", "▶", "▲", "▼", "▴", "▾", "✕", "×", "←", "→", "↑", "↓" };

    [Fact]
    public void Console_move_back_and_add_controls_keep_their_handlers_and_have_word_labels()
    {
        string razor = Source("src", "ES.Central.Ui", "Pages", "Board.razor");

        AssertHandler(Button(razor, "Move left"), "MoveColumnAsync(group, -1)", "Move this column left");
        AssertHandler(Button(razor, "Move right"), "MoveColumnAsync(group, 1)", "Move this column right");
        AssertHandler(Button(razor, "Move up"), "ReorderCardAsync(group, line, -1)", "Move up within this column");
        AssertHandler(Button(razor, "Move down"), "ReorderCardAsync(group, line, 1)", "Move down within this column");
        AssertHandler(Button(razor, "Previous column"), "MoveCardAsync(line.Card, group.PreviousId)", "Move to the previous column");
        AssertHandler(Button(razor, "Next column"), "MoveCardAsync(line.Card, group.NextId)", "Move to the next column");
        AssertHandler(Button(razor, "All boards"), "BackToBoards", "Back to the list of boards", requiresDisabled: false);
        AssertHandler(Button(razor, "Add column"), "AddColumnAsync", "Add the column");
        AssertHandler(Button(razor, "Add card"), "AddCardAsync(group.Column)", "Add the card");

        AssertNoActionGlyphs(razor);
        Assert.DoesNotContain(">+</button>", razor, StringComparison.Ordinal);
    }

    [Fact]
    public void Console_section_toggles_show_the_action_and_expose_the_open_state()
    {
        string razor = Source("src", "ES.Central.Ui", "Pages", "Board.razor");

        Assert.Contains("title=\"The engines this board may dispatch agents to\"", razor, StringComparison.Ordinal);
        Assert.Contains("aria-expanded=\"@(_enginesOpen ? \"true\" : \"false\")\">@(_enginesOpen ? \"Hide engines\" : \"Show engines\")</button>",
            razor, StringComparison.Ordinal);
        Assert.Contains("title=\"Which agents may do mechanical, standard and design work\"", razor, StringComparison.Ordinal);
        Assert.Contains("aria-expanded=\"@(_tiersOpen ? \"true\" : \"false\")\">@(_tiersOpen ? \"Hide tiers\" : \"Show tiers\")</button>",
            razor, StringComparison.Ordinal);
        Assert.Contains("@onclick=\"ToggleEnginesAsync\"", razor, StringComparison.Ordinal);
        Assert.Contains("@onclick=\"ToggleTiersAsync\"", razor, StringComparison.Ordinal);
    }

    [Fact]
    public void Console_card_detail_names_each_archive_target_and_keeps_the_archive_handlers()
    {
        string razor = Source("src", "ES.Central.Ui", "CardDetail.razor");

        AssertHandler(Button(razor, "Back to board"), "CloseAsync", "Back to the board", requiresDisabled: false);
        Assert.Contains("@onclick=\"() => ArchiveLinkAsync(link)\"", razor, StringComparison.Ordinal);
        Assert.Contains("title=\"Archive this link\" aria-label=\"Archive link @link.Target\">Archive</button>",
            razor, StringComparison.Ordinal);
        Assert.Contains("@onclick=\"() => ArchiveAttachmentAsync(attachment)\"", razor, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Archive attachment @attachment.Filename\">Archive</button>",
            razor, StringComparison.Ordinal);
        Assert.Contains("title=\"Archive this attachment (the file stays on the board's disk)\"",
            razor, StringComparison.Ordinal);
        AssertNoActionGlyphs(razor);
    }

    [Fact]
    public void Standalone_board_uses_the_same_labels_and_names_each_archive_target()
    {
        string javascript = Source("src", "ES.Projects", "wwwroot", "app.js");
        string actions = Between(javascript, "function cardActions(", "/* Deleting from the board");
        string attachments = Between(javascript, "function renderAttachments(", "function humanBytes(");
        string links = Between(javascript, "function renderLinks(", "/** Save the card editor.");

        foreach (string label in new[] { "Move up", "Move down", "Previous column", "Next column" })
            Assert.Contains($"text: '{label}'", actions, StringComparison.Ordinal);

        Assert.Contains("title: 'Move up within this column'", actions, StringComparison.Ordinal);
        Assert.Contains("title: 'Move down within this column'", actions, StringComparison.Ordinal);
        Assert.Contains("title: 'Move to the previous column'", actions, StringComparison.Ordinal);
        Assert.Contains("title: 'Move to the next column'", actions, StringComparison.Ordinal);
        Assert.Contains("api('POST', `/cards/${card.id}/move`", actions, StringComparison.Ordinal);
        Assert.Contains("api('POST', `/cards/${card.id}/archive`", actions, StringComparison.Ordinal);

        Assert.Contains("text: 'Archive', 'aria-label': `Archive attachment ${attachment.filename}`", attachments,
            StringComparison.Ordinal);
        Assert.Contains("api('POST', `/attachments/${attachment.id}/archive`", attachments, StringComparison.Ordinal);
        Assert.Contains("text: 'Archive', 'aria-label': `Archive link ${link.target}`", links, StringComparison.Ordinal);
        Assert.Contains("api('POST', `/links/${link.id}/archive`", links, StringComparison.Ordinal);

        AssertNoActionGlyphs(javascript);
        AssertNoActionGlyphs(Source("src", "ES.Projects", "wwwroot", "index.html"));
    }

    [Fact]
    public void Labelled_action_groups_wrap_but_each_button_label_stays_on_one_line()
    {
        string console = Source("src", "ES.Central.Ui", "wwwroot", "css", "site.css");
        string standalone = Source("src", "ES.Projects", "wwwroot", "app.css");

        foreach (string css in new[] { console, standalone })
        {
            string group = Rule(css, @"\.card-actions \.group|\.card \.card-actions \.group");
            Assert.Contains("flex-wrap: wrap", group, StringComparison.Ordinal);
            Assert.DoesNotContain("flex-wrap: nowrap", group, StringComparison.Ordinal);
        }

        Assert.Contains("white-space: nowrap", Rule(console, @"\.card-actions \.btn"), StringComparison.Ordinal);
        Assert.Contains("white-space: nowrap", Rule(standalone, @"\.card \.card-actions button"), StringComparison.Ordinal);
    }

    private static string Button(string source, string label)
    {
        // Razor expressions can contain '>' inside a quoted attribute, so a simple [^>]* tag matcher
        // stops in the middle of @onclick. Match quoted values as units instead.
        const string attribute = "(?:\\\"[^\\\"]*\\\"|'[^']*'|[^>\\\"'])*";
        Match match = Regex.Match(source,
            "<button\\b" + attribute + ">\\s*" + Regex.Escape(label) + @"\s*</button>",
            RegexOptions.Singleline);
        Assert.True(match.Success, $"No button labelled '{label}' was found.");
        return match.Value;
    }

    private static void AssertHandler(string button, string handler, string tooltip, bool requiresDisabled = true)
    {
        Assert.Contains(handler, button, StringComparison.Ordinal);
        Assert.Contains($"title=\"{tooltip}\"", button, StringComparison.Ordinal);
        if (requiresDisabled) Assert.Contains("disabled=", button, StringComparison.Ordinal);
    }

    private static void AssertNoActionGlyphs(string source)
    {
        foreach (string glyph in ActionGlyphs)
            Assert.DoesNotContain(glyph, source, StringComparison.Ordinal);
    }

    private static string Between(string source, string start, string end)
    {
        int first = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(first >= 0, $"No '{start}' marker was found.");
        int last = source.IndexOf(end, first + start.Length, StringComparison.Ordinal);
        Assert.True(last >= 0, $"No '{end}' marker follows '{start}'.");
        return source.Substring(first, last - first);
    }

    private static string Rule(string css, string selector)
    {
        Match match = Regex.Match(css, $"(?:{selector})\\s*\\{{(?<d>[^}}]*)}}", RegexOptions.Singleline);
        Assert.True(match.Success, $"No '{selector}' rule was found.");
        return match.Groups["d"].Value;
    }

    private static string Source(params string[] parts)
    {
        string[] path = new string[parts.Length + 1];
        path[0] = RepoRoot();
        Array.Copy(parts, 0, path, 1, parts.Length);
        return File.ReadAllText(Path.Combine(path));
    }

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
            $"Could not find Ecosystem.sln above {AppContext.BaseDirectory}; the board-label contract needs the checkout root.");
    }
}
