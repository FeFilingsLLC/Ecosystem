using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using ES.Central.Ui.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// Card #46: the "Revert to default" button in the global system prompt panel — that it ASKS FIRST, that it
/// says exactly what it erases, and that afterwards the panel shows the DEFAULT rather than an empty editor.
///
/// ⚠️ This project's HTML renderer has NO FindElements (GlobalPromptPanelTests records it), so no click can
/// be dispatched: the emitted MARKUP is asserted, and the two-click flow is driven through the page's own
/// private methods by reflection — the first call opens the confirm, the second calls the RPC. That is the
/// same convention the panel's own tests use, and it is the reason the confirm TEXT is what is asserted
/// verbatim: the text is the deliverable the owner asked for.
///
/// ⚠️ NO CAP IS ASSERTED PRESENT, anywhere: the prompt is uncapped (#41), so a revert cannot be refused for
/// being too large. The only refusal a revert can get is the conflict rule, and the stub throws the engine's
/// sentence so the page displays it without re-wording it.
/// </summary>
public sealed class GlobalPromptRevertPanelTests
{
    private const string DefaultText = "## Machine\nYou are running on agent-box. Cite the card.";
    private const string CustomText = "## House rules\nBe brief. Cite the card.";

    // ------------------------------------------------------------------ 1. the pure revert rules

    [Fact]
    public void A_custom_value_byte_for_byte_the_default_is_shown_as_the_default_and_nothing_is_offered()
    {
        // ⚠️ THE IMPLEMENTER'S QUESTION, ANSWERED (#46, the card's recommendation taken): a custom value that
        // IS the default reads as the default. The engine calls it custom because the FILE exists, but a
        // "Revert to default" button on a prompt that is already the default is a button that does nothing —
        // the owner's next click is spent discovering that.
        GlobalPromptState same = State(isCustom: true);
        same.Text = DefaultText;                      // the flag says custom; the bytes say default

        Assert.False(GlobalPromptPanel.HasCustomToRevert(same));

        // Nothing to confirm either: a confirm for an action with nothing to do is noise.
        Assert.Null(GlobalPromptPanel.RevertConfirmLine(same));

        // A genuinely different custom value IS revertable, whatever the bytes' size.
        Assert.True(GlobalPromptPanel.HasCustomToRevert(State(isCustom: true)));

        // The flag is only the last witness: with the flag false there is nothing to revert whatever the
        // text, and with no default text from the engine at all the flag is all there is to go on.
        Assert.False(GlobalPromptPanel.HasCustomToRevert(State(isCustom: false)));
        Assert.False(GlobalPromptPanel.HasCustomToRevert(null));

        GlobalPromptState noDefault = State(isCustom: true);
        noDefault.DefaultText = string.Empty;
        Assert.True(GlobalPromptPanel.HasCustomToRevert(noDefault));
    }

    [Fact]
    public void The_confirm_says_what_goes_and_what_comes_back_in_bytes()
    {
        // ⚠️ THE OWNER'S REQUIREMENT, in place: "this discards your custom text (N bytes) and returns the
        // engine's default (M bytes)". Both sizes in BYTES, measured the way the engine measures them.
        GlobalPromptState custom = State(isCustom: true);

        string confirm = GlobalPromptPanel.RevertConfirmLine(custom);

        Assert.NotNull(confirm);
        Assert.Contains($"{GlobalPromptPanel.ByteCount(CustomText):N0} bytes", confirm);
        Assert.Contains($"the engine's default ({GlobalPromptPanel.ByteCount(DefaultText):N0} bytes)", confirm);
        Assert.Contains("discards the custom prompt", confirm);

        // It says the default is composed HERE, for this box — the owner's per-box clause, one clause.
        Assert.Contains("this box", confirm, StringComparison.OrdinalIgnoreCase);

        // And which default comes back, with the box fact that decided it.
        Assert.Contains("docker container default", GlobalPromptPanel.RevertReturnsLine(custom));
        Assert.Contains("/.dockerenv", GlobalPromptPanel.RevertReturnsLine(custom));

        // ⚠️ NO CAP WORDING. Uncapped (#41): a revert cannot be refused for being too large, so nothing here
        // may imply a ceiling that would refuse it.
        foreach (string forbidden in new[] { "cap", "ceiling", "too large", "limit" })
            Assert.DoesNotContain(forbidden, confirm, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_confirm_says_plainly_that_the_custom_text_cannot_be_recovered()
    {
        // ⚠️ THE HONESTY #46 TURNS ON, AND IT MUST NOT BE SOFTENED. #39's provenance sidecar keeps At, Actor,
        // Bytes and Sha — NO TEXT — and the revert DELETES the file. So there is no undo, and the confirm
        // says so in words rather than implying one.
        string clause = GlobalPromptPanel.NotRecoverableClause;

        Assert.Contains("cannot be recovered", clause);
        Assert.Contains("never the text", clause);
        Assert.Contains("no other copy", clause);

        // The four things the trail DOES keep, so the sentence is checkable against the sidecar.
        Assert.Contains("when", clause);
        Assert.Contains("who", clause);
        Assert.Contains("bytes", clause);
        Assert.Contains("digest", clause);

        // ⚠️ It must never promise a way back that does not exist.
        foreach (string promise in new[] { "can be undone", "you can restore", "restore it", "recover it from",
                                           "undo", "revert it back", "get it back" })
            Assert.DoesNotContain(promise, clause, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_confirm_says_it_does_not_touch_any_agents_memory_file()
    {
        // The global prompt lives in the agents' memory namespace under a reserved name, so "revert" is
        // exactly when a reader assumes it reached further.
        string clause = GlobalPromptPanel.NotAgentMemoryClause;

        Assert.Contains("does not touch any agent's memory file", clause);
        Assert.Contains("same directory", clause);
        Assert.Contains("nothing else", clause);
    }

    [Fact]
    public void The_confirm_says_the_default_is_composed_for_this_box_so_a_moved_box_is_not_a_bug()
    {
        // ⚠️ THE OWNER'S SECOND POINT: the default is composed, not a fixed string (#47/#49), so a revert on a
        // box that has moved returns the default for where the box is now — and that has to be said, or the
        // changed address reads as a bug.
        string clause = GlobalPromptPanel.PerBoxClause;

        Assert.Contains("composed on this engine", clause);
        Assert.Contains("THIS box's facts", clause);
        Assert.Contains("moved box", clause);
        Assert.Contains("new container", clause);
        Assert.Contains("today", clause);
    }

    [Fact]
    public void A_revert_carries_the_same_base_sha_as_a_save_never_the_defaults_digest()
    {
        // ⚠️ #45's asymmetry, kept for the revert (#44's rule): the reply's Sha digests the text IN FORCE while
        // RevertGlobalPrompt compares against the STORED file, which digests to "" when nothing is stored. So
        // a stale revert is REFUSED by the engine rather than allowed to win.
        GlobalPromptState stored = State(isCustom: true, sha: "stored-sha");
        Assert.Equal("stored-sha", GlobalPromptPanel.RevertBaseSha(stored));

        GlobalPromptState fresh = State(isCustom: false, sha: "digest-of-the-composed-default");
        Assert.NotEqual(fresh.Sha, GlobalPromptPanel.RevertBaseSha(fresh));
        Assert.Equal(string.Empty, GlobalPromptPanel.RevertBaseSha(fresh));
        Assert.Equal(GlobalPromptPanel.NoStoredPromptSha, GlobalPromptPanel.RevertBaseSha(fresh));

        // Same rule as a save, by construction rather than by a second copy.
        Assert.Equal(GlobalPromptPanel.BaseShaFor(stored), GlobalPromptPanel.RevertBaseSha(stored));
        Assert.Equal(GlobalPromptPanel.BaseShaFor(fresh), GlobalPromptPanel.RevertBaseSha(fresh));
        Assert.Equal(string.Empty, GlobalPromptPanel.RevertBaseSha(null));
    }

    [Fact]
    public void The_confirm_captions_say_what_the_second_click_does_and_the_done_line_stays_honest()
    {
        // Two captions, so the second click never looks like the first.
        Assert.Equal("Revert to default", GlobalPromptPanel.RevertCaption);
        Assert.NotEqual(GlobalPromptPanel.RevertCaption, GlobalPromptPanel.RevertConfirmCaption);
        Assert.Contains("discard my custom text", GlobalPromptPanel.RevertConfirmCaption);

        // The done line keeps the preface rule (#42): a revert reaches NEW sessions only.
        Assert.Contains("NEW sessions only", GlobalPromptPanel.RevertDoneLine);
        Assert.Contains("continued thread keeps the preface it began with", GlobalPromptPanel.RevertDoneLine);
        Assert.DoesNotContain("right now", GlobalPromptPanel.RevertDoneLine, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ 2. what the panel renders

    [Fact]
    public async Task With_a_custom_prompt_the_button_is_offered_and_nothing_is_erased_by_rendering_it()
    {
        StubGlobalPromptHost host = new(State(isCustom: true, sha: "stored-sha"));

        string panel = PanelHtml(await RenderAsync(host));

        // The button is offered, under its own id, and it has NOT acted: a page that reverted on render
        // would be a page that erases on a reload.
        Assert.Contains("id=\"revert-default-button\"", panel);
        Assert.Contains("Revert to default", panel);
        Assert.Equal(0, host.Reverts);

        // The confirm is NOT open yet, and none of its text is on the page before the first click.
        Assert.DoesNotContain("id=\"revert-default-confirm\"", panel);
        Assert.DoesNotContain("cannot be recovered", panel);
        Assert.DoesNotContain("discard my custom text", panel);

        // The panel's own behaviour is untouched: the text in force is still in the editor, and Save is
        // still offered beside the revert.
        Assert.Contains(CustomText, panel);
        Assert.Contains("In force: a custom prompt stored on this engine", panel);
    }

    [Fact]
    public async Task With_nothing_custom_there_is_no_button_and_the_panel_says_why()
    {
        StubGlobalPromptHost host = new(State(isCustom: false, sha: "digest-of-the-composed-default"));

        string panel = PanelHtml(await RenderAsync(host));

        // ⚠️ No button: a "Revert to default" on a prompt that IS the default is a button that does nothing.
        Assert.DoesNotContain("id=\"revert-default-button\"", panel);
        Assert.DoesNotContain("Revert to default", panel);

        Assert.Contains("id=\"global-prompt-revert\"", panel);
        Assert.Contains("Nothing custom is stored on this engine", panel);
        Assert.Contains("already in force", panel);

        // The editor still shows the composed default — the default state, never an empty box.
        Assert.Contains(DefaultText, panel);
        Assert.Equal(0, host.Reverts);
    }

    [Fact]
    public async Task A_custom_value_that_is_exactly_the_default_renders_as_already_the_default()
    {
        // The implementer's decision, seen from the page: the engine calls it custom (the file exists), the
        // bytes say default. The panel shows the default and offers nothing to revert.
        GlobalPromptState same = State(isCustom: true);
        same.Text = DefaultText;

        string panel = PanelHtml(await RenderAsync(new StubGlobalPromptHost(same)));

        Assert.DoesNotContain("id=\"revert-default-button\"", panel);
        Assert.Contains(GlobalPromptPanel.AlreadyDefaultLine, panel);
        Assert.Contains("byte for byte the default", panel);
    }

    [Fact]
    public async Task The_first_click_opens_the_confirm_in_place_with_every_clause_and_sends_nothing()
    {
        // ⚠️ ASK FIRST, IN PLACE — the estate's two-click pattern (Kb.razor, ProxyServers.razor), with the
        // words inside the panel itself rather than in a JavaScript dialog.
        StubGlobalPromptHost host = new(State(isCustom: true, sha: "stored-sha"));

        string html = await RenderAsync(host, edit: page =>
        {
            InvokePage(page, "RevertPromptAsync");
            return Task.CompletedTask;
        });

        string panel = PanelHtml(html);

        // Nothing was sent: the first click only asks.
        Assert.Equal(0, host.Reverts);
        Assert.Contains("id=\"revert-default-confirm\"", panel);

        // THE DELIVERABLE: the confirm text, verbatim, each clause in place.
        Assert.Contains(GlobalPromptPanel.RevertConfirmLine(State(isCustom: true)), panel);
        Assert.Contains(GlobalPromptPanel.RevertReturnsLine(State(isCustom: true)), panel);
        Assert.Contains(GlobalPromptPanel.NotRecoverableClause, panel);
        Assert.Contains(GlobalPromptPanel.NotAgentMemoryClause, panel);
        Assert.Contains(GlobalPromptPanel.PerBoxClause, panel);

        // The second click has its own caption and a way out that is not the destructive button.
        Assert.Contains(GlobalPromptPanel.RevertConfirmCaption, panel);
        Assert.Contains("Keep my custom text", panel);

        // And the sizes, in bytes, are readable on the page.
        Assert.Contains($"{GlobalPromptPanel.ByteCount(CustomText):N0} bytes", panel);
        Assert.Contains($"the engine's default ({GlobalPromptPanel.ByteCount(DefaultText):N0} bytes)", panel);
    }

    [Fact]
    public async Task The_confirm_warns_when_the_editor_holds_unsaved_edits_it_is_about_to_replace()
    {
        // The revert writes the engine's value, so unsaved edits in the box are not what it ERASES — but
        // they are discarded too, and the confirm says so rather than leaving the owner to find out.
        StubGlobalPromptHost host = new(State(isCustom: true, sha: "stored-sha"));

        string html = await RenderAsync(host, edit: page =>
        {
            SetField(page, "_promptText", "a half-typed paragraph nobody saved");
            InvokePage(page, "RevertPromptAsync");
            return Task.CompletedTask;
        });

        string panel = PanelHtml(html);

        Assert.Contains("edits you have not saved", panel);
        Assert.Contains("discarded too", panel);
        Assert.Equal(0, host.Reverts);
    }

    [Fact]
    public async Task The_second_click_reverts_with_the_stored_base_and_the_panel_then_shows_the_default()
    {
        GlobalPromptState custom = State(isCustom: true, sha: "stored-sha");
        GlobalPromptState reverted = State(isCustom: false, sha: "digest-of-the-composed-default");
        reverted.LastChanged = "2026-12-27T12:00:00Z";
        reverted.LastActor = "owner (global prompt revert)";
        reverted.History.Add(new AgentMemoryWrite
        {
            At = "2026-12-27T12:00:00Z",
            Actor = "owner (global prompt revert)",
            Bytes = 0,
            Sha = string.Empty
        });

        StubGlobalPromptHost host = new(custom) { RevertResult = reverted };

        string html = await RenderAsync(host, edit: async page =>
        {
            await InvokePageTask(page, "RevertPromptAsync");   // first click: ask
            await InvokePageTask(page, "RevertPromptAsync");   // second click: revert
        });

        string panel = PanelHtml(html);

        // ⚠️ THE BASE SHA IS THE STORED PROMPT'S, not the default's — the same rule as a save.
        Assert.Equal(1, host.Reverts);
        Assert.Equal("stored-sha", host.RevertBaseSha);
        Assert.Equal(GlobalPromptPanel.PanelActor, host.RevertActor);

        // ⚠️ AFTER A REVERT THE PANEL SHOWS THE DEFAULT, NOT AN EMPTY EDITOR: the engine's composed default
        // is in the box, so the owner sees byte for byte what every run now begins with.
        Assert.Contains(DefaultText, panel);
        Assert.DoesNotContain(CustomText, panel);
        Assert.Contains("In force: the engine's default", panel);

        // The provenance line names the revert, because the engine traced it with its own actor.
        Assert.Contains("Last changed 2026-12-27T12:00:00Z by owner (global prompt revert).", panel);
        Assert.True(GlobalPromptPanel.ProvenanceNamesRevert(reverted));

        // The confirm is closed, there is no button left to press, and the panel says what happened.
        Assert.DoesNotContain("id=\"revert-default-confirm\"", panel);
        Assert.DoesNotContain("id=\"revert-default-button\"", panel);
        Assert.Contains(GlobalPromptPanel.RevertDoneLine, panel);

        // ⚠️ No cap refused anything: the only refusal a revert can get is the conflict rule.
        Assert.Contains("role=\"status\"", panel);
        Assert.DoesNotContain("role=\"alert\"", panel);
    }

    [Fact]
    public async Task A_revert_refused_by_the_conflict_rule_is_shown_in_the_engines_own_words()
    {
        const string engineRefusal =
            "Refused: someone else wrote this global system prompt since it was read — the file is now 40 bytes "
            + "(sha abcdef012345), not the abcdef012345 this revert was based on. Nothing was reverted.";

        StubGlobalPromptHost host = new(State(isCustom: true, sha: "stored-sha"))
        {
            RevertError = new InvalidOperationException(engineRefusal)
        };

        string html = await RenderAsync(host, edit: async page =>
        {
            await InvokePageTask(page, "RevertPromptAsync");
            await InvokePageTask(page, "RevertPromptAsync");
        });

        string panel = PanelHtml(html);

        // The engine's sentence, folded to one line, verbatim: the page does not re-word a refusal.
        Assert.Contains("role=\"alert\"", panel);
        Assert.Contains(engineRefusal, panel);

        // ⚠️ A refusal left everything as it was: the custom prompt is STILL what is in force, it is still
        // in the editor, and the button is still there to try again once the owner has reloaded.
        Assert.Contains(CustomText, panel);
        Assert.Contains("In force: a custom prompt stored on this engine", panel);
        Assert.Contains("id=\"revert-default-button\"", panel);
        Assert.DoesNotContain(GlobalPromptPanel.RevertDoneLine, panel);

        // It really was attempted: a refusal is the engine's answer, not the panel declining to try.
        Assert.Equal(1, host.Reverts);
        Assert.Equal("stored-sha", host.RevertBaseSha);
    }

    [Fact]
    public async Task Keeping_the_custom_text_closes_the_confirm_without_writing_anything()
    {
        StubGlobalPromptHost host = new(State(isCustom: true, sha: "stored-sha"));

        string html = await RenderAsync(host, edit: page =>
        {
            InvokePage(page, "RevertPromptAsync");
            InvokePage(page, "CancelRevert");
            return Task.CompletedTask;
        });

        string panel = PanelHtml(html);

        Assert.Equal(0, host.Reverts);
        Assert.DoesNotContain("id=\"revert-default-confirm\"", panel);
        Assert.Contains("id=\"revert-default-button\"", panel);
        Assert.Contains(CustomText, panel);
    }

    [Fact]
    public async Task A_reload_withdraws_a_confirm_given_for_an_older_read_of_the_prompt()
    {
        // A confirm is a statement about ONE read version of the prompt. The reread may be a different one —
        // somebody else may have saved in between — so the question is withdrawn and asked again against what
        // is actually there. (The engine would refuse a stale revert anyway; this is the page's own half.)
        StubGlobalPromptHost host = new(State(isCustom: true, sha: "stored-sha"));

        string html = await RenderAsync(host, edit: async page =>
        {
            InvokePage(page, "RevertPromptAsync");
            await InvokePageTask(page, "LoadPromptAsync");
        });

        Assert.DoesNotContain("id=\"revert-default-confirm\"", PanelHtml(html));
        Assert.Equal(0, host.Reverts);
        Assert.Equal(2, host.Reads);
    }

    [Fact]
    public async Task The_revert_writes_the_prompt_rpc_only_and_never_the_settings_bag()
    {
        // #45's rule, kept: two storages, two writes, and neither reaches for the other.
        StubSettingsHost settings = new();
        StubGlobalPromptHost prompt = new(State(isCustom: true, sha: "stored-sha"))
        {
            RevertResult = State(isCustom: false)
        };

        await RenderAsync(prompt, settings, edit: async page =>
        {
            await InvokePageTask(page, "RevertPromptAsync");
            await InvokePageTask(page, "RevertPromptAsync");
        });

        Assert.Equal(1, prompt.Reverts);
        Assert.Equal(0, prompt.Writes);          // the revert is NOT a save of empty text
        Assert.Null(settings.Saved);             // and it does not go near the nine-key bag
    }

    // ------------------------------------------------------------------ helpers

    private static GlobalPromptState State(
        bool isCustom,
        string sha = "",
        string defaultKind = "container",
        string defaultEvidence = "/.dockerenv") => new()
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
                    [nameof(CaptureSettings.Page)] = new Action<EngineSettings>(p => page = p)
                }));
            await output.QuiescenceTask;

            if (edit != null)
            {
                Assert.NotNull(page);
                await edit(page);
                await InvokePageTask(page, "NotifyAsync");
            }

            return output.ToHtmlString();
        });
    }

    /// <summary>The panel's own markup, decoded, so an assertion reads the words a person reads.</summary>
    private static string PanelHtml(string html)
    {
        int start = html.IndexOf("id=\"global-prompt-panel\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "The global prompt panel was not rendered.");
        return WebUtility.HtmlDecode(html.Substring(start));
    }

    private static void InvokePage(EngineSettings page, string name)
    {
        MethodInfo method = typeof(EngineSettings).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        object result = method.Invoke(page, null);

        if (result is Task task)
            task.GetAwaiter().GetResult();
    }

    private static async Task InvokePageTask(EngineSettings page, string name)
    {
        MethodInfo method = typeof(EngineSettings).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        await (Task)method.Invoke(page, null);
    }

    private static void SetField(object instance, string name, object value) =>
        typeof(EngineSettings).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);

    /// <summary>Captures the real page so a test can drive the two clicks on it.</summary>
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

        public Exception RevertError { get; init; }
        public GlobalPromptState RevertResult { get; init; }
        public string RevertBaseSha { get; private set; }
        public string RevertActor { get; private set; }
        public int Reverts { get; private set; }
        public int Reads { get; private set; }
        public int Writes { get; private set; }

        public Task<GlobalPromptState> ReadAsync()
        {
            Reads++;
            return Task.FromResult(_state);
        }

        public Task<GlobalPromptState> WriteAsync(GlobalPromptWriteRequest request)
        {
            Writes++;
            _state = RevertResult ?? _state;
            return Task.FromResult(_state);
        }

        public Task<GlobalPromptState> RevertAsync(string baseSha, string actor)
        {
            Reverts++;
            RevertBaseSha = baseSha;
            RevertActor = actor;

            if (RevertError != null)
                return Task.FromException<GlobalPromptState>(RevertError);

            // ⚠️ The engine's state MOVES on a successful revert — to the DEFAULT — so the stub moves with
            // it, and the page's next render reads the state the engine would really be in.
            _state = RevertResult ?? _state;

            return Task.FromResult(_state);
        }
    }

    private sealed class StubNavigationManager : NavigationManager
    {
        public StubNavigationManager() =>
            Initialize("http://localhost/", "http://localhost/proxyservers/settings");

        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }
}
