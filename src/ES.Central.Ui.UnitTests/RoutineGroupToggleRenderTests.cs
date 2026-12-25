using System.Collections.Generic;
using System.Threading.Tasks;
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
/// The routine group toggle AS RENDERED (issue #81). RoutineGroupCollapseTests covers the key rules on their own;
/// this asserts what the page actually puts in the markup, which is where an aria value either survives or does
/// not, plus the drawing rule that decides which grids a closed key leaves out.
/// </summary>
public sealed class RoutineGroupToggleRenderTests
{
    /// <summary>
    /// ⚠️ aria-expanded HAS TO BE A STRING WITH A VALUE. Passing the bool sends Razor to its boolean-attribute
    /// overload: open renders the attribute with no value at all, closed drops it entirely — so the collapse state
    /// would never be announced either way. That is invisible when reading the markup by eye, which is why it is
    /// asserted here rather than argued about.
    /// </summary>
    [Fact]
    public async Task An_open_group_announces_its_state_and_draws_its_cards()
    {
        string html = await RenderAsync();

        Assert.Contains("routine-group-toggle", html);

        // The value, not a bare attribute name.
        Assert.Contains("aria-expanded=\"true\"", html);
        Assert.Contains("aria-controls=\"routine-grid-", html);

        // The grid's id is the one the toggle points at, and the cards are drawn inside it.
        Assert.Contains("<div class=\"routine-grid\" id=\"routine-grid-", html);
        Assert.Contains("routine-card", html);
        Assert.Contains("Nightly sweep", html);
    }

    private static async Task<string> RenderAsync()
    {
        ServiceCollection services = new();
        services.AddSingleton<IRoutineHost>(new StubRoutineHost());
        services.AddSingleton<NavigationManager>(_ => new StubNavigationManager());
        services.AddSingleton<IJSRuntime, StubJs>();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent output = await renderer.RenderComponentAsync<Routines>();

            // LoadAsync fills the grids after the first render pass; settle before reading the markup.
            await output.QuiescenceTask;

            return output.ToHtmlString();
        });
    }

    /// <summary>
    /// The rendering rule as arithmetic rather than as markup: one grid per group, drawn only while its key is
    /// open. HtmlRenderer cannot fire a click (FindElements/ClickAsync are not in the referenced packages), so
    /// the collapsed half of the behaviour is asserted through the same predicate the page renders with.
    /// </summary>
    [Fact]
    public void Closing_one_key_leaves_the_other_group_s_drawn()
    {
        // What the page would draw for two groups — Ungrouped first, then nightly — under one closed key.
        List<(string Key, int Rows)> grids = new()
        {
            (RoutineGroupCollapse.KeyOf("", isUngrouped: true), 1),
            (RoutineGroupCollapse.KeyOf("nightly", isUngrouped: false), 2),
        };

        HashSet<string> collapsed = new(StringComparer.OrdinalIgnoreCase);
        RoutineGroupCollapse.Toggle(collapsed, RoutineGroupCollapse.KeyOf("nightly", isUngrouped: false));

        List<(string Key, int Rows)> drawn = grids.Where(g => !RoutineGroupCollapse.IsCollapsed(collapsed, g.Key)).ToList();

        Assert.Single(drawn);
        Assert.Equal(RoutineGroupCollapse.KeyOf("", isUngrouped: true), drawn[0].Key);
    }

    /// <summary>The manager this page reads: one named group, plus routines filed under nothing.</summary>
    private sealed class StubRoutineHost : IRoutineHost
    {
        public string Endpoint => "localhost:0";

        public Task<List<RoutineRow>> ListAsync() => Task.FromResult(new List<RoutineRow>
        {
            Row("r1", "Nightly sweep", "nightly"),
            Row("r2", "Weekly digest", "nightly"),
            Row("r3", "Unfiled job"),
        });

        private static RoutineRow Row(string id, string name, params string[] groups) =>
            new(id, name, "", true, "schedule", true, null, 1, "0 2 * * *", "", false, "",
                new List<string>(groups));

        public Task<RoutineRow> GetAsync(string id) => Task.FromResult((RoutineRow)null);
        public Task<List<RoutineTaskRow>> TasksAsync(string id) => Task.FromResult(new List<RoutineTaskRow>());
        public Task<List<RoutineRunRow>> RunsAsync(int limit = 50) => Task.FromResult(new List<RoutineRunRow>());
        public Task<RoutineRunDetailRow> GetRunAsync(string runId) => Task.FromResult((RoutineRunDetailRow)null);
        public Task<RoutineRunLogRow> RunLogAsync(string runId) => Task.FromResult(new RoutineRunLogRow(false, new List<string>(), ""));
        public Task DeleteRunAsync(string runId) => Task.CompletedTask;
        public Task DeleteRoutineAsync(string id) => Task.CompletedTask;

        public Task<List<RoutineGroupRow>> GroupsAsync() => Task.FromResult(new List<RoutineGroupRow>
        {
            new("nightly", new List<string> { "r1", "r2" }),
        });

        public Task SetGroupsAsync(string id, List<string> groups, bool remove) => Task.CompletedTask;
        public Task<List<string>> HandlersAsync() => Task.FromResult(new List<string>());
        public Task TriggerAsync(string id) => Task.CompletedTask;
        public Task WakeAsync(string runId) => Task.CompletedTask;
        public Task CancelAsync(string runId) => Task.CompletedTask;
        public Task SetEnabledAsync(string id, bool enabled) => Task.CompletedTask;
        public Task<RoutineDraft> DraftAsync(string id) => Task.FromResult((RoutineDraft)null);
        public Task<SpecResult> CompileAsync(string spec, bool save) => Task.FromResult((SpecResult)null);
        public Task SaveAsync(RoutineDraft draft) => Task.CompletedTask;
        public Task DeleteAsync(string id) => Task.CompletedTask;
        public Task<int> FailedCountAsync(int limit = 50) => Task.FromResult(0);
    }

    private sealed class StubNavigationManager : NavigationManager
    {
        public StubNavigationManager() => Initialize("http://localhost/", "http://localhost/routines");

        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    /// <summary>No browser in a test: every JS call attach/detach makes is a no-op.</summary>
    private sealed class StubJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object[] args) => default;
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, System.Threading.CancellationToken cancellationToken, object[] args) => default;
    }
}
