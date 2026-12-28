using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using ES.Central.Ui.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// Card #55's category panel as rendered, plus the REST contracts its writes depend on. The board host
/// is an in-memory DispatchProxy: these tests exercise the real Razor handlers without a browser or service.
/// </summary>
public sealed class BoardCategoryManagementTests
{
    [Fact]
    public async Task Empty_board_has_a_readable_empty_state_and_add_form()
    {
        StubBoard host = new();
        host.Categories.Clear();
        (string html, _, _) = await RenderPanelAsync(host);

        Assert.Contains("id=\"board-categories-panel\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"categories-empty\"", html, StringComparison.Ordinal);
        Assert.Contains("No categories on this board yet. Add the first one below.", html, StringComparison.Ordinal);
        Assert.Contains("id=\"category-name\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"category-colour\"", html, StringComparison.Ordinal);
        Assert.Contains("Add category", html, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"categories-list\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Populated_panel_shows_colour_usage_archive_state_and_only_active_filter_choices()
    {
        StubBoard host = new();
        host.Categories.Add(new CategoryRow(2, "Old label", "#abcdef", 3, true));
        (string html, _, _) = await RenderPanelAsync(host);

        Assert.Contains("id=\"categories-list\"", html, StringComparison.Ordinal);
        Assert.Contains("data-category-id=\"1\"", html, StringComparison.Ordinal);
        Assert.Contains("data-category-id=\"2\"", html, StringComparison.Ordinal);
        Assert.Contains("Backend", html, StringComparison.Ordinal);
        Assert.Contains("Old label", html, StringComparison.Ordinal);
        Assert.Contains("background: #336699", html, StringComparison.Ordinal);
        Assert.Contains("1 live card(s)", html, StringComparison.Ordinal);
        Assert.Contains("archived", html, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Restore category Old label\"", html, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Archive category Backend\"", html, StringComparison.Ordinal);

        // Archived rows remain manageable, but are not offered as a new card filter or card-face chip.
        Assert.Contains("<option value=\"1\">Backend</option>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<option value=\"2\">Old label</option>", html, StringComparison.Ordinal);
        Assert.True(host.LastIncludeArchived, "The management panel must read archived rows too.");
    }

    [Theory]
    [InlineData(" ", "#8a6d3b", "non-blank name")]
    [InlineData("Backend", "red", "six-digit hex value")]
    [InlineData("Backend", "#12345", "six-digit hex value")]
    public async Task Invalid_input_is_explained_and_never_reaches_the_host(
        string name, string colour, string expected)
    {
        StubBoard host = new();
        (string html, _, _) = await RenderPanelAsync(host, async page =>
        {
            Set(page, "_categoryName", name);
            Set(page, "_categoryColour", colour);
            await Invoke(page, "SaveCategoryAsync");
        });

        Assert.Contains(expected, html, StringComparison.Ordinal);
        Assert.Equal(0, host.CreateCalls);
        Assert.Equal(0, host.UpdateCalls);
    }

    [Fact]
    public async Task Archive_requires_confirmation_and_keeps_the_service_refusal_visible()
    {
        StubBoard host = new()
        {
            ArchiveError = new InvalidOperationException(
                "category [Backend] is on 1 card(s): [Write UI]. Take it off them first")
        };

        (string html, Board page, _) = await RenderPanelAsync(host, async page =>
        {
            CategoryRow category = host.Categories[0];
            await Invoke(page, "AskArchiveCategory", category);
            Assert.Empty(host.ArchiveCalls);
            await Invoke(page, "ConfirmArchiveCategoryAsync");
        });

        Assert.Equal(new[] { true }, host.ArchiveCalls);
        Assert.Contains("Archive category", html, StringComparison.Ordinal);
        Assert.Contains("category [Backend] is on 1 card(s): [Write UI]. Take it off them first",
            html, StringComparison.Ordinal);
        Assert.NotNull(Get(page, "_pendingCategoryArchive"));
    }

    [Fact]
    public async Task Create_edit_archive_and_restore_call_the_host_then_reload_the_board()
    {
        StubBoard host = new();
        (string html, _, _) = await RenderPanelAsync(host, async page =>
        {
            Set(page, "_categoryName", "  New label  ");
            Set(page, "_categoryColour", "#A1b2C3");
            await Invoke(page, "SaveCategoryAsync");

            CategoryRow existing = host.Categories[0];
            await Invoke(page, "StartEditCategory", existing);
            Set(page, "_categoryName", "Renamed");
            Set(page, "_categoryColour", "#010203");
            await Invoke(page, "SaveCategoryAsync");

            await Invoke(page, "AskArchiveCategory", existing);
            await Invoke(page, "ConfirmArchiveCategoryAsync");
            await Invoke(page, "SetCategoryArchivedAsync", existing, false);
        });

        Assert.Equal(1, host.CreateCalls);
        Assert.Equal(("demo", "New label", "#A1b2C3"), host.Created);
        Assert.Equal(1, host.UpdateCalls);
        Assert.Equal((1L, "Renamed", "#010203", 4), host.Updated);
        Assert.Equal(new[] { true, false }, host.ArchiveCalls);
        Assert.True(host.CategoryReads >= 5, "Every successful write must reload categories and card state.");
        Assert.Contains("Add category", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Host_uses_the_service_routes_versions_and_complete_category_rows()
    {
        string api = Source("src", "ES.Web.Central", "Harness", "BoardApi.cs");
        string create = Between(api, "public async Task<CategoryRow> CreateCategoryAsync", "public async Task UpdateCategoryAsync");
        string update = Between(api, "public async Task UpdateCategoryAsync", "public async Task SetCategoryArchivedAsync");
        string archive = Between(api, "public async Task SetCategoryArchivedAsync", "public async Task<CardRow> CreateCardAsync");
        string list = Between(api, "public async Task<List<CategoryRow>> ListCategoriesAsync", "public async Task<CategoryRow> CreateCategoryAsync");
        string map = Between(api, "private static CategoryRow Category(JsonElement e)", "private static CardRow Card(JsonElement e)");

        Assert.Contains("HttpMethod.Post", create, StringComparison.Ordinal);
        Assert.Contains("/api/v1/boards/{Uri.EscapeDataString(slug)}/categories", create, StringComparison.Ordinal);
        Assert.Contains("Guard(null)", create, StringComparison.Ordinal);
        Assert.Contains("HttpMethod.Patch", update, StringComparison.Ordinal);
        Assert.Contains("/api/v1/categories/{category.Id}", update, StringComparison.Ordinal);
        Assert.Contains("Guard(category.Version)", update, StringComparison.Ordinal);
        Assert.Contains("(archived ? \"archive\" : \"restore\")", archive, StringComparison.Ordinal);
        Assert.Contains("Guard(category.Version)", archive, StringComparison.Ordinal);
        Assert.Contains("includeArchived={(includeArchived ? \"true\" : \"false\")}", list, StringComparison.Ordinal);
        Assert.Contains("(int)Long(e, \"version\")", map, StringComparison.Ordinal);
        Assert.Contains("Text(e, \"archivedAt\") != null", map, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ rendering

    private static async Task<(string Html, Board Page, StubBoard Host)> RenderPanelAsync(
        StubBoard host, Func<Board, Task> action = null)
    {
        ICentralHost central = DispatchProxy.Create<ICentralHost, StubCentralHost>();
        ((StubCentralHost)central).Board = host;
        CapturingActivator activator = new();
        ServiceCollection services = new();
        services.AddSingleton(central);
        services.AddSingleton<IComponentActivator>(activator);
        services.AddSingleton<NavigationManager>(_ => new StubNavigationManager());
        services.AddSingleton<IJSRuntime, StubJs>();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent output = await renderer.RenderComponentAsync<Board>();
            await output.QuiescenceTask;
            Board page = Assert.IsType<Board>(activator.Instance);

            await Invoke(page, "OpenAsync", host.Board);
            await Invoke(page, "ToggleCategories");
            if (action != null) await action(page);

            // Reflection-invoked handlers are not Blazor event callbacks, so request the same redraw explicitly.
            MethodInfo redraw = typeof(ComponentBase).GetMethod("StateHasChanged",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(redraw);
            redraw.Invoke(page, null);
            await output.QuiescenceTask;

            // Static HtmlRenderer separates adjacent dynamic text nodes with comments; they are not page text.
            string html = Regex.Replace(output.ToHtmlString(), "<!--.*?-->", string.Empty,
                RegexOptions.Singleline | RegexOptions.CultureInvariant);
            return (WebUtility.HtmlDecode(html), page, host);
        });
    }

    private static async Task Invoke(Board page, string name, params object[] args)
    {
        MethodInfo method = typeof(Board).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        if (method.Invoke(page, args) is Task task) await task;
    }

    private static void Set(Board page, string name, object value) =>
        typeof(Board).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, value);

    private static object Get(Board page, string name) =>
        typeof(Board).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page);

    private sealed class CapturingActivator : IComponentActivator
    {
        public IComponent Instance { get; private set; }

        public IComponent CreateInstance(Type componentType)
        {
            IComponent component = (IComponent)Activator.CreateInstance(componentType);
            if (componentType == typeof(Board)) Instance = component;
            return component;
        }
    }

    // ------------------------------------------------------------------ in-memory hosts

    public class StubCentralHost : DispatchProxy
    {
        public StubBoard Board { get; set; }

        protected override object Invoke(MethodInfo targetMethod, object[] args)
        {
            switch (targetMethod.Name)
            {
                case nameof(ICentralHost.Active):
                    return new ConsoleService { Id = "board", Label = "Board", Host = "localhost", Port = 59796 };
                case nameof(ICentralHost.Services):
                    return new List<ConsoleService>
                    {
                        new() { Id = "board", Label = "Board", Host = "localhost", Port = 59796 }
                    };
                case nameof(ICentralHost.OpenBoard):
                    return Board.Proxy;
                case nameof(ICentralHost.ReadBoardToken):
                    return new BoardTokenStatus(false, null, null, null, "test board needs no token");
                default:
                    throw new NotSupportedException("Unexpected ICentralHost call: " + targetMethod.Name);
            }
        }
    }

    /// <summary>Owns the fake's state; the generated interface proxy below delegates to this one object.</summary>
    public sealed class StubBoard
    {
        public StubBoard()
        {
            Proxy = DispatchProxy.Create<IBoardHost, BoardProxy>();
            ((BoardProxy)(object)Proxy).State = this;
        }

        public IBoardHost Proxy { get; }
        public BoardRow Board { get; } = new(1, "demo", "Demo", "", 1, false);
        public List<CategoryRow> Categories { get; } = new() { new(1, "Backend", "#336699", 4, false) };
        public List<CardRow> Cards { get; } = new()
        {
            new(10, 1, 1, "Write UI", "", "", "default", "", 0, 1, false, null)
        };
        public Dictionary<long, List<long>> Map { get; } = new() { [10] = new List<long> { 1 } };
        public Exception ArchiveError { get; set; }
        public int CreateCalls { get; set; }
        public int UpdateCalls { get; set; }
        public int CategoryReads { get; set; }
        public bool LastIncludeArchived { get; set; }
        public List<bool> ArchiveCalls { get; } = new();
        public (string Slug, string Name, string Colour) Created { get; set; }
        public (long Id, string Name, string Colour, int Version) Updated { get; set; }
    }

    public class BoardProxy : DispatchProxy
    {
        public StubBoard State { get; set; }

        protected override object Invoke(MethodInfo targetMethod, object[] args)
        {
            switch (targetMethod.Name)
            {
                case nameof(IBoardHost.ListBoardsAsync):
                    return Task.FromResult(new List<BoardRow> { State.Board });
                case nameof(IBoardHost.ListCardsAsync):
                    return Task.FromResult(State.Cards.ToList());
                case nameof(IBoardHost.ListColumnsAsync):
                    return Task.FromResult(new List<ColumnRow> { new(1, 1, "Backlog", 0, 1, false) });
                case nameof(IBoardHost.ListCategoriesAsync):
                    State.CategoryReads++;
                    State.LastIncludeArchived = args.Length > 1 && args[1] is bool include && include;
                    return Task.FromResult(State.Categories.ToList());
                case nameof(IBoardHost.CategoryMapAsync):
                    return Task.FromResult(State.Map);
                case nameof(IBoardHost.GetBurnAsync):
                    return Task.FromResult((false, (BurnRow)null, 0L));
                case nameof(IBoardHost.ListEnginesAsync):
                    return Task.FromResult(new List<BoardEngineRow>
                    {
                        new("default", "this engine", "localhost:9797", true, true)
                    });
                case nameof(IBoardHost.ListAssignableAsync):
                    return Task.FromResult((true, new List<string>(), false));
                case nameof(IBoardHost.CreateCategoryAsync):
                    State.CreateCalls++;
                    State.Created = ((string)args[0], (string)args[1], (string)args[2]);
                    return Task.FromResult(new CategoryRow(99, State.Created.Name, State.Created.Colour, 1, false));
                case nameof(IBoardHost.UpdateCategoryAsync):
                    State.UpdateCalls++;
                    var category = (CategoryRow)args[0];
                    State.Updated = (category.Id, (string)args[1], (string)args[2], category.Version);
                    return Task.CompletedTask;
                case nameof(IBoardHost.SetCategoryArchivedAsync):
                    State.ArchiveCalls.Add((bool)args[1]);
                    return State.ArchiveError == null ? Task.CompletedTask : Task.FromException(State.ArchiveError);
                case nameof(IDisposable.Dispose):
                    return null;
                default:
                    throw new NotSupportedException("Unexpected IBoardHost call: " + targetMethod.Name);
            }
        }
    }

    private sealed class StubNavigationManager : NavigationManager
    {
        public StubNavigationManager() => Initialize("http://localhost/", "http://localhost/board");
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    private sealed class StubJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object[] args) => default;
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken,
            object[] args) => default;
    }

    // ------------------------------------------------------------------ source helpers

    private static string Source(params string[] parts)
    {
        DirectoryInfo directory = new(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Ecosystem.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(new[] { directory.FullName }.Concat(parts).ToArray()));
    }

    private static string Between(string source, string start, string end)
    {
        int first = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(first >= 0, $"No '{start}' marker was found.");
        int last = source.IndexOf(end, first + start.Length, StringComparison.Ordinal);
        Assert.True(last >= 0, $"No '{end}' marker follows '{start}'.");
        return source.Substring(first, last - first);
    }
}
