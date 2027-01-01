using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ES.Central.Ui;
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
/// A Project Board row the operator adds by hand must arrive with a non-empty TokenSecret, so the Board
/// page has somewhere to put a pasted bearer token (the secret is the NAME of ~/.secrets/harness/&lt;x&gt;.token).
/// The Services page's AddAsync is exercised through the real renderer against an in-memory host: no clicks,
/// just markup and the rows the host recorded.
/// </summary>
public sealed class BoardTokenSecretRowTests
{
    // Re-expressed here rather than referenced from ES.Web.Central: the test project must not gain a
    // dependency on the web console for one rule it can spell out itself.
    private static readonly Regex SecretNameRule = new("^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.Compiled);

    [Fact]
    public async Task Adding_a_board_row_gives_it_a_token_secret_the_store_would_accept()
    {
        StubServicesHost host = new();
        (_, Services page, _) = await RenderAndAddAsync(host, ServiceKind.ProjectBoard, "Ops Board");

        ConsoleService added = Assert.Single(host.Added);
        Assert.NotEmpty(added.TokenSecret);
        Assert.Matches(SecretNameRule, added.TokenSecret);
        Assert.Equal("ops-board", added.TokenSecret);
    }

    [Fact]
    public async Task Two_boards_with_the_same_label_get_distinct_secrets()
    {
        StubServicesHost host = new();
        (_, _, _) = await RenderAndAddAsync(host, ServiceKind.ProjectBoard, "Ops Board");
        (_, _, _) = await RenderAndAddAsync(host, ServiceKind.ProjectBoard, "Ops Board");
        (_, _, _) = await RenderAndAddAsync(host, ServiceKind.ProjectBoard, "ops board");

        Assert.Equal(3, host.Added.Count);
        Assert.Equal(new[] { "ops-board", "ops-board-2", "ops-board-3" },
            host.Added.Select(s => s.TokenSecret));
        Assert.Equal(3, host.Added.Select(s => s.TokenSecret).Distinct().Count());
    }

    [Fact]
    public async Task A_kb_row_keeps_an_empty_token_secret_because_it_is_spoken_to_without_one()
    {
        StubServicesHost host = new();
        (_, _, _) = await RenderAndAddAsync(host, ServiceKind.KnowledgeBase, "Docs KB");

        ConsoleService added = Assert.Single(host.Added);
        Assert.Equal(string.Empty, added.TokenSecret);
    }

    [Fact]
    public async Task The_add_message_names_the_file_the_pasted_token_will_live_in()
    {
        StubServicesHost host = new();
        (string html, _, _) = await RenderAndAddAsync(host, ServiceKind.ProjectBoard, "Ops Board");

        Assert.Contains("added Ops Board to Project boards", html, StringComparison.Ordinal);
        Assert.Contains(".secrets/harness/ops-board.token", html, StringComparison.Ordinal);
    }

    // ------------------------------------------------ the helper, called directly

    [Fact]
    public void Slug_follows_the_shape_the_token_store_accepts()
    {
        Assert.Equal("ops-board", BoardTokenSecrets.Slug("Ops Board"));        // spaces collapse to single dashes
        Assert.Equal("hi-there", BoardTokenSecrets.Slug("  --Hi-- There!!  ")); // runs collapse; ends trimmed
        Assert.Equal("board-local-v2-1", BoardTokenSecrets.Slug("Board.Local_v2-1")); // only [a-z0-9] survives
        Assert.Equal("lead-dash", BoardTokenSecrets.Slug("-Lead Dash!"));       // a leading dash never survives
        Assert.Equal("board", BoardTokenSecrets.Slug("!!!"));                   // nothing slugs: fall back
        Assert.Equal("board", BoardTokenSecrets.Slug(""));
        Assert.Equal("board", BoardTokenSecrets.Slug(null));
    }

    [Fact]
    public void Slug_caps_long_labels_at_40_characters_and_never_ends_on_a_dash()
    {
        string longLabel = new string('a', 30) + "-" + new string('b', 30);   // 61 chars, dash at 31

        string slug = BoardTokenSecrets.Slug(longLabel);

        Assert.True(slug.Length <= 40, $"slug was {slug.Length} chars: {slug}");
        Assert.False(slug.EndsWith("-", StringComparison.Ordinal));
        Assert.Matches(SecretNameRule, slug);
    }

    [Fact]
    public void For_makes_a_slug_unique_against_secrets_already_taken()
    {
        HashSet<string> taken = new(StringComparer.OrdinalIgnoreCase) { "ops-board", "ops-board-2" };

        Assert.Equal("ops-board-3", BoardTokenSecrets.For("Ops Board", taken));
        Assert.Equal("other", BoardTokenSecrets.For("Other", taken));
        Assert.Equal("plain", BoardTokenSecrets.For("Plain", null));
    }

    // ------------------------------------------------------------------ the fixtures below

    /// <summary>Run the Services page's private AddAsync against the in-memory host and re-render.</summary>
    private static async Task<(string Html, Services Page, StubServicesHost Host)> RenderAndAddAsync(
        StubServicesHost host, ServiceKind kind, string label)
    {
        CapturingActivator activator = new();
        ServiceCollection services = new();
        services.AddSingleton<ICentralHost>(host);
        services.AddSingleton<IComponentActivator>(activator);
        services.AddSingleton<NavigationManager>(_ => new StubNavigationManager());
        services.AddSingleton<IJSRuntime, StubJs>();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent output = await renderer.RenderComponentAsync<Services>();
            await output.QuiescenceTask;
            Services page = Assert.IsType<Services>(activator.Instance);

            // Fill the per-kind form dictionaries the @bind inputs would have filled, then run AddAsync.
            Set(page, "_addLabel", DictionaryWith(kind, label));
            Set(page, "_addHost", DictionaryWith(kind, "esboards"));
            Set(page, "_addPort", DefaultPortDictionary(kind));

            MethodInfo add = typeof(Services).GetMethod("AddAsync",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(add);
            await (Task)add.Invoke(page, new object[] { kind });

            MethodInfo redraw = typeof(ComponentBase).GetMethod("StateHasChanged",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(redraw);
            redraw.Invoke(page, null);
            await output.QuiescenceTask;

            return (output.ToHtmlString(), page, host);
        });
    }

    private static Dictionary<ServiceKind, string> DictionaryWith(ServiceKind kind, string value)
    {
        Dictionary<ServiceKind, string> dictionary = new();
        foreach (ServiceKind k in ServiceKinds.All)
            dictionary[k] = k == kind ? value : string.Empty;
        return dictionary;
    }

    private static Dictionary<ServiceKind, int> DefaultPortDictionary(ServiceKind kind)
    {
        Dictionary<ServiceKind, int> dictionary = new();
        foreach (ServiceKind k in ServiceKinds.All)
            dictionary[k] = k == kind ? ServiceKinds.DefaultPort(k) : ServiceKinds.DefaultPort(k);
        return dictionary;
    }

    private static void Set(Services page, string field, object value)
    {
        FieldInfo info = typeof(Services).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(info);
        info.SetValue(page, value);
    }

    /// <summary>Captures the component the real renderer created, without a wrapper or a second page instance.</summary>
    private sealed class CapturingActivator : IComponentActivator
    {
        public IComponent Instance { get; private set; }

        public IComponent CreateInstance(Type componentType)
        {
            IComponent component = (IComponent)Activator.CreateInstance(componentType);

            if (componentType == typeof(Services))
                Instance = component;

            return component;
        }
    }

    /// <summary>
    /// An in-memory directory: every kind starts empty except one seeded board row (so Active/Services have
    /// something to answer), probes always succeed, and Add records the row the page handed over.
    /// </summary>
    private sealed class StubServicesHost : ICentralHost
    {
        private readonly Dictionary<ServiceKind, List<ConsoleService>> _rows = new();

        public List<ConsoleService> Added { get; } = new();

        public StubServicesHost()
        {
            _rows[ServiceKind.ProjectBoard] = new List<ConsoleService>
            {
                new ConsoleService { Id = "seeded-1", Label = "Seeded local board", TokenSecret = "board-local" }
            };
        }

        public IReadOnlyList<ConsoleService> Services(ServiceKind kind) =>
            _rows.TryGetValue(kind, out List<ConsoleService> list) ? list : (IReadOnlyList<ConsoleService>)Array.Empty<ConsoleService>();

        public ConsoleService Active(ServiceKind kind) => Services(kind).FirstOrDefault();
        public void Select(ServiceKind kind, string id) { }
        public void Remove(ServiceKind kind, string id) { }
        public void Save() { }
        public void Invalidate(ConsoleService service) { }

        public void Add(ServiceKind kind, ConsoleService service)
        {
            Added.Add(service);

            if (!_rows.TryGetValue(kind, out List<ConsoleService> list))
            {
                list = new List<ConsoleService>();
                _rows[kind] = list;
            }

            list.Add(service);
        }

        /// <summary>The probe succeeds — that is what lets AddAsync keep the row.</summary>
        public Task<ProbeResult> ProbeAsync(ServiceKind kind, ConsoleService service) =>
            Task.FromResult(new ProbeResult("up", "ok", "reachable"));

        public Task<SkillSecretsSummary> GetSkillSecretsSummaryAsync() => throw new NotSupportedException();
        public Task<FileListing> ListDirectoryAsync(string path) => throw new NotSupportedException();
        public Task<FileOpResult> UploadFileAsync(string path, byte[] content) => throw new NotSupportedException();
        public Task<FileOpResult> DeleteFileAsync(string path) => throw new NotSupportedException();
        public Task<ImageGenerationResult> GenerateImagesAsync(ImageGenerationRequest request) => throw new NotSupportedException();
        public IBoardHost OpenBoard() => throw new NotSupportedException();
        public Task<ConnectionLocality> DescribeConnectionAsync(string connectionId) => throw new NotSupportedException();
        public Task<List<SkillRow>> ListSkillsAsync() => throw new NotSupportedException();
        public Task<SkillDetail> GetSkillAsync(string id) => throw new NotSupportedException();
        public Task<SkillOpResult> UpdateSkillAsync(SkillDetail skill) => throw new NotSupportedException();
        public Task<SkillOpResult> DeleteSkillAsync(string id) => throw new NotSupportedException();
        public Task<SkillPackageView> InspectSkillPackageAsync(byte[] package) => throw new NotSupportedException();
        public Task<SkillOpResult> ImportSkillPackageAsync(byte[] package, string onConflict, string confirm) => throw new NotSupportedException();
        public Task<SkillConfigView> GetSkillConfigAsync(string skillId) => throw new NotSupportedException();
        public Task<SkillOpResult> SetSkillConfigAsync(string skillId, string key, string value) => throw new NotSupportedException();
        public Task<SkillOpResult> DeleteSkillConfigAsync(string skillId, string key) => throw new NotSupportedException();
        public Task<List<SessionRow>> ListSessionsAsync(string agentId, bool includeHidden, IEnumerable<string> tags) => throw new NotSupportedException();
        public Task<SessionDetail> GetSessionAsync(string id) => throw new NotSupportedException();
        public Task<SessionOpResult> DeleteSessionAsync(string id) => throw new NotSupportedException();
        public Task<SessionOpResult> DeleteSessionsByTagAsync(string tag) => throw new NotSupportedException();
        public Task<List<TagCountRow>> ListSessionTagsAsync() => throw new NotSupportedException();
        public Task<SessionOpResult> SetSessionTagsAsync(string sessionId, IEnumerable<string> tags) => throw new NotSupportedException();
        public Task<List<AgentRow>> ListAgentsAsync() => throw new NotSupportedException();
        public Task<AgentRow> GetAgentAsync(string id) => throw new NotSupportedException();
        public IAsyncEnumerable<RunUpdate> StartAgentAsync(string agentId, string prompt, IReadOnlyList<string> attachmentPaths, string threadId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SessionOpResult> StopOperationAsync(string operationId) => throw new NotSupportedException();
        public BoardTokenStatus ReadBoardToken(string secret) => throw new NotSupportedException();
        public BoardTokenStatus SaveBoardToken(string secret, string token) => throw new NotSupportedException();
        public BoardTokenStatus ClearBoardToken(string secret) => throw new NotSupportedException();
    }

    private sealed class StubNavigationManager : NavigationManager
    {
        public StubNavigationManager() => Initialize("http://localhost/", "http://localhost/services");

        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    /// <summary>No browser in a test: every JS call the page makes is a no-op.</summary>
    private sealed class StubJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object[] args) => default;
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object[] args) => default;
    }
}
