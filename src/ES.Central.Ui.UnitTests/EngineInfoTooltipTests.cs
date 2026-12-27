using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using ES.Central.Ui.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// Quality of life: two explanations on the Engine page were permanently visible body text under their fields and
/// are now tooltips on the field's label, which is the convention this codebase already uses
/// (&lt;span class="has-tip" title="..."&gt;Label&lt;/span&gt;). Nothing was deleted, only moved, so every test has
/// TWO halves: the wording must be gone from what a reader SEES, and each distinct fact it carried must still be
/// reachable from the label's title attribute. The visible half strips title attributes first, because a fact that
/// merely survived inside a tooltip would otherwise satisfy both halves at once and the test would pass while the
/// paragraph was still cluttering the page.
/// </summary>
public sealed class EngineInfoTooltipTests
{
    [Fact]
    public async Task The_image_fallback_explanation_is_a_tooltip_and_not_visible_body_text()
    {
        string html = await RenderEngineAsync(new StubAgentHost(Agent(), MemoryWithHistory()));

        // Visible half. AGENTIMAGEFALLBACK still legitimately appears in the empty option's own label, so the
        // paragraph's other sentences are the ones asserted absent from the tags-stripped body text.
        string body = BodyText(WithoutTitles(html));
        Assert.DoesNotContain("Output labels are information only", body);
        Assert.DoesNotContain("/proxyservers/settings", body);
        Assert.DoesNotContain("Image connection fallback", body);

        // Tooltip half: all five facts survive, as plain text — a title attribute cannot carry markup, so the
        // link to the Engine behaviour settings page survives as the page's name plus its path, not an <a>.
        string tip = LabelTip(html, "Image generation connection");
        Assert.Contains("AGENTIMAGEFALLBACK", tip);
        Assert.Contains("Image connection fallback", tip);
        Assert.Contains("Engine behaviour settings page", tip);
        Assert.Contains("/proxyservers/settings", tip);
        Assert.Contains("cannot read the value", tip);
        Assert.Contains("never falls back to this agent's chat connection", tip);
        Assert.Contains("information only", tip);
        Assert.Contains("every connection above remains selectable", tip);
    }

    [Fact]
    public async Task Moving_the_image_paragraph_keeps_everything_an_operator_needs_still_rendered()
    {
        // One paragraph was asked to move, not the row rebuilt: the select, the unoffered/stale notice and the clear
        // button are pinned here so they cannot be quietly dropped along with it.
        string html = await RenderEngineAsync(new StubAgentHost(Agent("stale-image"), MemoryWithHistory()));

        Assert.Contains("id=\"image-proxy-connection\"", html);
        Assert.Contains("It is kept so saving another field does not silently drop it.", html);
        Assert.Contains("Clear and use engine default", html);
    }

    [Fact]
    public async Task The_memory_timing_explanation_is_in_the_memory_label_tooltip()
    {
        string html = await RenderEngineAsync(new StubAgentHost(Agent(), MemoryWithHistory()));
        string body = BodyText(WithoutTitles(html));

        // Visible half. The longest-common-prefix reason is the paragraph's new content and the old memoryTip never
        // had it, so it is what proves the move happened; the paragraph's other sentences are pinned too.
        Assert.DoesNotContain("longest-common-prefix", body);
        Assert.DoesNotContain("full re-prefill", body);
        Assert.DoesNotContain("Memory is read at the", body);

        // Tooltip half. Merged wording risks losing a fact, so each one is named here.
        string tip = LabelTip(PanelHtml(html), "Memory file");
        Assert.Contains("longest-common-prefix match", tip);
        Assert.Contains("forces a full re-prefill", tip);
        Assert.Contains("must not be appended to the end", tip);
        Assert.Contains("START of a run", tip);
        Assert.Contains("NEW sessions only", tip);
        Assert.Contains("A stale line is worse than no line.", tip);
    }

    [Fact]
    public async Task The_memory_panel_keeps_its_readout_history_and_save_button()
    {
        // Everything that must look EXACTLY as it did before the paragraph moved.
        string panel = PanelHtml(await RenderEngineAsync(new StubAgentHost(Agent(), MemoryWithHistory())));

        Assert.Contains("bytes", panel);
        Assert.Contains("Recent writes (1)", panel);
        Assert.Contains("Save memory file", panel);
        Assert.Contains("This saves only the file, not the agent definition.", panel);
    }

    /// <summary>The label span whose text is <paramref name="label"/>, and the decoded title it carries.</summary>
    private static string LabelTip(string html, string label)
    {
        Match match = Regex.Match(html,
            "<span class=\"has-tip\" title=\"(?<tip>[^\"]*)\">" + Regex.Escape(label) + "</span>");

        Assert.True(match.Success, $"The '{label}' label and its tooltip were not rendered together.");
        return WebUtility.HtmlDecode(match.Groups["tip"].Value);
    }

    /// <summary>Strips every title attribute, leaving what a reader actually sees on the page.</summary>
    private static string WithoutTitles(string html) =>
        Regex.Replace(html, "\\s*title=\"[^\"]*\"", string.Empty);

    /// <summary>Drops tags as well, so no markup can satisfy a Contains.</summary>
    private static string BodyText(string html) =>
        Regex.Replace(html, "<[^>]*>", string.Empty);

    private static string PanelHtml(string html)
    {
        int start = html.IndexOf("id=\"agent-memory-panel\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The memory panel was not rendered.");
        int end = html.IndexOf("Memory cap (bytes)", start, StringComparison.Ordinal);
        Assert.True(end > start, "The memory panel's following cap field was not rendered.");
        return WebUtility.HtmlDecode(html.Substring(start, end - start));
    }

    private static AgentDefinition Agent(string imageConnectionId = "") => new()
    {
        Id = "agent-1",
        Name = "Agent One",
        Description = "Tooltip test",
        ImageProxyConnectionId = imageConnectionId,
        SystemPrompt = new AgentPrompt { Id = "sysPrompt", Tag = "Assistant", Text = "Test" }
    };

    private static AgentMemory MemoryWithHistory() => new()
    {
        Text = "café",
        Bytes = 5,
        CapBytes = 4096,
        History = new List<AgentMemoryWrite>
        {
            new() { At = "just now", Actor = "test", Bytes = 5 }
        }
    };

    private static async Task<string> RenderEngineAsync(StubAgentHost agents)
    {
        ServiceCollection services = new();
        services.AddSingleton<ICentralHost>(DispatchProxy.Create<ICentralHost, StubCentralHost>());
        services.AddSingleton<IEngineAgentHost>(agents);
        services.AddSingleton<IProxyHost>(new StubProxyHost());
        services.AddSingleton<NavigationManager>(_ => new StubNavigationManager());
        services.AddSingleton<IJSRuntime, StubJs>();

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            Engine page = null;
            HtmlRootComponent output = await renderer.RenderComponentAsync<CaptureEngine>(
                ParameterView.FromDictionary(new Dictionary<string, object>
                {
                    [nameof(CaptureEngine.Page)] = new Action<Engine>(captured => page = captured)
                }));
            await output.QuiescenceTask;

            Assert.NotNull(page);

            // Static HtmlRenderer issues no browser after-render notification, so drive the page's own hook and then
            // wait for the fire-and-forget loads it starts, exactly as AgentImageConnectionPickerTests does.
            MethodInfo afterRender = typeof(Engine).GetMethod("OnAfterRenderAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            await (Task)afterRender.Invoke(page, new object[] { true });

            for (int attempt = 0; attempt < 100; attempt++)
            {
                if (GetField(page, "_draft") != null)
                    break;

                await Task.Delay(10);
            }

            return output.ToHtmlString();
        });
    }

    private static object GetField(object instance, string name) =>
        typeof(Engine).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(instance);

    /// <summary>Captures the real page instance so the test can drive its browser-only after-render hook.</summary>
    private sealed class CaptureEngine : IComponent
    {
        private RenderHandle _renderHandle;

        [Parameter] public Action<Engine> Page { get; set; }

        public void Attach(RenderHandle renderHandle) => _renderHandle = renderHandle;

        public Task SetParametersAsync(ParameterView parameters)
        {
            parameters.SetParameterProperties(this);
            _renderHandle.Render(builder =>
            {
                builder.OpenComponent<Engine>(0);
                builder.AddComponentReferenceCapture(1, captured => Page?.Invoke((Engine)captured));
                builder.CloseComponent();
            });
            return Task.CompletedTask;
        }
    }

    public class StubCentralHost : DispatchProxy
    {
        protected override object Invoke(MethodInfo targetMethod, object[] args)
        {
            if (targetMethod.Name == nameof(ICentralHost.Active))
                return new ConsoleService { Id = "engine-1", Label = "Engine", Host = "localhost", Port = 1 };

            if (targetMethod.Name == nameof(ICentralHost.Services))
                return Array.Empty<ConsoleService>();

            if (targetMethod.Name == nameof(ICentralHost.ListSkillsAsync))
                return Task.FromResult(new List<SkillRow>());

            throw new NotSupportedException("Unexpected ICentralHost call: " + targetMethod.Name);
        }
    }

    private sealed class StubAgentHost : IEngineAgentHost
    {
        private readonly AgentDefinition _definition;
        private readonly AgentMemory _memory;

        public StubAgentHost(AgentDefinition definition, AgentMemory memory)
        {
            _definition = definition;
            _memory = memory;
        }

        public Task<List<string>> ListIdsAsync() => Task.FromResult(new List<string> { _definition.Id });
        public Task<AgentDefinition> GetAsync(string id) => Task.FromResult(_definition.Clone());
        public Task<AgentSaveResult> SaveAsync(AgentDefinition agent, string memoryBaseSha) =>
            Task.FromResult(new AgentSaveResult { Agent = agent.Clone(), MemoryBaseSha = memoryBaseSha ?? string.Empty });
        public Task<AgentMemory> MemoryAsync(string id) => Task.FromResult(_memory);
        public Task<AgentMemory> WriteMemoryAsync(AgentMemoryWriteRequest request) => Task.FromResult(_memory);
        public Task DeleteAsync(string id) => throw new NotSupportedException();
        public Task<List<AgentToolRow>> ToolsAsync(string agentId) => Task.FromResult(new List<AgentToolRow>());
    }

    private sealed class StubProxyHost : IProxyHost
    {
        private const string Url = "http://proxy.example:59898";

        public Task<List<ProxyRow>> ListAsync() => Task.FromResult(new List<ProxyRow>
        {
            new("proxy-a", Url, "", "", 0, new ProxyCapabilities(), new ProxyPricing())
        });

        public Task<List<ProxyModelRow>> ModelsAsync(string url) => Task.FromResult(new List<ProxyModelRow>
        {
            new("image-1", "image-model", OutputDeclared: true, GeneratesImages: true)
        });

        public Task<ProxyDraft> DraftAsync(string id) => throw new NotSupportedException();
        public Task<string> SaveAsync(ProxyDraft draft) => throw new NotSupportedException();
        public Task DeleteAsync(string id) => throw new NotSupportedException();
        public Task<ProbeResult> TestAsync(string url) => throw new NotSupportedException();
    }

    private sealed class StubNavigationManager : NavigationManager
    {
        public StubNavigationManager() => Initialize("http://localhost/", "http://localhost/engine");
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    private sealed class StubJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object[] args) => default;
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object[] args) => default;
    }
}
