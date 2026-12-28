using System;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using ES.Central.Ui.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// Card #45: the GLOBAL SYSTEM PROMPT panel on the Engine behaviour page (/proxyservers/settings).
///
/// ⚠️ This project's HTML renderer has NO FindElements (RoutineGroupToggleRenderTests records it), so no click
/// can be dispatched: the markup and the default/empty states are asserted from the emitted HTML, and the
/// save path is driven through the page's private methods by reflection, exactly as AgentMemoryPanelTests
/// does. No second conflict rule is simulated — the stub throws the engine's sentence and the test asserts
/// the page displays it without replacing the owner's text.
///
/// ⚠️ NO CAP IS ASSERTED ABSENT ON PURPOSE. The global prompt is uncapped (#41), so a test that looked for a
/// ceiling would be testing machinery this panel must never grow. What IS asserted is the size in BYTES and
/// that a 40 KB paste is shown and not refused.
/// </summary>
public sealed class GlobalPromptPanelTests
{
    private const string DefaultText = "## Machine\nYou are running on agent-box. Cite the card.";
    private const string CustomText = "## House rules\nBe brief. Cite the card.";

    // ------------------------------------------------------------------ 1. the pure rules

    [Fact]
    public void The_base_sha_is_the_digest_of_what_is_stored_not_of_the_default_in_force()
    {
        // ⚠️ THE TRAP. The reply's Sha is the digest of the text IN FORCE. When nothing is stored that is the
        // digest of the COMPOSED DEFAULT, while the engine's write compares the base against the digest of the
        // STORED FILE — which is empty. Echoing the reported sha back on a fresh engine is refused on the very
        // first save, so the panel sends the empty digest instead. (ES.Engine.UnitTests proves on the engine's
        // own code that these two digests differ; here the page-side rule is asserted.)
        GlobalPromptState fresh = State(isCustom: false, sha: "sha-of-the-default-text");

        Assert.Equal("sha-of-the-default-text", fresh.Sha);
        Assert.Equal(string.Empty, GlobalPromptPanel.BaseShaFor(fresh));
        Assert.Equal(GlobalPromptPanel.NoStoredPromptSha, GlobalPromptPanel.BaseShaFor(fresh));

        // A stored prompt IS compared digest for digest, so its own sha goes back untouched.
        Assert.Equal("sha-of-the-custom-text",
            GlobalPromptPanel.BaseShaFor(State(isCustom: true, sha: "sha-of-the-custom-text")));

        // Null is never sent as a sentinel: the base is always a real string, empty included.
        Assert.Equal(string.Empty, GlobalPromptPanel.BaseShaFor(null));
    }

    [Fact]
    public void The_write_request_carries_the_whole_text_the_base_and_the_panel_actor()
    {
        GlobalPromptWriteRequest request = GlobalPromptPanel.WriteRequest(
            State(isCustom: true, sha: "read-sha"), "new text");

        Assert.Equal("new text", request.Text);
        Assert.Equal("read-sha", request.BaseSha);
        Assert.Equal(GlobalPromptPanel.PanelActor, request.Actor);
        Assert.NotNull(request.BaseSha);

        // Null text becomes empty rather than being left to the transport; what empty MEANS is the engine's
        // rule, not the page's.
        Assert.Equal(string.Empty, GlobalPromptPanel.WriteRequest(State(false), null).Text);
    }

    [Fact]
    public void Which_value_is_in_force_reads_differently_for_custom_and_default()
    {
        Assert.Contains("custom prompt", GlobalPromptPanel.InForceLine(State(isCustom: true)));
        Assert.Contains("engine's default", GlobalPromptPanel.InForceLine(State(isCustom: false)));
        Assert.DoesNotContain("custom prompt", GlobalPromptPanel.InForceLine(State(isCustom: false)));
        Assert.Equal("unknown", GlobalPromptPanel.InForceLine(null));
    }

    [Theory]
    [InlineData("container", "docker container default", "/.dockerenv")]
    [InlineData("box", "bare-metal box default", "no container marker found")]
    public void Which_default_it_is_travels_with_the_box_fact_that_decided_it(
        string kind, string label, string evidence)
    {
        string line = GlobalPromptPanel.DefaultLine(
            State(isCustom: false, defaultKind: kind, defaultEvidence: evidence));

        Assert.Contains(label, line);
        Assert.Contains(evidence, line);

        // A choice nobody can inspect is indistinguishable from a guess: the evidence is never dropped.
        Assert.Contains("decided by", line);
    }

    [Fact]
    public void The_size_readout_names_bytes_and_says_uncapped()
    {
        Assert.Equal("40,960 bytes — uncapped: no size refuses a save.", GlobalPromptPanel.SizeLine(40960));
        Assert.Contains("uncapped", GlobalPromptPanel.SizeLine(0), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_panel_is_told_the_prompt_is_the_first_thing_and_reaches_new_sessions_only()
    {
        // The two facts the owner asked to be honest about: the cost (first call of every run, at the very
        // beginning of the history) and the timing (new sessions only, with the re-prefill reason).
        Assert.Contains("FIRST call of every run", GlobalPromptPanel.CostLine);
        Assert.Contains("very beginning of the history", GlobalPromptPanel.CostLine);

        Assert.Contains("NEW sessions only", GlobalPromptPanel.TimingLine);
        Assert.Contains("continued thread keeps the preface it began with", GlobalPromptPanel.TimingLine);
        Assert.Contains("full re-prefill", GlobalPromptPanel.TimingLine);

        // ⚠️ It must never promise that a running session learns the new text now.
        foreach (string promise in new[] { "right now", "immediately", "knows this now", "every agent knows" })
            Assert.DoesNotContain(promise, GlobalPromptPanel.TimingLine, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Provenance_is_shown_when_there_is_a_write_and_absent_when_there_is_none()
    {
        GlobalPromptState state = State(isCustom: true);
        state.LastChanged = "2026-12-27T12:00:00Z";
        state.LastActor = GlobalPromptPanel.PanelActor;

        Assert.Equal("Last changed 2026-12-27T12:00:00Z by owner (global prompt panel).",
            GlobalPromptPanel.ProvenanceLine(state));

        Assert.Null(GlobalPromptPanel.ProvenanceLine(State(isCustom: false)));
        Assert.Null(GlobalPromptPanel.ProvenanceLine(null));
    }

    [Fact]
    public void A_digest_is_shortened_the_way_the_engines_own_refusals_shorten_it()
    {
        Assert.Equal("abcdef012345", GlobalPromptPanel.ShaShort("abcdef0123456789abcdef"));
        Assert.Equal("(none)", GlobalPromptPanel.ShaShort(""));
        Assert.Equal("(none)", GlobalPromptPanel.ShaShort(null));
    }

    [Fact]
    public void An_engine_refusal_is_folded_to_one_readable_line_and_never_reworded()
    {
        string refusal = GlobalPromptPanel.RefusalLine(
            "Refused: someone else wrote the global system prompt since it was read.\nNothing was written.");

        Assert.StartsWith("Refused:", refusal);
        Assert.DoesNotContain("\n", refusal);
        Assert.Contains("someone else wrote the global system prompt", refusal);
        Assert.Equal("The engine refused the write without giving a reason.",
            GlobalPromptPanel.RefusalLine("  "));
    }

    // ------------------------------------------------------------------ 2. what the panel renders

    [Fact]
    public async Task On_an_engine_with_no_custom_value_the_panel_shows_the_default_its_size_and_which_default()
    {
        GlobalPromptState fresh = State(isCustom: false, defaultKind: "container",
            defaultEvidence: "/.dockerenv");

        string panel = PanelHtml(await RenderAsync(new StubGlobalPromptHost(fresh)));

        // The text in force — the engine's composed default — is in the editable textarea, so the owner sees
        // byte for byte what every run begins with.
        Assert.Contains("<textarea", panel);
        Assert.Contains("aria-label=\"Global system prompt\"", panel);
        Assert.Contains(WebUtility.HtmlEncode(DefaultText), panel);

        // Its size in BYTES, and that nothing bounds it.
        Assert.Contains($"{GlobalPromptPanel.ByteCount(DefaultText):N0} bytes", panel);
        Assert.Contains("uncapped", panel, StringComparison.OrdinalIgnoreCase);

        // WHICH value is in force and WHICH default, with the box fact that decided it.
        Assert.Contains("In force: the engine's default", panel);
        Assert.Contains("docker container default", panel);
        Assert.Contains("/.dockerenv", panel);
        Assert.DoesNotContain("a custom prompt stored on this engine", panel);
    }

    [Fact]
    public async Task The_panel_shows_the_bare_metal_default_when_that_is_the_one_composed()
    {
        GlobalPromptState fresh = State(isCustom: false, defaultKind: "box",
            defaultEvidence: "no container marker found");

        string panel = PanelHtml(await RenderAsync(new StubGlobalPromptHost(fresh)));

        Assert.Contains("bare-metal box default", panel);
        Assert.Contains("no container marker found", panel);
        Assert.DoesNotContain("docker container default", panel);
    }

    [Fact]
    public async Task A_custom_value_shows_its_sha_provenance_and_a_collapsed_recent_writes_list()
    {
        GlobalPromptState custom = State(isCustom: true, sha: "abcdef0123456789abcdef");
        custom.LastChanged = "2026-12-27T12:00:00Z";
        custom.LastActor = GlobalPromptPanel.PanelActor;
        custom.History.Add(new AgentMemoryWrite
        {
            At = "2026-12-27T12:00:00Z",
            Actor = GlobalPromptPanel.PanelActor,
            Bytes = GlobalPromptPanel.ByteCount(CustomText),
            Sha = "abcdef0123456789abcdef"
        });

        string panel = PanelHtml(await RenderAsync(new StubGlobalPromptHost(custom)));

        Assert.Contains("In force: a custom prompt stored on this engine", panel);
        Assert.Contains("(sha abcdef012345)", panel);          // twelve characters, not sixty-four
        Assert.DoesNotContain("abcdef0123456789abcdef", panel);
        Assert.Contains("Last changed 2026-12-27T12:00:00Z by owner (global prompt panel).", panel);

        // Collapsed, not open: a <details> the owner can open rather than a list pushed at them.
        Assert.Contains("<details", panel);
        Assert.Contains("Recent writes (1)", panel);
        Assert.Contains("2026-12-27T12:00:00Z — owner (global prompt panel) — "
                        + $"{GlobalPromptPanel.ByteCount(CustomText):N0} bytes", panel);
    }

    [Fact]
    public async Task A_fresh_engine_shows_no_provenance_and_no_history_at_all()
    {
        string panel = PanelHtml(await RenderAsync(new StubGlobalPromptHost(State(isCustom: false))));

        Assert.DoesNotContain("Last changed", panel);
        Assert.DoesNotContain("Recent writes", panel);
        Assert.DoesNotContain("<details", panel);
    }

    [Fact]
    public async Task The_panel_says_it_reaches_new_sessions_only_and_never_that_it_is_live_now()
    {
        string panel = PanelHtml(await RenderAsync(new StubGlobalPromptHost(State(isCustom: false))));

        Assert.Contains("NEW sessions only", panel);
        Assert.Contains("continued thread keeps the preface it began with", panel);
        Assert.Contains("full re-prefill", panel);
        Assert.Contains("FIRST call of every run", panel);
        Assert.Contains("very beginning of the history", panel);

        Assert.DoesNotContain("right now", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("every agent knows this", panel, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_forty_kilobyte_prompt_shows_its_number_and_nothing_stops_it()
    {
        // ⚠️ THE DECISION, NOT AN OMISSION. The global prompt is uncapped, so a big prompt is SHOWN in bytes,
        // and nothing refuses it. A cap readout here would be a ceiling nothing enforces.
        const int size = 40960;
        GlobalPromptState huge = State(isCustom: true);
        huge.Text = new string('x', size);
        huge.Bytes = size;

        string panel = PanelHtml(await RenderAsync(new StubGlobalPromptHost(huge)));

        Assert.Contains($"<strong>{size:N0} bytes</strong>", panel);

        // The readout counts the TEXT, not a number the engine reported: the panel's own measure is what the
        // owner watching the box type sees.
        Assert.Equal(40, GlobalPromptPanel.ByteCount(new string('é', 20)));

        // No cap machinery, in any of its shapes: no ceiling named, no over-cap warning, no alert.
        Assert.DoesNotContain("over cap", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cap bytes", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ceiling", panel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("role=\"alert\"", panel);

        // The save control is still offered, and not disabled by the size.
        Assert.DoesNotContain("disabled", ContainingButton(panel, "Save global prompt"));
    }

    [Fact]
    public async Task The_panel_and_the_form_keep_their_own_storages()
    {
        StubSettingsHost settings = new();
        StubGlobalPromptHost prompt = new(State(isCustom: true, sha: "sha-1"));
        EngineSettings page = null;

        string html = await RenderAsync(prompt, settings, p => page = p);

        // Two panels on one page, and neither has written anything to reach it.
        Assert.Contains("id=\"engine-settings-form\"", html);
        Assert.Contains("id=\"global-prompt-panel\"", html);
        Assert.Null(settings.Saved);
        Assert.Null(prompt.Written);

        // Saving the PROMPT writes the prompt RPC only.
        SetField(page, "_promptText", CustomText);
        await InvokePageTask(page, "SavePromptAsync");

        Assert.NotNull(prompt.Written);
        Assert.Null(settings.Saved);
        Assert.Equal(1, prompt.Writes);

        // Saving the FORM writes the settings bag only — it never reaches for the prompt RPC.
        await InvokePageTask(page, "SaveAsync");

        Assert.NotNull(settings.Saved);
        Assert.Equal(1, prompt.Writes);

        // The bag the form writes is the nine catalogue keys, and the prompt is not one of them.
        Assert.Equal(EngineSettingCatalogue.All.Count, settings.Saved.Count);
        Assert.DoesNotContain(settings.Saved.Keys, key =>
            key.Contains("PROMPT", StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ 3. the save and reload path

    [Fact]
    public async Task A_save_sends_the_base_the_panel_read_and_the_reload_reads_the_engines_answer()
    {
        GlobalPromptState read = State(isCustom: false, sha: "the-defaults-digest");
        GlobalPromptState written = State(isCustom: true, sha: "new-sha");
        written.LastChanged = "2026-12-27T12:00:00Z";
        written.LastActor = GlobalPromptPanel.PanelActor;

        StubGlobalPromptHost host = new(read) { WriteResult = written };
        EngineSettings page = null;
        await RenderAsync(host, capture: p => page = p);

        SetField(page, "_promptText", CustomText);
        await InvokePageTask(page, "SavePromptAsync");

        // The base is the digest of the STORED file, not the digest of the default that was in force — the
        // difference between a first save that lands and one the engine refuses.
        Assert.NotNull(host.Written);
        Assert.Equal(string.Empty, host.Written.BaseSha);
        Assert.Equal(CustomText, host.Written.Text);
        Assert.Equal(GlobalPromptPanel.PanelActor, host.Written.Actor);

        // The snapshot becomes the engine's reply, and the owner is told the honest timing.
        Assert.Same(written, GetField(page, "_prompt"));
        Assert.Equal(CustomText, (string)GetField(page, "_promptText"));
        Assert.Contains("new sessions only",
            (string)GetField(page, "_promptMessage"), StringComparison.OrdinalIgnoreCase);
        Assert.Null(GetField(page, "_promptError"));

        // A reload asks the engine again rather than trusting what the panel last held.
        await InvokePageTask(page, "LoadPromptAsync");
        Assert.Equal(2, host.Reads);
        Assert.Same(written, GetField(page, "_prompt"));
    }

    [Fact]
    public async Task A_base_that_moved_under_the_panel_is_refused_in_one_line_and_the_text_is_preserved()
    {
        const string engineRefusal =
            "Refused: someone else wrote this global system prompt since it was read — the file is now 40 bytes "
            + "(sha abcdef012345), not the (none) this write was based on. Nothing was written.";

        StubGlobalPromptHost host = new(State(isCustom: false))
        {
            WriteError = new InvalidOperationException(engineRefusal)
        };
        EngineSettings page = null;
        await RenderAsync(host, capture: p => page = p);

        SetField(page, "_promptText", "the owner's attempted text");
        await InvokePageTask(page, "SavePromptAsync");

        // The engine's own sentence, folded to one line, is what the panel shows — no second conflict rule.
        Assert.Equal(engineRefusal, GetField(page, "_promptError"));
        Assert.DoesNotContain("\n", (string)GetField(page, "_promptError"));

        // The attempted text is NOT replaced, and the snapshot is still the version the write was based on.
        Assert.Equal("the owner's attempted text", (string)GetField(page, "_promptText"));
        Assert.False(((GlobalPromptState)GetField(page, "_prompt")).IsCustom);
        Assert.Null(GetField(page, "_promptMessage"));

        // The write really was attempted with the base the panel read: a refusal is the engine's answer, not
        // the panel declining to try.
        Assert.Equal(string.Empty, host.Written.BaseSha);
        Assert.Equal("the owner's attempted text", host.Written.Text);
    }

    [Fact]
    public async Task A_refused_write_is_rendered_as_an_alert_with_the_engines_sentence()
    {
        const string engineRefusal =
            "Refused: someone else wrote this global system prompt since it was read. Nothing was written.";

        StubGlobalPromptHost host = new(State(isCustom: false))
        {
            WriteError = new InvalidOperationException(engineRefusal)
        };

        // A refusal can only happen after a save, and there is no click: the save is invoked on the captured
        // page and the page is then RE-RENDERED, so what is asserted is the markup a person would read.
        string html = await RenderAsync(host, edit: async page =>
        {
            SetField(page, "_promptText", "attempt");
            await InvokePageTask(page, "SavePromptAsync");
        });

        string panel = PanelHtml(html);
        Assert.Contains("role=\"alert\"", panel);
        Assert.Contains(WebUtility.HtmlEncode(engineRefusal), panel);

        // The owner's text is still in the box beside the refusal, not silently discarded.
        Assert.Contains(">attempt</textarea>", panel);
        Assert.DoesNotContain("saved", panel, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_prompt_that_cannot_be_read_says_so_and_offers_no_textarea_to_edit()
    {
        StubGlobalPromptHost host = new(State(isCustom: false))
        {
            ReadError = new InvalidOperationException("the engine is not answering")
        };

        string panel = PanelHtml(await RenderAsync(host));

        Assert.Contains("unavailable", panel);
        Assert.Contains("the engine is not answering", panel);
        Assert.DoesNotContain("<textarea", panel);

        // The save control is offered but disabled: there is no snapshot to base a write on.
        Assert.Contains("disabled", ContainingButton(panel, "Save global prompt"));
    }

    // ------------------------------------------------------------------ 4. the captions that moved

    [Fact]
    public async Task The_page_lede_describes_a_page_that_also_holds_the_global_system_prompt()
    {
        string html = await RenderAsync(new StubGlobalPromptHost(State(isCustom: false)));

        Assert.Contains("global system prompt", html);
        Assert.DoesNotContain("What happens when a run gets long, and what an agent may be handed", html);

        // The page keeps its name. (The <PageTitle> is not part of the emitted body, so the heading is what
        // an assertion can reach here.)
        Assert.Contains("<h1>Engine behaviour</h1>", html);
        Assert.Contains("/proxyservers", html);
    }

    [Fact]
    public async Task The_engine_behaviour_button_no_longer_describes_only_deadlines_and_the_image_cap()
    {
        ServiceCollection services = new();
        services.AddSingleton<IProxyHost>(new StubProxyHost());
        services.AddSingleton<NavigationManager>(_ => new StubNavigationManager());
        await using ServiceProvider provider = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(provider, NullLoggerFactory.Instance);

        string html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent output = await renderer.RenderComponentAsync<ProxyServers>();
            await output.QuiescenceTask;
            return output.ToHtmlString();
        });

        // The button keeps its name and now names the prompt too.
        Assert.Contains("engine behaviour", html);
        Assert.Contains("global system prompt", html);
        Assert.DoesNotContain("Deadlines, summarisation and the image cap", html);
    }

    // ------------------------------------------------------------------ helpers

    private static GlobalPromptState State(
        bool isCustom,
        string sha = "",
        string defaultKind = "box",
        string defaultEvidence = "no container marker found") => new()
    {
        Text = isCustom ? CustomText : DefaultText,
        Bytes = GlobalPromptPanel.ByteCount(isCustom ? CustomText : DefaultText),
        Sha = sha,
        State = isCustom ? "custom" : "default",
        IsCustom = isCustom,
        DefaultText = DefaultText,
        DefaultBytes = GlobalPromptPanel.ByteCount(DefaultText),
        DefaultKind = defaultKind,
        DefaultEvidence = defaultEvidence
    };

    private static async Task<string> RenderAsync(
        StubGlobalPromptHost prompt,
        StubSettingsHost settings = null,
        Action<EngineSettings> capture = null,
        Func<EngineSettings, Task> edit = null)
    {
        ServiceCollection services = new();
        services.AddSingleton<IEngineSettingsHost>(settings ?? new StubSettingsHost());
        services.AddSingleton<IEngineGlobalPromptHost>(prompt);
        services.AddSingleton<NavigationManager>(_ => new StubNavigationManager());

        await using ServiceProvider provider = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            EngineSettings page = null;

            HtmlRootComponent output = await renderer.RenderComponentAsync<CaptureSettings>(
                ParameterView.FromDictionary(new Dictionary<string, object>
                {
                    [nameof(CaptureSettings.Page)] = new Action<EngineSettings>(p =>
                    {
                        page = p;
                        capture?.Invoke(p);
                    })
                }));
            await output.QuiescenceTask;

            // ⚠️ There is no click: a state only a save can produce is reached by driving the page's own
            // private method and rendering again, which is what NotifyAsync is for.
            if (edit != null)
            {
                Assert.NotNull(page);
                await edit(page);
                await InvokePageTask(page, "NotifyAsync");
            }

            return output.ToHtmlString();
        });
    }

    private static string PanelHtml(string html)
    {
        int start = html.IndexOf("id=\"global-prompt-panel\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The global prompt panel was not rendered.");
        return WebUtility.HtmlDecode(html.Substring(start));
    }

    private static string ContainingButton(string html, string text)
    {
        int at = html.IndexOf(text, StringComparison.Ordinal);
        Assert.True(at >= 0, $"Could not find '{text}' in the rendered panel.");
        int start = html.LastIndexOf("<button", at, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Could not find the button containing '{text}'.");
        int end = html.IndexOf("</button>", at, StringComparison.Ordinal);
        Assert.True(end > start);
        return html.Substring(start, end - start);
    }

    private static async Task InvokePageTask(EngineSettings page, string name)
    {
        MethodInfo method = typeof(EngineSettings).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        await (Task)method.Invoke(page, null);
    }

    private static object GetField(object instance, string name) =>
        typeof(EngineSettings).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance);

    private static void SetField(object instance, string name, object value) =>
        typeof(EngineSettings).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);

    /// <summary>Captures the real page so a test can read what it read and drive its own save.</summary>
    private sealed class CaptureSettings : IComponent
    {
        private RenderHandle _renderHandle;
        [Parameter] public Action<EngineSettings> Page { get; set; }
        public void Attach(RenderHandle renderHandle) => _renderHandle = renderHandle;

        public Task SetParametersAsync(ParameterView parameters)
        {
            parameters.SetParameterProperties(this);
            _renderHandle.Render(builder =>
            {
                builder.OpenComponent<EngineSettings>(0);
                builder.AddComponentReferenceCapture(1, captured => Page?.Invoke((EngineSettings)captured));
                builder.CloseComponent();
            });
            return Task.CompletedTask;
        }
    }

    private sealed class StubSettingsHost : IEngineSettingsHost
    {
        public Dictionary<string, string> Saved { get; private set; }

        public Task<Dictionary<string, string>> GetAsync() =>
            Task.FromResult(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

        public Task SaveAsync(Dictionary<string, string> values)
        {
            Saved = values;
            return Task.CompletedTask;
        }
    }

    private sealed class StubGlobalPromptHost : IEngineGlobalPromptHost
    {
        private GlobalPromptState _state;

        public StubGlobalPromptHost(GlobalPromptState state) => _state = state;

        public Exception ReadError { get; init; }
        public Exception WriteError { get; init; }
        public GlobalPromptState WriteResult { get; init; }
        public GlobalPromptWriteRequest Written { get; private set; }
        public int Reads { get; private set; }
        public int Writes { get; private set; }

        public Task<GlobalPromptState> ReadAsync()
        {
            Reads++;
            return ReadError != null
                ? Task.FromException<GlobalPromptState>(ReadError)
                : Task.FromResult(_state);
        }

        public Task<GlobalPromptState> WriteAsync(GlobalPromptWriteRequest request)
        {
            Writes++;
            Written = request;

            if (WriteError != null)
                return Task.FromException<GlobalPromptState>(WriteError);

            GlobalPromptState answer = WriteResult ?? _state;

            // ⚠️ The engine's state MOVES on a successful write, so the stub has to move with it — otherwise a
            // reload after a save reads a snapshot the engine would no longer be in.
            _state = answer;

            return Task.FromResult(answer);
        }

        public Task<GlobalPromptState> RevertAsync(string baseSha, string actor) =>
            throw new NotSupportedException("Card #46 owns the revert; this panel must not call it.");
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
        public StubNavigationManager() =>
            Initialize("http://localhost/", "http://localhost/proxyservers/settings");

        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }
}
