using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using ES.Central.Ui.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// Card #35: on the LLMProxy connection form the tick boxes and their labels did not line up and were hard
/// to read. Two faults, both in the markup rather than in the stylesheet:
///
/// 1. a bare &lt;input type="checkbox"&gt; sat as a SIBLING of a &lt;label class="lbl"&gt; — so nothing tied the caption
///    to the control, the words were not the click target, and the global `input, select` rule
///    (site.css:292-300, `min-width:160px`) made every tick a 160px padded box that stretched its row;
/// 2. the tick carried `.lbl` (site.css:225 — muted, 13px), so a control's own name was drawn in the
///    caption colour. That is what "hard to read" meant here.
///
/// ⚠️ This project's HtmlRenderer has no FindElements (see RoutineGroupToggleRenderTests), so no click can be
/// dispatched and the form cannot be opened by pressing its button. The page instance is captured instead —
/// the same way AgentImageConnectionPickerTests drives Engine — and the form opened through the page's own
/// StartNew, which is what "Add a connection" calls. What is asserted is the MARKUP: every tick sits inside
/// one .checkrow label with its name, and no tick is a bare sibling of a label.
/// </summary>
public sealed class LlmProxyCheckboxLayoutTests
{
    [Fact]
    public async Task Every_tick_on_the_connection_form_sits_inside_one_checkrow_label()
    {
        string html = await RenderEditingFormAsync();

        List<int> ticks = CheckboxIndexes(html);

        Assert.True(ticks.Count > 0, "The connection form rendered no tick boxes at all.");

        foreach (int index in ticks)
        {
            string label = EnclosingLabelTag(html, index);

            // The tick is INSIDE a label — the label had not closed before it — so its name is the click
            // target and it is not the bare sibling the card describes.
            int labelOpen = html.LastIndexOf("<label", index, StringComparison.Ordinal);
            int labelClosed = html.IndexOf("</label>", labelOpen, StringComparison.Ordinal);
            Assert.True(labelClosed > index,
                "A tick box is a bare sibling of its label — nothing ties it to its name.");

            // ...and that label is a `.checkrow`, which is what stops the global 160px input rule and gives
            // the box the estate's tick size instead of a form field's padding.
            Assert.Contains("checkrow", label);

            // NOT the caption style: `.lbl` is muted 13px and it was dimming the tick's own name.
            Assert.DoesNotContain("lbl", label);
        }
    }

    [Fact]
    public async Task The_generates_images_tick_names_itself_and_keeps_its_caption_tooltip()
    {
        string html = await RenderEditingFormAsync();

        // The tick and its name in ONE label, the name as plain text rather than as a dimmed caption.
        Assert.Contains("<span>generates images</span>", html);

        // The property caption is still the `.lbl has-tip` that carries the only explanation of the flag —
        // the tip lives in its `title`, so the caption must stay legible and keep its dotted underline.
        Assert.Contains("class=\"lbl has-tip\" title=\"RECOGNITION / DISPLAY ONLY: nothing selects a connection", html);

        // The state readout shares the line with the tick it reports on, so a wrap cannot separate them.
        Assert.Contains("class=\"checkline\"", html);
        Assert.Contains("output unknown", html);
    }

    // --------------------------------------------------------------- markup helpers

    private static List<int> CheckboxIndexes(string html)
    {
        List<int> found = new();

        int at = 0;
        while ((at = html.IndexOf("type=\"checkbox\"", at, StringComparison.Ordinal)) >= 0)
        {
            found.Add(at);
            at += 1;
        }

        return found;
    }

    /// <summary>The open tag of the label a tick box is wrapped in.</summary>
    private static string EnclosingLabelTag(string html, int checkboxIndex)
    {
        int open = html.LastIndexOf("<label", checkboxIndex, StringComparison.Ordinal);

        Assert.True(open >= 0, "A tick box was rendered outside any label — nothing ties it to its name.");

        return html.Substring(open, html.IndexOf('>', open) - open + 1);
    }

    // --------------------------------------------------------------- render

    private static async Task<string> RenderEditingFormAsync()
    {
        ServiceCollection services = new();

        services.AddSingleton<IProxyConnectionHost>(new StubConnectionHost());
        services.AddSingleton<ICentralHost>(new StubCentralHost());
        services.AddSingleton<NavigationManager>(_ => new StubNavigationManager());

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            LLMProxy page = null;

            HtmlRootComponent output = await renderer.RenderComponentAsync<CapturePage>(
                ParameterView.FromDictionary(new Dictionary<string, object>
                {
                    [nameof(CapturePage.Page)] = new Action<LLMProxy>(captured => page = captured)
                }));

            await output.QuiescenceTask;

            Assert.NotNull(page);

            // "Add a connection" runs this. A first-render pass draws the list only, so the ticks do not
            // exist in the markup until the form is open.
            MethodInfo startNew = typeof(LLMProxy).GetMethod("StartNew", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(startNew);
            startNew.Invoke(page, null);

            MethodInfo redraw = typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(redraw);
            redraw.Invoke(page, null);

            await output.QuiescenceTask;

            return output.ToHtmlString();
        });
    }

    /// <summary>Captures the real page instance, so the form can be opened without a click.</summary>
    private sealed class CapturePage : IComponent
    {
        private RenderHandle _renderHandle;

        [Parameter] public Action<LLMProxy> Page { get; set; }

        public void Attach(RenderHandle renderHandle) => _renderHandle = renderHandle;

        public Task SetParametersAsync(ParameterView parameters)
        {
            parameters.SetParameterProperties(this);

            _renderHandle.Render(builder =>
            {
                builder.OpenComponent<LLMProxy>(0);
                builder.AddComponentReferenceCapture(1, captured => Page?.Invoke((LLMProxy)captured));
                builder.CloseComponent();
            });

            return Task.CompletedTask;
        }
    }

    private sealed class StubConnectionHost : IProxyConnectionHost
    {
        public Task<List<ProxyRow>> ListAsync() => Task.FromResult(new List<ProxyRow>
        {
            new ProxyRow("chat-one", "https://chat.example/v1/chat/completions", "gpt-4o", "", 128_000,
                new ProxyCapabilities { Declared = true, OutputDeclared = true }, new ProxyPricing())
        });

        public Task<ProxyDraft> DraftAsync(string id) => throw new NotSupportedException();
        public Task<string> SaveAsync(ProxyDraft draft) => throw new NotSupportedException();
        public Task RemoveAsync(string id) => throw new NotSupportedException();
        public Task<List<RemoteModelRow>> RemoteModelsAsync(string url, string apiKey) => throw new NotSupportedException();
        public Task<int> RefreshContextWindowAsync(string id) => throw new NotSupportedException();
    }

    /// <summary>The ServicePicker asks which proxies exist; nothing is registered, so it offers "add one".</summary>
    private sealed class StubCentralHost : ICentralHost
    {
        public IReadOnlyList<ConsoleService> Services(ServiceKind kind) => new List<ConsoleService>();
        public ConsoleService Active(ServiceKind kind) => null;
        public void Select(ServiceKind kind, string id) { }
        public void Add(ServiceKind kind, ConsoleService service) => throw new NotSupportedException();
        public void Remove(ServiceKind kind, string id) => throw new NotSupportedException();
        public void Save() => throw new NotSupportedException();
        public void Invalidate(ConsoleService service) => throw new NotSupportedException();
        public Task<ProbeResult> ProbeAsync(ServiceKind kind, ConsoleService service) => throw new NotSupportedException();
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
        public Task<SessionOpResult> SetSessionTagsAsync(string sessionId, IEnumerable<string> tags) => throw new NotSupportedException();
        public Task<List<TagCountRow>> ListSessionTagsAsync() => throw new NotSupportedException();
        public Task<List<AgentRow>> ListAgentsAsync() => throw new NotSupportedException();
        public Task<AgentRow> GetAgentAsync(string agentId) => throw new NotSupportedException();
        public IAsyncEnumerable<RunUpdate> StartAgentAsync(string agentId, string prompt, IReadOnlyList<string> attachmentPaths, string threadId, System.Threading.CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SessionOpResult> StopOperationAsync(string operationId) => throw new NotSupportedException();
        public BoardTokenStatus ReadBoardToken(string secret) => throw new NotSupportedException();
        public BoardTokenStatus SaveBoardToken(string secret, string token) => throw new NotSupportedException();
        public BoardTokenStatus ClearBoardToken(string secret) => throw new NotSupportedException();
    }

    private sealed class StubNavigationManager : NavigationManager
    {
        public StubNavigationManager() => Initialize("http://localhost/", "http://localhost/llmproxy");
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }
}
