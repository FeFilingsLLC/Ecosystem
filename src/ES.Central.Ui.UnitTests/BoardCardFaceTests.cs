using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// Card #51 puts the board's existing metadata on each console card tile. There is no browser in this
/// project, so — like BoardKanbanLayoutTests — these tests pin the Razor and CSS source contracts that
/// would otherwise regress silently: the standalone page's overdue rule, quiet empty states, and one
/// board-level category read rather than a request hidden in the card loop.
/// </summary>
public sealed class BoardCardFaceTests
{
    [Fact]
    public void Due_chip_compares_the_date_prefix_and_never_marks_an_archived_card_overdue()
    {
        string razor = page();
        string overdue = Expression(razor, "private static bool IsOverdue(CardRow card) =>");

        Assert.Contains("@if (!string.IsNullOrWhiteSpace(line.Card.DueDate))", razor, StringComparison.Ordinal);
        Assert.Contains("class=\"pill card-due @(IsOverdue(line.Card) ? \"warn\" : \"\")\"", razor, StringComparison.Ordinal);
        Assert.Contains("due @DueDatePrefix(line.Card.DueDate)", razor, StringComparison.Ordinal);

        // This is the standalone page's string comparison, not a DateTime parse with a timezone shift.
        Assert.Contains("!card.Archived", overdue, StringComparison.Ordinal);
        Assert.Contains("string.CompareOrdinal(DueDatePrefix(card.DueDate),", overdue, StringComparison.Ordinal);
        Assert.Contains("DateTime.UtcNow.ToString(\"yyyy-MM-dd\")", overdue, StringComparison.Ordinal);
        Assert.Contains("< 0", overdue, StringComparison.Ordinal);
        Assert.DoesNotContain("DateTime.Parse", overdue, StringComparison.Ordinal);
        Assert.Contains("dueDate.Length >= 10 ? dueDate.Substring(0, 10) : dueDate", razor, StringComparison.Ordinal);
    }

    [Fact]
    public void Design_is_the_loud_tier_and_other_present_tiers_stay_quiet()
    {
        string razor = page();

        Assert.Contains("@if (!string.IsNullOrWhiteSpace(line.Card.Tier))", razor, StringComparison.Ordinal);
        Assert.Contains("class=\"pill card-tier @(line.Card.Tier == \"design\" ? \"warn\" : \"\")\"",
            razor, StringComparison.Ordinal);
        Assert.Contains("title=\"Tier\">@line.Card.Tier</span>", razor, StringComparison.Ordinal);
        Assert.Contains(".card-chips .card-tier { text-transform: uppercase; letter-spacing: .1em; }",
            stylesheet(), StringComparison.Ordinal);
    }

    [Fact]
    public void Category_chips_use_the_map_and_colour_and_skip_unknown_or_blank_categories()
    {
        string razor = page();
        string lookup = Method(razor, "private IEnumerable<CategoryRow> CategoriesFor(long cardId)");

        Assert.Contains("@foreach (CategoryRow category in CategoriesFor(line.Card.Id))", razor, StringComparison.Ordinal);
        Assert.Contains("_categoryMap.TryGetValue(cardId, out List<long> ids)", lookup, StringComparison.Ordinal);
        Assert.Contains("_categories?.FirstOrDefault(category => category.Id == id && !category.Archived)", lookup, StringComparison.Ordinal);
        Assert.Contains(".Where(category => category != null)", lookup, StringComparison.Ordinal);
        Assert.Contains("@if (!string.IsNullOrWhiteSpace(category.Name))", razor, StringComparison.Ordinal);
        Assert.Contains("string.IsNullOrWhiteSpace(category.Colour) ? \"#8a8579\" : category.Colour",
            razor, StringComparison.Ordinal);
        Assert.Contains(">@category.Name</span>", razor, StringComparison.Ordinal);

        string category = Rule(stylesheet(), @"\.card-chips \.card-category");
        Assert.Contains("color: #ffffff", category, StringComparison.Ordinal);
    }

    [Fact]
    public void Agent_nondefault_engine_and_card_id_remain_visible()
    {
        string razor = page();

        Assert.Contains("class=\"card-id\"", razor, StringComparison.Ordinal);
        Assert.Contains(">#@line.Card.Id</span>", razor, StringComparison.Ordinal);
        Assert.Contains("@if (!string.IsNullOrWhiteSpace(line.Card.AssignedAgentId))", razor, StringComparison.Ordinal);
        Assert.Contains("title=\"Assigned agent\">@line.Card.AssignedAgentId</span>", razor, StringComparison.Ordinal);
        Assert.Contains("!string.IsNullOrWhiteSpace(line.Card.EngineId) && line.Card.EngineId != \"default\"",
            razor, StringComparison.Ordinal);
        Assert.Contains("engine: @line.Card.EngineId", razor, StringComparison.Ordinal);
    }

    [Fact]
    public void Categories_are_loaded_once_per_board_and_cleared_when_the_board_changes()
    {
        string razor = page();
        string load = Method(razor, "private async Task OpenAsync(BoardRow board)");
        string back = Method(razor, "private async Task BackToBoards()");
        string tiles = Between(razor, "<div class=\"col-cards\">", "<div class=\"row col-add\">");

        Assert.Equal(1, Occurrences(razor, "api.ListCategoriesAsync("));
        Assert.Equal(1, Occurrences(razor, "api.CategoryMapAsync("));
        Assert.Contains("_categories = await api.ListCategoriesAsync(board.Slug, includeArchived: true);", load, StringComparison.Ordinal);
        Assert.Contains("_categoryMap = await api.CategoryMapAsync(board.Slug);", load, StringComparison.Ordinal);
        Assert.DoesNotContain("ListCategoriesAsync", tiles, StringComparison.Ordinal);
        Assert.DoesNotContain("CategoryMapAsync", tiles, StringComparison.Ordinal);

        Assert.Contains("_columns = null;", load, StringComparison.Ordinal);
        Assert.Contains("_categories = new List<CategoryRow>();", load, StringComparison.Ordinal);
        Assert.Contains("_categoryMap = new Dictionary<long, List<long>>();", load, StringComparison.Ordinal);
        Assert.Contains("_categories = new List<CategoryRow>();", back, StringComparison.Ordinal);
        Assert.Contains("_categoryMap = new Dictionary<long, List<long>>();", back, StringComparison.Ordinal);
    }

    [Fact]
    public void Absent_values_produce_no_empty_chip_placeholders()
    {
        string razor = page();
        string tiles = Between(razor, "<div class=\"col-cards\">", "<div class=\"row col-add\">");

        Assert.Contains("@if (!string.IsNullOrWhiteSpace(line.Card.DueDate))", tiles, StringComparison.Ordinal);
        Assert.Contains("@if (!string.IsNullOrWhiteSpace(line.Card.AssignedAgentId))", tiles, StringComparison.Ordinal);
        Assert.Contains("@if (!string.IsNullOrWhiteSpace(line.Card.Tier))", tiles, StringComparison.Ordinal);
        Assert.Contains("@if (!string.IsNullOrWhiteSpace(category.Name))", tiles, StringComparison.Ordinal);
        Assert.Contains("@if (!string.IsNullOrWhiteSpace(line.Card.EngineId) && line.Card.EngineId != \"default\")",
            tiles, StringComparison.Ordinal);
    }

    [Fact]
    public void Warning_chips_use_theme_tokens_while_category_chips_keep_white_on_colour_contrast()
    {
        string css = stylesheet();
        string warning = Rule(css, @"\.pill\.warn");
        string category = Rule(css, @"\.card-chips \.card-category");

        // Pale and dark themes already override these tokens; no card-face colour needs a theme fork.
        Assert.Contains("color: var(--warn-text)", warning, StringComparison.Ordinal);
        Assert.Contains("border-color: var(--warn-line)", warning, StringComparison.Ordinal);
        Assert.Contains("background: var(--warn-soft)", warning, StringComparison.Ordinal);
        Assert.Contains("color: #ffffff", category, StringComparison.Ordinal);
        Assert.Contains("border-color: transparent", category, StringComparison.Ordinal);
    }

    private static string page() => Source("src", "ES.Central.Ui", "Pages", "Board.razor");

    private static string stylesheet() => Source("src", "ES.Central.Ui", "wwwroot", "css", "site.css");

    private static string Source(params string[] parts)
    {
        string[] path = new string[parts.Length + 1];
        path[0] = RepoRoot();
        Array.Copy(parts, 0, path, 1, parts.Length);
        return File.ReadAllText(Path.Combine(path));
    }

    /// <summary>An expression-bodied member, from its arrow to the semicolon that ends it.</summary>
    private static string Expression(string source, string signature)
    {
        int signatureAt = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(signatureAt >= 0, $"No expression beginning '{signature}' was found.");
        int start = signatureAt + signature.Length;
        int end = source.IndexOf(';', start);
        Assert.True(end >= 0, $"No semicolon ends '{signature}'.");
        return source.Substring(start, end - start);
    }

    /// <summary>The body of a C# method, found by balancing braces from its signature.</summary>
    private static string Method(string source, string signature)
    {
        int signatureAt = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(signatureAt >= 0, $"No method beginning '{signature}' was found.");
        int opening = source.IndexOf('{', signatureAt + signature.Length);
        Assert.True(opening >= 0, $"No body was found for '{signature}'.");

        int depth = 0;
        for (int i = opening; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            if (source[i] != '}') continue;
            depth--;
            if (depth == 0) return source.Substring(opening, i - opening + 1);
        }

        throw new InvalidDataException($"The body of '{signature}' has unbalanced braces.");
    }

    private static string Between(string source, string start, string end)
    {
        int first = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(first >= 0, $"No '{start}' marker was found.");
        int last = source.IndexOf(end, first + start.Length, StringComparison.Ordinal);
        Assert.True(last >= 0, $"No '{end}' marker follows '{start}'.");
        return source.Substring(first, last - first);
    }

    private static int Occurrences(string source, string value) =>
        Regex.Matches(source, Regex.Escape(value), RegexOptions.CultureInvariant).Count;

    /// <summary>The body of the first rule whose selector matches <paramref name="selector"/>.</summary>
    private static string Rule(string css, string selector)
    {
        Match match = Regex.Match(css, selector + @"\s*\{(?<d>[^}]*)\}", RegexOptions.Singleline);
        Assert.True(match.Success, $"No '{selector}' rule was found in site.css.");
        return match.Groups["d"].Value;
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
            $"Could not find Ecosystem.sln above {AppContext.BaseDirectory}; the card-face contract needs the checkout root.");
    }
}
