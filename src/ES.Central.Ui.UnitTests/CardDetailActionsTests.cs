using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// Card #54 puts moving and permanent deletion in the card editor. There is no browser or bUnit in
/// this project, so these contracts pin the Razor handlers and guards, and the existing host's
/// version/refusal behaviour, directly against their source.
/// </summary>
public sealed class CardDetailActionsTests
{
    [Fact]
    public void Header_and_action_hierarchy_show_the_whole_card_and_keep_archive_secondary()
    {
        string razor = Detail();

        Assert.Contains("<h2 style=\"margin:0\">Card #@CardId</h2>", razor, StringComparison.Ordinal);
        Assert.Contains("<h3 class=\"card-detail-title\">@_detail.Card.Title</h3>", razor, StringComparison.Ordinal);
        Assert.Contains("v@(_detail.Card.Version)", razor, StringComparison.Ordinal);
        Assert.Contains("<span class=\"pill off\">archived</span>", razor, StringComparison.Ordinal);
        Assert.Contains("<span class=\"pill\">active</span>", razor, StringComparison.Ordinal);
        Assert.Contains("in @_columnName", razor, StringComparison.Ordinal);

        string save = Button(razor, "@(_busy ? \"Working…\" : \"Save card\")");
        Assert.Contains("class=\"btn primary\"", save, StringComparison.Ordinal);
        Assert.Contains("@onclick=\"SaveAsync\"", save, StringComparison.Ordinal);
        Assert.Contains("class=\"btn ghost\" @onclick=\"() => SetArchivedAsync(false)\"", razor, StringComparison.Ordinal);
        Assert.Contains("class=\"btn ghost\" @onclick=\"() => SetArchivedAsync(true)\"", razor, StringComparison.Ordinal);
        Assert.Contains("class=\"danger-strip card-detail-delete\"", razor, StringComparison.Ordinal);
    }

    [Fact]
    public void Column_picker_uses_the_single_loaded_list_and_disables_archived_cards_and_destinations()
    {
        string razor = Detail();
        string picker = Between(razor, "<select id=\"card-detail-column\"", "</select>");
        string load = Method(razor, "private async Task LoadAsync()");

        Assert.Contains("value=\"@_columnId\"", picker, StringComparison.Ordinal);
        Assert.Contains("@onchange=\"MoveCardAsync\"", picker, StringComparison.Ordinal);
        Assert.Contains("disabled=\"@(_busy || _detail.Card.Archived)\"", picker, StringComparison.Ordinal);
        Assert.Contains("Restore this card before moving it", picker, StringComparison.Ordinal);
        Assert.Contains("Archived card — restore it to move", razor, StringComparison.Ordinal);
        Assert.Contains("@foreach (ColumnRow column in _columns)", picker, StringComparison.Ordinal);
        Assert.Contains("<option value=\"@column.Id\"", picker, StringComparison.Ordinal);
        Assert.Contains("disabled=\"@(column.Archived && column.Id != _detail.Card.ColumnId)\"", picker,
            StringComparison.Ordinal);
        Assert.Contains("@column.Name", picker, StringComparison.Ordinal);

        Assert.Single(Regex.Matches(load, Regex.Escape("ListColumnsAsync(BoardSlug, includeArchived: true)")));
        Assert.Contains("_columns = await api.ListColumnsAsync(BoardSlug, includeArchived: true);", load,
            StringComparison.Ordinal);
        Assert.Contains("SyncColumn();", load, StringComparison.Ordinal);
    }

    [Fact]
    public void Column_choice_moves_immediately_with_the_card_and_null_position_then_notifies_and_closes()
    {
        string razor = Detail();
        string move = Method(razor, "private async Task MoveCardAsync(ChangeEventArgs args)");
        string run = Method(razor, "private async Task<bool> RunAsync(string what, Func<IBoardHost, Task> action)");
        string api = Source("src", "ES.Web.Central", "Harness", "BoardApi.cs");
        string apiMove = Method(api, "public async Task MoveCardAsync(CardRow card, long columnId, long? position)");

        Assert.Contains("Moves immediately and closes; Save field edits first.", razor, StringComparison.Ordinal);
        Assert.Contains("columnId == _detail.Card.ColumnId", move, StringComparison.Ordinal);
        Assert.Contains("_detail.Card.Archived", move, StringComparison.Ordinal);
        Assert.Contains("if (column == null || column.Archived) return;", move, StringComparison.Ordinal);
        Assert.Contains("api.MoveCardAsync(_detail.Card, columnId, null)", move, StringComparison.Ordinal);
        Assert.Contains("bool moved = await RunAsync(\"Move card\"", move, StringComparison.Ordinal);
        Assert.Contains("if (moved) await CloseAsync();", move, StringComparison.Ordinal);
        Assert.Contains("if (OnChanged.HasDelegate) await OnChanged.InvokeAsync();", run, StringComparison.Ordinal);
        Assert.Contains("return true;", run, StringComparison.Ordinal);
        Assert.Contains("return false;", run, StringComparison.Ordinal);

        // The existing host, not a new UI-side version rule, puts the card version in If-Match.
        Assert.Contains("Guard(card.Version)", apiMove, StringComparison.Ordinal);
        Assert.Contains("headers.Add((\"If-Match\", version.Value.ToString()));", api, StringComparison.Ordinal);
    }

    [Fact]
    public void Delete_uses_the_board_rows_typed_id_guard_in_markup_and_in_the_handler()
    {
        string razor = Detail();
        string board = Source("src", "ES.Central.Ui", "Pages", "Board.razor");
        string boardGuard = Property(board, "private bool ConfirmMatches =>");
        string detailGuard = Property(razor, "private bool ConfirmMatches =>");
        string delete = Method(razor, "private async Task DeleteCardAsync()");
        string button = Button(razor, "Delete permanently");

        Assert.Contains("string.Equals(_confirmText?.Trim(), _pending.Confirm, StringComparison.OrdinalIgnoreCase)",
            boardGuard, StringComparison.Ordinal);
        Assert.Contains("string.Equals(_confirmText?.Trim(), CardId.ToString(CultureInfo.InvariantCulture),",
            detailGuard, StringComparison.Ordinal);
        Assert.Contains("StringComparison.OrdinalIgnoreCase", detailGuard, StringComparison.Ordinal);
        Assert.Contains("disabled=\"@(_busy || !ConfirmMatches)\"", button, StringComparison.Ordinal);
        Assert.Contains("@onclick=\"DeleteCardAsync\"", button, StringComparison.Ordinal);
        Assert.Contains("type <span class=\"mono\">@CardId</span> to confirm", razor, StringComparison.Ordinal);
        Assert.Contains("@oninput=\"e => _confirmText = e.Value?.ToString() ?? string.Empty\"", razor,
            StringComparison.Ordinal);
        Assert.Contains("if (_detail == null || !ConfirmMatches) return;", delete, StringComparison.Ordinal);
    }

    [Fact]
    public void Delete_passes_the_card_and_its_id_and_only_closes_after_success()
    {
        string razor = Detail();
        string delete = Method(razor, "private async Task DeleteCardAsync()");
        string run = Method(razor, "private async Task<bool> RunAsync(string what, Func<IBoardHost, Task> action)");
        string api = Source("src", "ES.Web.Central", "Harness", "BoardApi.cs");
        string apiDelete = Method(api, "public async Task DeleteCardAsync(CardRow card, string confirm)");

        Assert.Contains("CardRow card = _detail.Card;", delete, StringComparison.Ordinal);
        Assert.Contains("string confirm = card.Id.ToString(CultureInfo.InvariantCulture);", delete,
            StringComparison.Ordinal);
        Assert.Contains("api.DeleteCardAsync(card, confirm)", delete, StringComparison.Ordinal);
        Assert.Contains("if (await RunAsync(\"Delete card\"", delete, StringComparison.Ordinal);
        Assert.Contains("await CloseAsync();", delete, StringComparison.Ordinal);
        Assert.Contains("$\"/api/v1/cards/{card.Id}?confirm={Uri.EscapeDataString(confirm)}\"", apiDelete,
            StringComparison.Ordinal);

        // A refusal remains visible and returns false, so neither success callback nor close can run.
        Assert.Contains("_error = $\"{what} failed: {Short(exc)}\";", run, StringComparison.Ordinal);
        Assert.Contains("return false;", run, StringComparison.Ordinal);
        Assert.Contains("<div class=\"notice bad\">@_error</div>", razor, StringComparison.Ordinal);
    }

    [Fact]
    public void Move_and_delete_refusals_keep_the_editor_open_and_show_the_service_sentence()
    {
        string razor = Detail();
        string move = Method(razor, "private async Task MoveCardAsync(ChangeEventArgs args)");
        string delete = Method(razor, "private async Task DeleteCardAsync()");
        string run = Method(razor, "private async Task<bool> RunAsync(string what, Func<IBoardHost, Task> action)");
        string endpoint = Source("src", "ES.Web.Central", "Harness", "JsonEndpoint.cs");
        string describe = Method(endpoint, "private static string Describe(HttpResponseMessage response, string payload, string what)");

        Assert.Contains("if (moved) await CloseAsync();", move, StringComparison.Ordinal);
        Assert.DoesNotContain("await CloseAsync();\n        }\n\n    private void AskDeleteCard", move,
            StringComparison.Ordinal);
        Assert.Contains("if (await RunAsync(\"Delete card\"", delete, StringComparison.Ordinal);
        Assert.Contains("return false;", run, StringComparison.Ordinal);
        Assert.Contains("Short(exc)", run, StringComparison.Ordinal);
        Assert.Contains("exc.Message", Between(razor, "private static string Short(Exception exc) =>", ";"),
            StringComparison.Ordinal);
        Assert.Contains("detail = value.GetString();", describe, StringComparison.Ordinal);
        Assert.Contains("$\"{what}: HTTP {(int)response.StatusCode} — {detail}\"", describe,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Primary_and_separate_danger_styles_are_present()
    {
        string css = Source("src", "ES.Central.Ui", "wwwroot", "css", "site.css");

        Assert.Contains("background: var(--accent)", Rule(css, @"\.btn\.primary"), StringComparison.Ordinal);
        Assert.Contains("flex-wrap: wrap", Rule(css, @"\.card-detail-column, \.card-detail-actions, \.card-detail-delete \.row"),
            StringComparison.Ordinal);
        Assert.Contains("border: 1px solid var(--bad, #b3261e)", Rule(css, @"\.danger-strip"),
            StringComparison.Ordinal);
    }

    private static string Detail() => Source("src", "ES.Central.Ui", "CardDetail.razor");

    private static string Button(string source, string label)
    {
        // Quoted Razor attributes can contain '>'; match them as units rather than stopping at it.
        const string attribute = "(?:\\\"[^\\\"]*\\\"|'[^']*'|[^>\\\"'])*";
        Match match = Regex.Match(source,
            "<button\\b" + attribute + ">\\s*" + Regex.Escape(label) + @"\s*</button>",
            RegexOptions.Singleline);
        Assert.True(match.Success, $"No button labelled '{label}' was found.");
        return match.Value;
    }

    private static string Between(string source, string start, string end)
    {
        int first = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(first >= 0, $"No '{start}' marker was found.");
        int last = source.IndexOf(end, first + start.Length, StringComparison.Ordinal);
        Assert.True(last >= 0, $"No '{end}' marker follows '{start}'.");
        return source.Substring(first, last - first);
    }

    /// <summary>
    /// A C# member body, including expression-bodied members. Braces inside strings and interpolated
    /// route holes are skipped, so BoardApi's $"/cards/{card.Id}" cannot end the body early.
    /// </summary>
    private static string Method(string source, string signature)
    {
        int signatureAt = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(signatureAt >= 0, $"No method beginning '{signature}' was found.");

        int expression = source.IndexOf("=>", signatureAt + signature.Length, StringComparison.Ordinal);
        int opening = source.IndexOf('{', signatureAt + signature.Length);
        int semicolon = source.IndexOf(';', signatureAt + signature.Length);
        if (expression >= 0 && (opening < 0 || expression < opening) && (semicolon < 0 || expression < semicolon))
            return Between(source, signature, ";");

        Assert.True(opening >= 0, $"No body was found for '{signature}'.");
        int depth = 0;
        bool inString = false;
        bool verbatim = false;
        bool escaped = false;

        for (int i = opening; i < source.Length; i++)
        {
            char current = source[i];
            if (inString)
            {
                if (escaped) { escaped = false; continue; }
                if (current == '\\' && !verbatim) { escaped = true; continue; }
                if (current == '"')
                {
                    if (verbatim && i + 1 < source.Length && source[i + 1] == '"') { i++; continue; }
                    inString = false;
                }
                continue;
            }

            if (current == '"')
            {
                inString = true;
                verbatim = i > 0 && source[i - 1] == '@';
                continue;
            }
            if (current == '{') depth++;
            if (current != '}') continue;
            depth--;
            if (depth == 0) return source.Substring(opening, i - opening + 1);
        }

        throw new InvalidDataException($"The body of '{signature}' has unbalanced braces.");
    }

    private static string Property(string source, string signature) =>
        Between(source, signature, ";");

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
            $"Could not find Ecosystem.sln above {AppContext.BaseDirectory}; the card-action contract needs the checkout root.");
    }
}
