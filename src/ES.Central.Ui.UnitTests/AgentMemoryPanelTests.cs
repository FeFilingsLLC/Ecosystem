using System.Net;
using System.Reflection;
using System.Text;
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
/// Card 39, console half: memory is a byte-capped FILE with two writers. These tests render the real Engine
/// page (this project's HtmlRenderer has no FindElements/ClickAsync) and drive its private save methods through
/// reflection, as AgentImageConnectionPickerTests does. No engine or second conflict rule is simulated here:
/// the stub throws the engine's sentence and the test asserts that the page displays it without replacing text.
/// </summary>
public sealed class AgentMemoryPanelTests
{
    [Fact]
    public async Task Empty_memory_is_a_normal_empty_state_not_an_error()
    {
        string html = await RenderEngineAsync(new StubAgentHost(Memory()));
        string panel = PanelHtml(html);

        Assert.Contains("This agent has no memory yet.", panel);
        string empty = ContainingElement(panel, "This agent has no memory yet.");
        Assert.Contains("small muted", empty);
        Assert.DoesNotContain("notice bad", empty);
        Assert.DoesNotContain("role=\"alert\"", empty);
    }

    [Fact]
    public async Task The_readout_counts_utf8_bytes_for_non_ascii_memory()
    {
        const string text = "café ☕";
        Assert.Equal(6, text.Length);
        Assert.Equal(9, Encoding.UTF8.GetByteCount(text));
        Assert.Equal(9, AgentMemoryPanel.ByteCount(text));
        Assert.True(AgentMemoryPanel.ByteCount(text) > text.Length);

        AgentMemory memory = Memory(text: text, bytes: 9, capBytes: 100);
        string panel = PanelHtml(await RenderEngineAsync(new StubAgentHost(memory)));

        Assert.Contains("<strong>9 / 100 bytes</strong>", panel);
        Assert.DoesNotContain("<strong>6 / 100 bytes</strong>", panel);
    }

    [Theory]
    [InlineData("engine", "the engine default of 4,096 bytes")]
    [InlineData("default", "the engine's literal default of 4,096 bytes")]
    [InlineData("agent", "this agent's own cap of 4,096 bytes")]
    public async Task The_cap_readout_names_the_level_that_supplied_it(string source, string expected)
    {
        AgentMemory memory = Memory(capBytes: 4096, capSource: source);
        string panel = PanelHtml(await RenderEngineAsync(new StubAgentHost(memory)));

        Assert.Contains(expected, panel);
        Assert.Equal(expected, AgentMemoryPanel.CapSourceLabel(source, 4096));
    }

    [Fact]
    public void An_over_cap_attempt_warns_with_current_attempted_and_cap_bytes()
    {
        string warning = AgentMemoryPanel.OverCapWarning(currentBytes: 3, attemptedText: "café ☕", capBytes: 8);

        Assert.NotNull(warning);
        Assert.Contains("current size 3 bytes", warning);
        Assert.Contains("attempted size 9 bytes", warning);
        Assert.Contains("cap 8 bytes", warning);
        Assert.Contains("never trims", warning);
        Assert.Null(AgentMemoryPanel.OverCapWarning(3, "café", 8));
        Assert.Null(AgentMemoryPanel.OverCapWarning(3, "   ", 1));
    }

    [Fact]
    public async Task The_rendered_warning_uses_the_current_draft_not_string_length()
    {
        StubAgentHost agents = new(Memory(text: "abc", bytes: 3, capBytes: 8));
        string panel = PanelHtml(await RenderEngineAsync(agents, page =>
        {
            AgentDefinition draft = (AgentDefinition)GetField(page, "_draft");
            draft.Memory = "café ☕";
        }));

        Assert.Contains("current size 3 bytes", panel);
        Assert.Contains("attempted size 9 bytes", panel);
        Assert.Contains("cap 8 bytes", panel);
        Assert.Contains("<strong>9 / 8 bytes</strong>", panel);
    }

    [Fact]
    public async Task The_panel_promises_new_sessions_not_immediate_agent_knowledge()
    {
        string panel = PanelHtml(await RenderEngineAsync(new StubAgentHost(Memory())));

        // ⚠️ These three used to be found in the VISIBLE paragraph under the textarea. That paragraph became part of
        // the Memory file label's tooltip, which is still inside the panel HTML above, so the promises are checked
        // in the same place — but the tooltip capitalises START/NEW the way every other Engine page tooltip does, so
        // the match has to ignore case or the promise looks unkept when it is only spelled differently.
        Assert.Contains("new sessions", panel, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("continued thread keeps the memory it began with", panel, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("A stale line is worse than no line.", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("the agent will", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("knows it now", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("right away", panel, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_panel_shows_provenance_and_the_memory_path()
    {
        AgentMemory memory = Memory(
            text: "remember this",
            bytes: 13,
            lastChanged: "2026-12-27T12:00:00Z",
            lastActor: "agent-1");
        memory.History.Add(new AgentMemoryWrite
        {
            At = "2026-12-27T12:00:00Z",
            Actor = "agent-1",
            Bytes = 13,
            Sha = "abc"
        });

        string panel = PanelHtml(await RenderEngineAsync(new StubAgentHost(memory)));

        Assert.Contains("/rt/appData/memory/agent-1.md", panel);
        Assert.Contains("Last changed 2026-12-27T12:00:00Z by agent-1.", panel);
        Assert.Contains("Recent writes (1)", panel);
        Assert.Contains("2026-12-27T12:00:00Z — agent-1 — 13 bytes", panel);
    }

    [Fact]
    public async Task A_moved_base_shows_the_engines_refusal_and_preserves_the_attempt()
    {
        const string engineRefusal = "Refused: someone else wrote this agent's memory since it was read — nothing was written.";
        AgentMemory snapshot = Memory(text: "old", bytes: 3, sha: "old-sha");
        StubAgentHost agents = new(snapshot)
        {
            WriteError = new InvalidOperationException(engineRefusal)
        };
        Engine page = new();
        SetProperty(page, "Agents", agents);
        SetField(page, "_draft", new AgentDefinition { Id = "agent-1", Memory = "owner's attempted text" });
        SetField(page, "_original", new AgentDefinition { Id = "agent-1", Memory = "old" });
        SetField(page, "_memory", snapshot);

        await InvokePageTask(page, "SaveMemoryAsync");

        Assert.Equal("owner's attempted text", ((AgentDefinition)GetField(page, "_draft")).Memory);
        Assert.Equal(engineRefusal, GetField(page, "_memoryError"));
        Assert.NotNull(agents.Written);
        Assert.Equal("old-sha", agents.Written.BaseSha);
        Assert.Equal("owner's attempted text", agents.Written.Text);
        Assert.Equal(AgentMemoryPanel.PanelActor, agents.Written.Actor);
    }

    [Fact]
    public void The_page_write_request_always_carries_a_base_even_for_empty_memory()
    {
        AgentMemoryWriteRequest request = AgentMemoryPanel.WriteRequest("agent-1", "new", new AgentMemory());

        Assert.NotNull(request.BaseSha);
        Assert.Equal(string.Empty, request.BaseSha);
        Assert.Equal("agent-1", request.AgentId);
        Assert.Equal("new", request.Text);

        // The conflict decision is not re-derived here: the exact base goes to the engine, whose refusal the
        // preceding test renders. Null must never become an "untracked client" sentinel on this path.
        Assert.Equal(string.Empty, AgentMemoryPanel.WriteRequest("agent-1", "new", null).BaseSha);
    }

    [Fact]
    public async Task A_whole_agent_conflict_is_also_shown_and_not_saved()
    {
        const string engineRefusal = "The agent was not saved: Refused: someone else wrote this agent's memory since it was read.";
        StubAgentHost agents = new(Memory(sha: "old-sha"))
        {
            SaveError = new InvalidOperationException(engineRefusal)
        };
        Engine page = new();
        SetProperty(page, "Agents", agents);
        SetField(page, "_draft", new AgentDefinition { Id = "agent-1", Name = "edited", Memory = "attempt" });
        SetField(page, "_original", new AgentDefinition { Id = "agent-1", Name = "old", Memory = "old" });
        SetField(page, "_memory", Memory(sha: "old-sha"));

        await InvokePageTask(page, "SaveAsync");

        Assert.Null(agents.Saved);
        Assert.Equal("old-sha", agents.LastMemoryBaseSha);
        Assert.Contains(engineRefusal, (string)GetField(page, "_error"));
        Assert.DoesNotContain("\n", (string)GetField(page, "_error"));
        Assert.Equal("attempt", ((AgentDefinition)GetField(page, "_draft")).Memory);
    }

    [Fact]
    public async Task A_successful_narrow_write_refreshes_the_snapshot_and_definition_baseline()
    {
        AgentMemory saved = Memory(text: "saved", bytes: 5, sha: "new-sha");
        saved.LastChanged = "2026-12-27T12:00:00Z";
        saved.LastActor = AgentMemoryPanel.PanelActor;
        StubAgentHost agents = new(Memory(text: "old", bytes: 3, sha: "old-sha"))
        {
            WriteResult = saved
        };
        Engine page = new();
        SetProperty(page, "Agents", agents);
        SetField(page, "_draft", new AgentDefinition { Id = "agent-1", Memory = "saved" });
        SetField(page, "_original", new AgentDefinition { Id = "agent-1", Memory = "old" });
        SetField(page, "_memory", Memory(text: "old", bytes: 3, sha: "old-sha"));

        await InvokePageTask(page, "SaveMemoryAsync");

        AgentMemory snapshot = (AgentMemory)GetField(page, "_memory");
        Assert.Same(saved, snapshot);
        Assert.Equal("new-sha", snapshot.Sha);
        Assert.Equal("saved", ((AgentDefinition)GetField(page, "_original")).Memory);
        Assert.Null(GetField(page, "_memoryError"));
        Assert.Contains("new sessions", (string)GetField(page, "_memoryStatus"));
    }

    [Fact]
    public async Task A_whole_agent_save_keeps_the_reply_sha_when_provenance_refresh_fails()
    {
        StubAgentHost agents = new(Memory(text: "old", bytes: 3, sha: "old-sha"))
        {
            SaveSha = "new-sha",
            ReadError = new InvalidOperationException("history unavailable")
        };
        Engine page = new();
        SetProperty(page, "Agents", agents);
        SetField(page, "_draft", new AgentDefinition { Id = "agent-1", Memory = "saved" });
        SetField(page, "_original", new AgentDefinition { Id = "agent-1", Memory = "old" });
        SetField(page, "_memory", Memory(text: "old", bytes: 3, sha: "old-sha", capBytes: 4096));

        await InvokePageTask(page, "SaveAsync");

        AgentMemory snapshot = (AgentMemory)GetField(page, "_memory");
        Assert.Equal("new-sha", snapshot.Sha);
        Assert.Equal("saved", snapshot.Text);
        Assert.Equal(4096, snapshot.CapBytes);
        Assert.Contains("could not be refreshed", (string)GetField(page, "_memoryError"));
        Assert.Equal("saved", (string)GetField(page, "_status"));
    }

    [Fact]
    public async Task A_run_in_flight_does_not_disable_the_memory_editor()
    {
        string panel = PanelHtml(await RenderEngineAsync(new StubAgentHost(Memory()), page =>
            SetField(page, "_running", true)));

        string textarea = ContainingElement(panel, "aria-label=\"Agent memory file\"");
        Assert.DoesNotContain("disabled", textarea);
        Assert.Contains("Save memory file", panel);
    }

    private static AgentMemory Memory(
        string text = "",
        int bytes = 0,
        string sha = "",
        int capBytes = 4096,
        string capSource = "engine",
        string lastChanged = "",
        string lastActor = "") => new()
    {
        Text = text,
        Bytes = bytes,
        Sha = sha,
        CapBytes = capBytes,
        CapSource = capSource,
        LastChanged = lastChanged,
        LastActor = lastActor
    };

    private static async Task<string> RenderEngineAsync(StubAgentHost agents, Action<Engine> edit = null)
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
            MethodInfo afterRender = typeof(Engine).GetMethod("OnAfterRenderAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            await (Task)afterRender.Invoke(page, new object[] { true });

            for (int attempt = 0; attempt < 100; attempt++)
            {
                if (!IsLoading(page) && GetField(page, "_draft") != null)
                    break;

                await Task.Delay(10);
            }

            Assert.NotNull(GetField(page, "_draft"));
            if (edit != null)
            {
                edit(page);
                await InvokePageTask(page, "NotifyAsync");
            }

            return output.ToHtmlString();
        });
    }

    private static bool IsLoading(Engine page) => (bool)GetField(page, "_loading");

    private static string PanelHtml(string html)
    {
        int start = html.IndexOf("id=\"agent-memory-panel\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The memory panel was not rendered.");
        int end = html.IndexOf("Memory cap (bytes)", start, StringComparison.Ordinal);
        Assert.True(end > start, "The memory panel's following cap field was not rendered.");
        return WebUtility.HtmlDecode(html.Substring(start, end - start));
    }

    private static string ContainingElement(string html, string text)
    {
        int textAt = html.IndexOf(text, StringComparison.Ordinal);
        Assert.True(textAt >= 0, $"Could not find '{text}' in the rendered panel.");
        int divStart = html.LastIndexOf("<div", textAt, StringComparison.Ordinal);
        int textareaStart = html.LastIndexOf("<textarea", textAt, StringComparison.Ordinal);
        bool isTextarea = textareaStart > divStart;
        int start = isTextarea ? textareaStart : divStart;
        Assert.True(start >= 0, $"Could not find the element containing '{text}'.");
        int end = html.IndexOf(isTextarea ? "</textarea>" : "</div>", textAt, StringComparison.Ordinal);
        Assert.True(end > start);
        return html.Substring(start, end - start);
    }

    private static ICentralHost CreateCentralHost() => DispatchProxy.Create<ICentralHost, StubCentralHost>();

    private static async Task InvokePageTask(Engine page, string name)
    {
        MethodInfo method = typeof(Engine).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        await (Task)method.Invoke(page, null);
    }

    private static object GetField(object instance, string name) =>
        typeof(Engine).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance);

    private static void SetField(object instance, string name, object value) =>
        typeof(Engine).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);

    private static void SetProperty(object instance, string name, object value) =>
        typeof(Engine).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .SetValue(instance, value);

    /// <summary>Captures the real page so the test can invoke its browser-only first-render hook.</summary>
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
        private readonly AgentMemory _memory;
        public StubAgentHost(AgentMemory memory) => _memory = memory;
        public Exception WriteError { get; init; }
        public Exception SaveError { get; init; }
        public Exception ReadError { get; init; }
        public AgentMemory WriteResult { get; init; }
        public string SaveSha { get; init; }
        public AgentMemoryWriteRequest Written { get; private set; }
        public AgentDefinition Saved { get; private set; }
        public string LastMemoryBaseSha { get; private set; }

        public Task<List<string>> ListIdsAsync() => Task.FromResult(new List<string> { "agent-1" });
        public Task<AgentDefinition> GetAsync(string id) => Task.FromResult(new AgentDefinition
        {
            Id = id,
            Name = "Agent One",
            SystemPrompt = new AgentPrompt { Id = "sysPrompt", Tag = "Assistant", Text = "Test" },
            Memory = _memory.Text
        });
        public Task<AgentMemory> MemoryAsync(string id) => ReadError != null
            ? Task.FromException<AgentMemory>(ReadError)
            : Task.FromResult(_memory);

        public Task<AgentMemory> WriteMemoryAsync(AgentMemoryWriteRequest request)
        {
            Written = request;
            return WriteError != null
                ? Task.FromException<AgentMemory>(WriteError)
                : Task.FromResult(WriteResult ?? _memory);
        }

        public Task<AgentSaveResult> SaveAsync(AgentDefinition agent, string memoryBaseSha)
        {
            LastMemoryBaseSha = memoryBaseSha;
            if (SaveError != null)
                return Task.FromException<AgentSaveResult>(SaveError);
            Saved = agent.Clone();
            return Task.FromResult(new AgentSaveResult
            {
                Agent = agent.Clone(),
                MemoryBaseSha = SaveSha ?? memoryBaseSha
            });
        }

        public Task DeleteAsync(string id) => throw new NotSupportedException();
        public Task<List<AgentToolRow>> ToolsAsync(string agentId) => Task.FromResult(new List<AgentToolRow>());
    }

    private sealed class StubProxyHost : IProxyHost
    {
        public Task<List<ProxyRow>> ListAsync() => Task.FromResult(new List<ProxyRow>());
        public Task<List<ProxyModelRow>> ModelsAsync(string url) => Task.FromResult(new List<ProxyModelRow>());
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
