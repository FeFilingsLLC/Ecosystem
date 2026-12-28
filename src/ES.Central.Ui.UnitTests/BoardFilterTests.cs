using System;
using System.IO;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// Card #53's board filters are view state: labelled controls narrow the tiles without changing the
/// unfiltered groups used by card actions and the burn panel. As with the other board contracts, the
/// source is asserted because this project has no browser-based component test host.
/// </summary>
public sealed class BoardFilterTests
{
    [Fact]
    public void Filter_bar_has_labelled_search_agent_category_overdue_and_clear_controls()
    {
        string razor = Page();

        Assert.Contains("<label class=\"lbl\" for=\"board-card-search\">Search</label>", razor, StringComparison.Ordinal);
        Assert.Contains("id=\"board-card-search\" type=\"search\"", razor, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Search cards by title or description\"", razor, StringComparison.Ordinal);
        Assert.Contains("@oninput=\"SearchCards\"", razor, StringComparison.Ordinal);

        Assert.Contains("<label class=\"lbl\" for=\"board-agent-filter\">Agent</label>", razor, StringComparison.Ordinal);
        Assert.Contains("id=\"board-agent-filter\"", razor, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Filter cards by agent\"", razor, StringComparison.Ordinal);
        Assert.Contains("@onchange=\"ChangeAgentFilterAsync\"", razor, StringComparison.Ordinal);

        Assert.Contains("<label class=\"lbl\" for=\"board-category-filter\">Category</label>", razor, StringComparison.Ordinal);
        Assert.Contains("id=\"board-category-filter\"", razor, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Filter cards by category\"", razor, StringComparison.Ordinal);
        Assert.Contains("@onchange=\"ChangeCategoryFilterAsync\"", razor, StringComparison.Ordinal);

        Assert.Contains("aria-label=\"Overdue only\"", razor, StringComparison.Ordinal);
        Assert.Contains("@onchange=\"ChangeOverdueFilterAsync\"", razor, StringComparison.Ordinal);
        Assert.Contains("> overdue only", razor, StringComparison.Ordinal);
        Assert.Contains("title=\"Clear all card view filters\" aria-label=\"Clear card filters\">Clear</button>",
            razor, StringComparison.Ordinal);
        Assert.Contains("@onclick=\"ClearFiltersAsync\"", razor, StringComparison.Ordinal);
        Assert.Contains("checked=\"@_showArchived\" @onchange=\"ToggleArchivedAsync\"", razor, StringComparison.Ordinal);
    }

    [Fact]
    public void Search_narrows_titles_and_descriptions_without_a_service_query_parameter()
    {
        string razor = Page();
        string search = Method(razor, "private bool MatchesSearch(CardRow card)");

        Assert.Contains("card.Title?.Contains(_filterSearch, StringComparison.OrdinalIgnoreCase)", search, StringComparison.Ordinal);
        Assert.Contains("card.Description?.Contains(_filterSearch, StringComparison.OrdinalIgnoreCase)", search, StringComparison.Ordinal);
        Assert.Contains("group.Cards.Where(line => serviceIds.Contains(line.Card.Id) && MatchesSearch(line.Card))",
            razor, StringComparison.Ordinal);
        Assert.DoesNotContain("q=", Api(), StringComparison.Ordinal);
    }

    [Fact]
    public void Agent_category_and_overdue_filters_use_the_existing_service_parameters()
    {
        string razor = Page();
        string load = Method(razor, "private async Task<List<CardRow>> ListServiceFilteredCardsAsync(IBoardHost api, string slug)");

        Assert.Contains("assignedAgentId: string.IsNullOrWhiteSpace(_filterAgent) ? null : _filterAgent",
            load, StringComparison.Ordinal);
        Assert.Contains("categoryId: _filterCategoryId", load, StringComparison.Ordinal);
        Assert.Contains("overdue: _filterOverdue ? true : null", load, StringComparison.Ordinal);
        Assert.Contains("await OpenAsync(_board);", Method(razor, "private async Task ChangeAgentFilterAsync(ChangeEventArgs args)"),
            StringComparison.Ordinal);
        Assert.Contains("await OpenAsync(_board);", Method(razor, "private async Task ChangeCategoryFilterAsync(ChangeEventArgs args)"),
            StringComparison.Ordinal);
        Assert.Contains("await OpenAsync(_board);", Method(razor, "private async Task ChangeOverdueFilterAsync(ChangeEventArgs args)"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Count_and_column_empty_states_make_filtered_work_visible()
    {
        string razor = Page();

        Assert.Contains("showing @VisibleCardCount of @_allCards.Count cards", razor, StringComparison.Ordinal);
        Assert.Contains("role=\"status\" aria-live=\"polite\"", razor, StringComparison.Ordinal);
        Assert.Contains("@visibleCards.Count/@group.Cards.Count", razor, StringComparison.Ordinal);
        Assert.Contains("@if (visibleCards.Count == 0)", razor, StringComparison.Ordinal);
        Assert.Contains("No cards match the current view filters.", razor, StringComparison.Ordinal);
        Assert.Contains("@foreach (CardLine line in visibleCards)", razor, StringComparison.Ordinal);
    }

    [Fact]
    public void Clear_and_board_switch_reset_every_filter()
    {
        string razor = Page();
        string reset = Method(razor, "private void ResetFilters()");
        string open = Method(razor, "private async Task OpenAsync(BoardRow board)");
        string back = Method(razor, "private async Task BackToBoards()");
        string clear = Method(razor, "private async Task ClearFiltersAsync()");

        Assert.Contains("_filterSearch = string.Empty;", reset, StringComparison.Ordinal);
        Assert.Contains("_filterAgent = string.Empty;", reset, StringComparison.Ordinal);
        Assert.Contains("_filterCategoryId = null;", reset, StringComparison.Ordinal);
        Assert.Contains("_filterOverdue = false;", reset, StringComparison.Ordinal);
        Assert.Contains("if (_board == null || _board.Id != board.Id) ResetFilters();", open, StringComparison.Ordinal);
        Assert.Contains("ResetFilters();", back, StringComparison.Ordinal);
        Assert.Contains("ResetFilters();", clear, StringComparison.Ordinal);
    }

    [Fact]
    public void Filtering_keeps_unfiltered_groups_for_actions_and_burn_columns()
    {
        string razor = Page();
        string open = Method(razor, "private async Task OpenAsync(BoardRow board)");

        Assert.Contains("_allCards.Where(c => c.ColumnId == column.Id)", open, StringComparison.Ordinal);
        Assert.Contains("Columns=\"_columns.Select(g => g.Column).ToList()\"", razor, StringComparison.Ordinal);
        Assert.Contains("View filters only — cards and burn columns are not changed.", razor, StringComparison.Ordinal);
        Assert.DoesNotContain("_serviceFilteredCards.Where(c => c.ColumnId == column.Id)", open, StringComparison.Ordinal);
    }

    [Fact]
    public void Board_host_and_url_builder_keep_defaults_and_encode_every_supported_filter()
    {
        const string signature = "ListCardsAsync(string slug, bool includeArchived = false,";
        string host = Source("src", "ES.Central.Ui", "IBoardHost.cs");
        string api = Api();

        Assert.Contains(signature, host, StringComparison.Ordinal);
        Assert.Contains(signature, api, StringComparison.Ordinal);
        Assert.Contains("long? columnId = null, string assignedAgentId = null,", host, StringComparison.Ordinal);
        Assert.Contains("long? categoryId = null, bool? overdue = null", host, StringComparison.Ordinal);

        Assert.Contains("var query = new List<string> { $\"includeArchived={(includeArchived ? \"true\" : \"false\")}\" };",
            api, StringComparison.Ordinal);
        Assert.Contains("if (columnId.HasValue) query.Add($\"columnId={columnId.Value}\");", api, StringComparison.Ordinal);
        Assert.Contains("query.Add($\"assignedAgentId={Uri.EscapeDataString(assignedAgentId)}\");", api, StringComparison.Ordinal);
        Assert.Contains("if (categoryId.HasValue) query.Add($\"categoryId={categoryId.Value}\");", api, StringComparison.Ordinal);
        Assert.Contains("query.Add($\"overdue={(overdue.Value ? \"true\" : \"false\")}\");", api, StringComparison.Ordinal);
        Assert.Contains("/cards?{string.Join(\"&\", query)}", api, StringComparison.Ordinal);
    }

    private static string Page() => Source("src", "ES.Central.Ui", "Pages", "Board.razor");

    private static string Api() => Source("src", "ES.Web.Central", "Harness", "BoardApi.cs");

    private static string Source(params string[] parts)
    {
        string[] path = new string[parts.Length + 1];
        path[0] = RepoRoot();
        Array.Copy(parts, 0, path, 1, parts.Length);
        return File.ReadAllText(Path.Combine(path));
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
            $"Could not find Ecosystem.sln above {AppContext.BaseDirectory}; the filter contract needs the checkout root.");
    }
}
