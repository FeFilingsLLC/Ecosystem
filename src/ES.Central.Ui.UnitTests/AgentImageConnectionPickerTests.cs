using System.Net;
using System.Reflection;
using System.Text;
using ES.Central.Ui.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// Card 32: the image connection is an operator choice stored by CONNECTION id, and changing only that
/// choice must make the existing whole-definition save dirty. The render tests use the real Engine page so
/// the option values and tri-state labels cannot drift from the markup without failing here.
/// </summary>
public sealed class AgentImageConnectionPickerTests
{
    [Fact]
    public void SameAs_detects_a_change_to_only_the_image_connection()
    {
        AgentDefinition original = Agent(string.Empty);
        AgentDefinition edited = original.Clone();
        edited.ImageProxyConnectionId = "image-1";

        Assert.False(edited.SameAs(original));
        Assert.False(original.SameAs(edited));
    }

    [Fact]
    public void Clone_and_package_round_trip_preserve_the_image_connection()
    {
        AgentDefinition original = Agent("image-1");

        AgentDefinition clone = original.Clone();
        Assert.Equal("image-1", clone.ImageProxyConnectionId);

        string json = AgentPackage.ToJson(clone, DateTimeOffset.UnixEpoch);
        AgentPackageRead read = AgentPackage.Read(Encoding.UTF8.GetBytes(json));

        Assert.True(read.Ok, read.Error);
        Assert.Equal("image-1", read.Agent.ImageProxyConnectionId);
        Assert.True(clone.SameAs(read.Agent));
    }

    [Fact]
    public void A_hand_written_package_without_the_field_still_loads_as_engine_default()
    {
        AgentPackageRead read = AgentPackage.Read(Encoding.UTF8.GetBytes(
            "{\"kind\":\"ecosystem-agent\",\"formatVersion\":1,\"agent\":{\"id\":\"agent-1\"}}"));

        Assert.True(read.Ok, read.Error);
        Assert.Equal(string.Empty, read.Agent.ImageProxyConnectionId);
    }

    [Theory]
    [InlineData(false, false, "output unknown")]
    [InlineData(false, true, "output unknown")]
    [InlineData(true, false, "does not generate images")]
    [InlineData(true, true, "generates images")]
    public void Output_labels_keep_unknown_declared_no_and_declared_yes_distinct(
        bool outputDeclared, bool generatesImages, string expected)
    {
        var row = new ProxyModelRow("connection-1", "model-1", outputDeclared, generatesImages);

        Assert.Equal(expected, row.ImageOutputLabel);
    }

    [Fact]
    public async Task The_editor_offers_every_connection_by_id_with_honest_output_labels()
    {
        StubAgentHost agents = new(Agent(string.Empty));
        string html = await RenderEngineAsync(agents);
        string picker = PickerHtml(html);

        Assert.Contains("Engine default — fall back to AGENTIMAGEFALLBACK", picker);
        Assert.Contains("Engine behaviour settings", html);
        Assert.Contains("value=\"image-1\"", picker);
        Assert.True(picker.Contains("proxy-a: image-model (image-1) — generates images"), picker);
        Assert.Contains("value=\"plain-1\"", picker);
        Assert.True(picker.Contains("proxy-a: plain-model (plain-1) — does not generate images"), picker);
        Assert.Contains("value=\"mystery-1\"", picker);
        Assert.True(picker.Contains("proxy-a: mystery-model (mystery-1) — output unknown"), picker);

        // The value is the connection on the proxy, not the catalogued proxy SERVICE id. No capability
        // filter or automatic selection is allowed to remove the declared-no or unknown choices.
        Assert.DoesNotContain("value=\"proxy-a\"", picker);
        Assert.DoesNotContain("disabled", picker);
    }

    [Fact]
    public async Task An_unoffered_saved_connection_remains_visible_and_explicitly_clearable()
    {
        StubAgentHost agents = new(Agent("stale-image"));
        string html = await RenderEngineAsync(agents);
        string picker = PickerHtml(html);

        Assert.Contains("value=\"stale-image\"", picker);
        Assert.Contains("selected but not offered by this engine", picker);
        Assert.Contains("It is kept so saving another field does not silently drop it.", html);
        Assert.Contains("Clear and use engine default", html);
        Assert.Equal("stale-image", agents.Definition.ImageProxyConnectionId);
    }

    [Fact]
    public async Task Changing_only_the_image_connection_makes_the_real_save_dirty_and_preserves_it()
    {
        AgentDefinition original = Agent(string.Empty);
        StubAgentHost agents = new(original);
        var page = new Engine();

        SetProperty(page, "Agents", agents);
        SetField(page, "_original", original);
        SetField(page, "_draft", original.Clone());
        SetField(page, "_memory", new AgentMemory());
        SetField(page, "_isNew", false);

        AgentDefinition draft = (AgentDefinition)GetField(page, "_draft");
        MethodInfo changed = typeof(Engine).GetMethod("OnImageConnectionChanged", BindingFlags.Instance | BindingFlags.NonPublic);
        changed.Invoke(page, new object[] { new ChangeEventArgs { Value = "image-1" } });

        // These are the same private Dirty and SaveAsync the Save button uses. Reflection is limited to the
        // page's state because this project has HtmlRenderer but no component event-dispatch test package.
        Assert.True((bool)GetProperty(page, "Dirty"));

        MethodInfo save = typeof(Engine).GetMethod("SaveAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(save);
        await (Task)save.Invoke(page, null);

        Assert.NotNull(agents.Saved);
        Assert.Equal(string.Empty, agents.LastMemoryBaseSha);
        Assert.Equal("image-1", agents.Saved.ImageProxyConnectionId);
        Assert.Equal("image-1", draft.ImageProxyConnectionId);
        Assert.False((bool)GetProperty(page, "Dirty"));
    }

    private static AgentDefinition Agent(string imageConnectionId) => new()
    {
        Id = "agent-1",
        Name = "Agent One",
        Description = "Picker test",
        ImageProxyConnectionId = imageConnectionId,
        SystemPrompt = new AgentPrompt { Id = "sysPrompt", Tag = "Assistant", Text = "Test" }
    };

    private static async Task<string> RenderEngineAsync(StubAgentHost agents)
    {
        ServiceCollection services = new();
        services.AddSingleton<ICentralHost>(CreateCentralHost());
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

            // Static HtmlRenderer does not issue browser after-render notifications. Run the page's own first
            // render hook explicitly, then wait for the fire-and-forget model loads it starts.
            MethodInfo afterRender = typeof(Engine).GetMethod("OnAfterRenderAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            await (Task)afterRender.Invoke(page, new object[] { true });

            for (int attempt = 0; attempt < 100; attempt++)
            {
                string html = output.ToHtmlString();
                if (html.Contains("value=\"image-1\"") && !html.Contains("Asking "))
                    return html;

                await Task.Delay(10);
            }

            return output.ToHtmlString();
        });
    }

    private static string PickerHtml(string html)
    {
        int start = html.IndexOf("id=\"image-proxy-connection\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The image connection picker was not rendered.");
        int end = html.IndexOf("</select>", start, StringComparison.Ordinal);
        Assert.True(end > start, "The image connection picker was not closed.");
        return WebUtility.HtmlDecode(html.Substring(start, end - start));
    }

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

    private static ICentralHost CreateCentralHost()
    {
        // Only the directory and skill-list calls are needed to render this page. DispatchProxy keeps the
        // test stub small; any unexpected host call fails loudly instead of silently returning fake data.
        return DispatchProxy.Create<ICentralHost, StubCentralHost>();
    }

    private static object GetField(object instance, string name) =>
        typeof(Engine).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance);

    private static void SetField(object instance, string name, object value) =>
        typeof(Engine).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);

    private static object GetProperty(object instance, string name) =>
        typeof(Engine).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance);

    private static void SetProperty(object instance, string name, object value) =>
        typeof(Engine).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .SetValue(instance, value);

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
        public StubAgentHost(AgentDefinition definition) => Definition = definition;

        public AgentDefinition Definition { get; }
        public AgentDefinition Saved { get; private set; }

        public Task<List<string>> ListIdsAsync() => Task.FromResult(new List<string> { Definition.Id });
        public Task<AgentDefinition> GetAsync(string id) => Task.FromResult(Definition.Clone());

        public Task<AgentSaveResult> SaveAsync(AgentDefinition agent, string memoryBaseSha)
        {
            Saved = agent.Clone();
            LastMemoryBaseSha = memoryBaseSha;
            return Task.FromResult(new AgentSaveResult
            {
                Agent = agent.Clone(),
                MemoryBaseSha = memoryBaseSha ?? string.Empty
            });
        }

        public string LastMemoryBaseSha { get; private set; }
        public Task<AgentMemory> MemoryAsync(string id) => Task.FromResult(new AgentMemory());
        public Task<AgentMemory> WriteMemoryAsync(AgentMemoryWriteRequest request) => Task.FromResult(new AgentMemory());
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
            new("image-1", "image-model", OutputDeclared: true, GeneratesImages: true),
            new("plain-1", "plain-model", OutputDeclared: true, GeneratesImages: false),
            new("mystery-1", "mystery-model", OutputDeclared: false, GeneratesImages: false)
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
