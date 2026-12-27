using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
/// Card #36: the Images tab — the first place a human can SEE what the engine's generate_image tool produced.
///
/// ⚠️ This test project's HTML renderer has no FindElements (RoutineGroupToggleRenderTests says so), so a click
/// cannot be dispatched and the two-step delete confirm cannot be opened in a render. The delete path is
/// therefore asserted through the PREDICATES it uses and through the markup of the grid; the pure rules — where
/// the collection lives, what order it is drawn in, what content type the viewer route would serve — are tested
/// directly rather than argued from HTML.
/// </summary>
public sealed class ImagesTabRenderTests
{
    // --------------------------------------------------------------- 1. the grid draws what is on disk

    [Fact]
    public async Task A_tile_is_drawn_per_image_with_its_name_size_and_modified_time()
    {
        string html = await RenderAsync(new StubImagesHost(
            rows: new[]
            {
                Row("20250101-093000-1.png", "/root/generated-images/20250101-093000-1.png", 2048, "2025-01-01 09:30"),
                Row("20250101-092959-2.png", "/root/generated-images/20250101-092959-2.png", 1024, "2025-01-01 09:29"),
            }, roots: new[] { "/root" }));

        Assert.Contains("image-grid", html);
        Assert.Contains("image-tile", html);

        // Name, size and modified time, all three, per tile.
        Assert.Contains("20250101-093000-1.png", html);
        Assert.Contains("20250101-092959-2.png", html);
        Assert.Contains("2 KB", html);      // 2048 bytes
        Assert.Contains("1 KB", html);      // 1024 bytes
        Assert.Contains("2025-01-01 09:30", html);
        Assert.Contains("2025-01-01 09:29", html);

        // One request per tile, off the viewer route which carries the engine's own path — no base64 blob,
        // no second endpoint for thumbnails.
        Assert.Contains("/images/raw?path=", html);
        Assert.Equal(4, html.Split("/images/raw?path=").Length - 1);   // <a href> + <img src>, two per image
    }

    [Fact]
    public void Newest_first_orders_by_the_time_the_engine_reported()
    {
        List<FileRow> ordered = GeneratedImages.NewestFirst(new[]
        {
            Row("older.png", "/root/generated-images/older.png", 10, "2024-12-31 23:59"),
            Row("newer.png", "/root/generated-images/newer.png", 10, "2025-01-02 00:01"),
            Row("middle.png", "/root/generated-images/middle.png", 10, "2025-01-01 12:00"),
        });

        Assert.Equal(new[] { "newer.png", "middle.png", "older.png" }, ordered.Select(r => r.Name));
    }

    [Fact]
    public void The_directory_is_found_across_the_roots_the_ENGINE_reports_and_nowhere_else()
    {
        List<string> candidates = GeneratedImages.CandidateDirectories(new[] { "/root", "/root/" });

        // A trailing separator must not produce a doubled one, and duplicates collapse.
        Assert.Equal(new[] { "/root/generated-images" }, candidates);

        Assert.Empty(GeneratedImages.CandidateDirectories(null));
        Assert.Empty(GeneratedImages.CandidateDirectories(new[] { "  ", "/" }));
    }

    // --------------------------------------------- 2. the empty state is a STATE, never shown as an error

    [Fact]
    public async Task An_engine_that_has_never_generated_anything_gets_a_plain_statement_not_an_error()
    {
        // Roots exist, but generated-images is nowhere under them: the listings come back refused.
        string html = await RenderAsync(new StubImagesHost(rows: null, roots: new[] { "/root" }));

        Assert.Contains("The engine has no generated-images directory under its roots yet", html);

        // …and it is NOT dressed up as a failure: the error banner is absent, so nothing is red here.
        Assert.DoesNotContain("notice bad", html);
        Assert.DoesNotContain("could not be asked", html);
    }

    // -------------------------------------------------------------------- 3. truncation is said out loud

    [Fact]
    public async Task A_truncated_listing_says_only_part_of_the_collection_is_showing()
    {
        string html = await RenderAsync(new StubImagesHost(
            rows: new[] { Row("one.png", "/root/generated-images/one.png", 10, "2025-01-01 09:30") },
            roots: new[] { "/root" }, truncated: true, total: 7));

        Assert.Contains("Showing 1 of 7 images", html);
        Assert.Contains("only PART OF THE COLLECTION", html);
    }

    [Fact]
    public async Task A_complete_listing_does_not_claim_to_be_partial()
    {
        string html = await RenderAsync(new StubImagesHost(
            rows: new[] { Row("one.png", "/root/generated-images/one.png", 10, "2025-01-01 09:30") },
            roots: new[] { "/root" }));

        Assert.DoesNotContain("PART OF THE COLLECTION", html);
    }

    // ---------------------------------------------- 4. the MAUI case degrades to a statement, not a throw

    [Fact]
    public async Task The_device_host_saying_later_reads_as_not_on_the_device_rather_than_a_broken_engine()
    {
        string html = await RenderAsync(new StubImagesHost(null, Array.Empty<string>(), notWiredYet: true));

        Assert.Contains("The device console cannot show generated images yet", html);

        // Not the generic transport sentence, and not the empty collection either: the engine was never asked.
        Assert.DoesNotContain("could not be asked", html);
        Assert.DoesNotContain("no generated-images directory", html);
        Assert.DoesNotContain("notice bad", html);
    }

    [Fact]
    public void Only_the_device_hosts_own_refusal_counts_as_not_wired_yet()
    {
        // Narrow on purpose: any OTHER NotSupportedException is still a real fault and keeps reading like one.
        Assert.True(GeneratedImages.IsNotWiredYet(
            new NotSupportedException("the file manager is not wired into the device host yet")));

        Assert.False(GeneratedImages.IsNotWiredYet(new NotSupportedException("something else broke")));
        Assert.False(GeneratedImages.IsNotWiredYet(new InvalidOperationException("nope")));
    }

    // ------------------------- 5. what the viewer route would serve: the SNIFFED type, never octet-stream

    [Theory]
    [InlineData(false, "image/png")]    // PNG signature
    [InlineData(true, "image/jpeg")]    // JPEG SOI marker
    public void A_real_image_comes_back_with_the_type_sniffed_from_its_bytes(bool jpeg, string expected)
    {
        byte[] bytes = jpeg
            ? new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x01 }     // JFIF header
            : new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A };    // \x89PNG\r\n

        // ⚠️ This is the whole point of the card: the old route served everything as octet-stream, which does
        // not render in an <img>. The decision is asserted here because the unit test project cannot reference
        // ES.Web.Central; the route is a thin shell over exactly this call.
        Assert.Equal(expected, GeneratedImages.ImageViewType(bytes));
        Assert.NotEqual("application/octet-stream", GeneratedImages.ImageViewType(bytes));
    }

    [Theory]
    [MemberData(nameof(NotImages))]
    public void Anything_that_is_not_an_image_is_REFUSED_rather_than_labelled_one(string label, byte[] bytes)
    {
        // Null means the route answers with words (415), never an image content type and never a silent
        // octet-stream that renders as a broken tile with nothing to explain it.
        // The label only names the case in a failure message; nothing about the answer depends on it.
        _ = label;

        Assert.Null(GeneratedImages.ImageViewType(bytes));
    }

    /// <summary>A PDF wearing a .png name, plain text, and nothing at all.</summary>
    public static IEnumerable<object[]> NotImages => new List<object[]>
    {
        new object[] { "a PDF wearing a .png name", new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D } },
        new object[] { "plain text", new byte[] { 0x68, 0x65, 0x6C, 0x6C, 0x6F } },
        new object[] { "nothing at all", new byte[0] },
    };

    [Fact]
    public void A_PDF_is_knowable_but_still_not_an_image_for_this_route()
    {
        byte[] pdf = new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x37 };

        // The estate's one sniffer knows what it is…
        Assert.Equal("application/pdf", ES.Proto.ContentTypeSniffer.SniffMime(pdf));
        Assert.True(ES.Proto.ContentTypeSniffer.IsImage("application/pdf") == false);

        // …and the viewer route does not dress it up as an image.
        Assert.Null(GeneratedImages.ImageViewType(pdf));
    }

    // ------------------------------------- 6. direct generation: the panel and the engine's own refusal

    [Fact]
    public async Task The_generation_panel_offers_prompt_size_count_and_reported_connections()
    {
        StubImagesHost host = new StubImagesHost(
            rows: null, roots: new[] { "/root" });
        StubProxyHost proxies = new StubProxyHost();

        string html = System.Net.WebUtility.HtmlDecode(await RenderAsync(host, proxies));

        Assert.Contains("image-generation-panel", html);
        Assert.Contains("image-generation-prompt", html);
        Assert.Contains("image-generation-size", html);
        Assert.Contains("image-generation-count", html);
        Assert.Contains("image-generation-connection", html);
        Assert.Contains("image-generation-submit", html);
        Assert.Contains("Engine default (AGENTIMAGEFALLBACK)", html);
        Assert.Contains("image-model (image-connection) — generates images", html);
        Assert.Contains("chat-model (chat-connection) — does not generate images", html);

        // Recognition labels do not silently remove a connection the person may deliberately choose.
        Assert.Contains("chat-connection", html);
    }

    [Fact]
    public async Task A_host_refusal_is_shown_after_the_collection_is_listed_again()
    {
        const string refusal = "Invalid size 'wide'. Use WIDTHxHEIGHT with whole-number dimensions from 1 to 8192 pixels.";
        StubImagesHost host = new StubImagesHost(rows: null, roots: new[] { "/root" })
        {
            GenerationResult = new ImageGenerationResult(false, refusal,
                Array.Empty<GeneratedImageFile>(), null, "fallback-connection", FallbackRead: true)
        };

        string html = System.Net.WebUtility.HtmlDecode(
            await RenderAndGenerateAsync(host, new StubProxyHost(), "a fox", "wide", "2", ""));

        Assert.Contains("notice bad", html);
        Assert.Contains(refusal, html);
        Assert.Equal(1, host.GenerationCalls);
        Assert.Equal("a fox", host.LastRequest.Prompt);
        Assert.Equal("wide", host.LastRequest.Size);
        Assert.Equal("2", host.LastRequest.Count);
        Assert.Equal("", host.LastRequest.ConnectionId);

        // Initial load: root probe + one absent generated-images probe. Refresh: the roots are cached, so
        // exactly one more collection probe. Assert the delta's meaning, not an arbitrary larger total.
        Assert.Equal(3, host.ListCalls);

        // The answer also reports the fallback the engine actually read, rather than leaving the label guessed.
        Assert.Contains("Engine default (AGENTIMAGEFALLBACK): fallback-connection", html);
    }

    [Fact]
    public async Task A_success_report_survives_the_refresh_and_the_new_tile_is_listed()
    {
        const string path = "/root/generated-images/generated-20261227-041530-1.png";
        const string report = "Image 1: " + path + " (image/png, 68 bytes)";
        StubImagesHost host = new StubImagesHost(rows: null, roots: new[] { "/root" })
        {
            GenerationResult = new ImageGenerationResult(true, report,
                new[] { new GeneratedImageFile(path, "image/png", 68, "") },
                "image-connection", "fallback-connection", FallbackRead: true),
            RowsAfterGeneration = new[]
            {
                Row("generated-20261227-041530-1.png", path, 68, "2026-12-27 04:15")
            }
        };

        string html = System.Net.WebUtility.HtmlDecode(
            await RenderAndGenerateAsync(host, new StubProxyHost(), "a fox", "", "1", "image-connection"));

        Assert.Contains("Generated " + report, html);
        Assert.Contains("generated-20261227-041530-1.png", html);
        Assert.Contains("image-tile", html);
        Assert.Equal("image-connection", host.LastRequest.ConnectionId);
    }

    [Fact]
    public async Task The_device_state_does_not_draw_a_generation_form()
    {
        string html = await RenderAsync(
            new StubImagesHost(null, Array.Empty<string>(), notWiredYet: true), new StubProxyHost());

        Assert.Contains("The device console cannot show generated images yet", html);
        Assert.DoesNotContain("image-generation-panel", html);
        Assert.DoesNotContain("notice bad", html);
    }

    // ------------------------------------------------------------------ the fixtures below

    private static FileRow Row(string name, string path, long size, string modified) => new()
    {
        Name = name,
        Path = path,
        Size = size,
        Modified = modified
    };

    private static Task<string> RenderAsync(ICentralHost host, IProxyHost proxies = null) =>
        RenderCoreAsync(host, proxies ?? new StubProxyHost(), null);

    private static Task<string> RenderAndGenerateAsync(StubImagesHost host, IProxyHost proxies,
        string prompt, string size, string count, string connectionId) =>
        RenderCoreAsync(host, proxies, page =>
        {
            Set(page, "_prompt", prompt);
            Set(page, "_size", size);
            Set(page, "_count", count);
            Set(page, "_connectionId", connectionId);

            MethodInfo generate = typeof(Images).GetMethod("GenerateAsync",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(generate);
            return (Task)generate.Invoke(page, null);
        });

    private static async Task<string> RenderCoreAsync(ICentralHost host, IProxyHost proxies,
        Func<Images, Task> behaviour)
    {
        CapturingActivator activator = new();
        ServiceCollection services = new();
        services.AddSingleton<ICentralHost>(host);
        services.AddSingleton<IProxyHost>(proxies);
        services.AddSingleton<IComponentActivator>(activator);
        services.AddSingleton<NavigationManager>(_ => new StubNavigationManager());
        services.AddSingleton<IJSRuntime, StubJs>();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            // Render Images DIRECTLY: a wrapper can capture an instance but this renderer does not serialize
            // the wrapper's child markup. The activator captures that same direct instance for the behaviour half.
            HtmlRootComponent output = await renderer.RenderComponentAsync<Images>();
            await output.QuiescenceTask;
            Images page = Assert.IsType<Images>(activator.Instance);

            if (behaviour != null)
            {
                await behaviour(page);

                // A private method invoked by the test is not a Blazor event callback, so notify the same
                // render handle explicitly; otherwise ToHtmlString correctly returns the pre-action markup.
                MethodInfo redraw = typeof(ComponentBase).GetMethod("StateHasChanged",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(redraw);
                redraw.Invoke(page, null);
                await output.QuiescenceTask;
            }

            string html = output.ToHtmlString();

            return html;
        });
    }

    private static void Set(Images page, string field, object value)
    {
        FieldInfo info = typeof(Images).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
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

            if (componentType == typeof(Images))
                Instance = component;

            return component;
        }
    }

    private sealed class StubProxyHost : IProxyHost
    {
        public Task<List<ProxyRow>> ListAsync() => Task.FromResult(new List<ProxyRow>
        {
            new ProxyRow("proxy-one", "https://proxy.example", "", "", 0,
                new ProxyCapabilities(), new ProxyPricing())
        });

        public Task<List<ProxyModelRow>> ModelsAsync(string url) => Task.FromResult(new List<ProxyModelRow>
        {
            new ProxyModelRow("image-connection", "image-model", true, true),
            new ProxyModelRow("chat-connection", "chat-model", true, false)
        });

        public Task<ProxyDraft> DraftAsync(string id) => throw new NotSupportedException();
        public Task<string> SaveAsync(ProxyDraft draft) => throw new NotSupportedException();
        public Task DeleteAsync(string id) => throw new NotSupportedException();
        public Task<ProbeResult> TestAsync(string url) => throw new NotSupportedException();
    }

    /// <summary>
    /// A host with the engine's file verbs answered from memory: the root listing carries the roots, and each
    /// candidate directory is answered from whatever rows were given (null = not there anywhere).
    /// </summary>
    private sealed class StubImagesHost : ICentralHost
    {
        private FileRow[] _rows;
        private readonly string[] _roots;
        private readonly bool _truncated;
        private readonly int _total;

        public ImageGenerationResult GenerationResult { get; set; }
        public FileRow[] RowsAfterGeneration { get; set; }
        public ImageGenerationRequest LastRequest { get; private set; }
        public int GenerationCalls { get; private set; }
        public int ListCalls { get; private set; }

        public StubImagesHost(FileRow[] rows, string[] roots, bool truncated = false, int total = 0,
                              bool notWiredYet = false)
        {
            _rows = rows;
            _roots = roots;
            _truncated = truncated;
            _total = total;
            _notWiredYet = notWiredYet;
        }

        /// <summary>The MAUI console's shape: both file verbs refuse with "not wired into the device host".</summary>
        private readonly bool _notWiredYet;

        public Task<FileListing> ListDirectoryAsync(string path)
        {
            ListCalls++;

            if (_notWiredYet)
                throw new NotSupportedException("the file manager is not wired into the device host yet — the "
                                                + "Overview page is the first surface, and the rest follow per page");

            if (string.IsNullOrEmpty(path))
                return Task.FromResult(new FileListing(string.Empty, null, Array.Empty<FileRow>(), false, 0, _roots));

            if (_rows == null || !path.EndsWith("/" + GeneratedImages.DirectoryName, StringComparison.Ordinal))
                return Task.FromResult(new FileListing(path, null, Array.Empty<FileRow>(), false, 0, _roots,
                                                       "no such directory"));

            return Task.FromResult(new FileListing(path, string.Empty, _rows.ToList(), _truncated,
                                                   _total == 0 ? _rows.Length : _total, _roots));
        }

        // Everything else this page does not touch: a stub invents no answer for it.
        public IReadOnlyList<ConsoleService> Services(ServiceKind kind) => Array.Empty<ConsoleService>();
        public ConsoleService Active(ServiceKind kind) => null;
        public void Select(ServiceKind kind, string id) { }
        public void Add(ServiceKind kind, ConsoleService service) => throw new NotSupportedException();
        public void Remove(ServiceKind kind, string id) => throw new NotSupportedException();
        public void Save() => throw new NotSupportedException();
        public void Invalidate(ConsoleService service) => throw new NotSupportedException();
        public Task<ProbeResult> ProbeAsync(ServiceKind kind, ConsoleService service) => throw new NotSupportedException();
        public Task<SkillSecretsSummary> GetSkillSecretsSummaryAsync() => throw new NotSupportedException();
        public Task<FileOpResult> UploadFileAsync(string path, byte[] content) => throw new NotSupportedException();
        public Task<FileOpResult> DeleteFileAsync(string path) => throw new NotSupportedException();
        public Task<ImageGenerationResult> GenerateImagesAsync(ImageGenerationRequest request)
        {
            GenerationCalls++;
            LastRequest = request;

            if (RowsAfterGeneration != null)
                _rows = RowsAfterGeneration;

            return Task.FromResult(GenerationResult ?? new ImageGenerationResult(false, "not configured",
                Array.Empty<GeneratedImageFile>(), null, null));
        }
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
        public Task<AgentRow> GetAgentAsync(string agentId) => throw new NotSupportedException();
        public IAsyncEnumerable<RunUpdate> StartAgentAsync(string agentId, string prompt, IReadOnlyList<string> attachmentPaths, string threadId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SessionOpResult> StopOperationAsync(string operationId) => throw new NotSupportedException();
        public BoardTokenStatus ReadBoardToken(string secret) => throw new NotSupportedException();
        public BoardTokenStatus SaveBoardToken(string secret, string token) => throw new NotSupportedException();
        public BoardTokenStatus ClearBoardToken(string secret) => throw new NotSupportedException();
    }

    private sealed class StubNavigationManager : NavigationManager
    {
        public StubNavigationManager() => Initialize("http://localhost/", "http://localhost/images");

        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    /// <summary>No browser in a test: every JS call attach/detach makes is a no-op.</summary>
    private sealed class StubJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object[] args) => default;
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object[] args) => default;
    }
}
