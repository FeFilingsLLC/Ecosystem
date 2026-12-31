using System.Collections.Generic;
using System.Threading.Tasks;
using ES.Central.Ui;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// Issue #103: a whole turn folds shut, so a long thread does not scroll forever. These cover the two halves
/// that can fail independently — the decision rule on its own, and what SessionTranscript actually puts in the
/// markup — following RoutineGroupCollapseTests/RoutineGroupToggleRenderTests for routine groups.
/// </summary>
public sealed class SessionTurnCollapseTests
{
    /// <summary>Nothing clicked yet: the newest turn is open, every earlier one closed.</summary>
    [Fact]
    public void An_untouched_thread_leaves_only_the_newest_turn_open()
    {
        Assert.False(SessionTranscriptCollapse.IsCollapsed(null, isLastTurn: true, turn: 2));
        Assert.True(SessionTranscriptCollapse.IsCollapsed(null, isLastTurn: false, turn: 1));

        // A single-turn thread is its own newest turn, so it starts readable rather than folded shut.
        Assert.False(SessionTranscriptCollapse.IsCollapsed(new Dictionary<string, bool>(), isLastTurn: true, turn: 1));
    }

    /// <summary>A click goes both ways, which is what one set of closed keys could not express.</summary>
    [Fact]
    public void A_recorded_decision_overrides_the_default_in_both_directions()
    {
        Dictionary<string, bool> decisions = new();

        // Fold the newest turn shut against its default-open.
        SessionTranscriptCollapse.Decide(decisions, SessionTranscriptCollapse.KeyOf(2), collapsed: true);
        Assert.True(SessionTranscriptCollapse.IsCollapsed(decisions, isLastTurn: true, turn: 2));

        // And open an earlier one against its default-closed.
        SessionTranscriptCollapse.Decide(decisions, SessionTranscriptCollapse.KeyOf(1), collapsed: false);
        Assert.False(SessionTranscriptCollapse.IsCollapsed(decisions, isLastTurn: false, turn: 1));

        // The decision is per turn: closing turn 2 says nothing about turn 1.
        Assert.True(SessionTranscriptCollapse.IsCollapsed(decisions, isLastTurn: false, turn: 3));
    }

    /// <summary>
    /// ⚠️ KEYS ARE TURN NUMBERS, BECAUSE THE TREE IS REBUILT CONSTANTLY. Engine.razor calls
    /// SessionTree.Build(_live) afresh on every streamed event, so object identity and list position cannot carry
    /// a decision — only the number the reader saw survives the rebuild.
    /// </summary>
    [Fact]
    public void A_decision_survives_a_rebuild_of_the_tree()
    {
        Dictionary<string, bool> decisions = new();
        SessionTranscriptCollapse.Decide(decisions, SessionTranscriptCollapse.KeyOf(2), collapsed: true);

        // A second component holding the same recorded state, asked about the same turn.
        Assert.True(SessionTranscriptCollapse.IsCollapsed(decisions, isLastTurn: true, turn: 2));
        Assert.Equal("t:2", SessionTranscriptCollapse.KeyOf(2));
    }

    /// <summary>A null key or table is not something to throw over: the component renders before it has state.</summary>
    [Fact]
    public void Nothing_to_work_on_does_not_throw()
    {
        Assert.False(SessionTranscriptCollapse.IsCollapsed(null, isLastTurn: true, turn: 0));
        SessionTranscriptCollapse.Decide(null, "t:1", collapsed: true);
        SessionTranscriptCollapse.Decide(new Dictionary<string, bool>(), null, collapsed: true);
    }

    /// <summary>
    /// ⚠️ A CONTINUED LEGACY THREAD MUST NOT COLLIDE. SessionTranscript labels a Turn = 0 event "Turn 1", and a
    /// session recorded before the turn field existed keeps its unnumbered turn at 0 while SessionStore.Resume
    /// bumps Turns 0 -> 1 and appends Turn = 1 events. Those are two different turns wearing one label, so the
    /// decision key and the body id must be built from the raw number or the document carries two elements with
    /// the same id and one click folds both.
    /// </summary>
    [Fact]
    public async Task A_legacy_turn_and_a_continued_turn_get_distinct_keys_and_ids()
    {
        Transcript tree = SessionTree.Build(new List<TranscriptEvent>
        {
            new() { Turn = 0, Role = "user", State = "Prompt received", Message = "final answer one", Kind = EventKind.Prompt },
            new() { Turn = 0, Step = 1, Role = "tool", State = "Native tool call -> run_command", ToolName = "run_command", Kind = EventKind.ToolCall },
            new() { Turn = 1, Role = "user", State = "Prompt received", Message = "second prompt", Kind = EventKind.Prompt },
        });

        await using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        await using HtmlRenderer renderer = new(services, NullLoggerFactory.Instance);

        string html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent output = await renderer.RenderComponentAsync<SessionTranscript>(
                ParameterView.FromDictionary(new Dictionary<string, object> { ["Tree"] = tree }));

            await output.QuiescenceTask;

            return output.ToHtmlString();
        });

        // Both heads read "Turn 1" to the reader; the ids behind them must not. Count the id ATTRIBUTE rather
        // than the words, which also appear in the turn's own text and so would double-count.
        Assert.Equal(2, CountOf(html, "Turn 1"));   // two heads, one label each
        Assert.Equal(1, CountOf(html, "id=\"turn-body-t:0\""));
        Assert.Equal(1, CountOf(html, "id=\"turn-body-t:1\""));
        // The legacy turn is the earlier one, so it folds; the continued turn is newest, so it is open.
        Assert.Contains("aria-controls=\"turn-body-t:0\"", html);
        Assert.Contains("id=\"turn-body-t:0\" hidden", html);
        Assert.DoesNotContain("id=\"turn-body-t:1\" hidden", html);
    }

    /// <summary>How many times a literal appears — used to prove an id is not duplicated across turns.</summary>
    private static int CountOf(string haystack, string needle)
    {
        int count = 0;
        for (int at = haystack.IndexOf(needle, System.StringComparison.Ordinal); at >= 0;
             at = haystack.IndexOf(needle, at + needle.Length, System.StringComparison.Ordinal))
            count++;

        return count;
    }

    /// <summary>
    /// The rendered half: the toggle announces itself as a string-valued aria-expanded pointing at a body id,
    /// and a folded turn keeps its head (number + step count) while its body is hidden rather than absent — the
    /// existing render test in SessionTreeTests reads that body out of the markup, so hiding is not removing.
    /// </summary>
    [Fact]
    public async Task Render_gives_each_turn_a_toggle_and_folds_all_but_the_last()
    {
        Transcript tree = SessionTree.Build(new List<TranscriptEvent>
        {
            new() { Turn = 1, Role = "user", State = "Prompt received", Message = "first prompt", Kind = EventKind.Prompt },
            new() { Turn = 1, Step = 1, Role = "tool", State = "Native tool call -> run_command", ToolName = "run_command", Kind = EventKind.ToolCall },
            new() { Turn = 2, Role = "user", State = "Prompt received", Message = "second prompt", Kind = EventKind.Prompt },
            new() { Turn = 2, Step = 1, Role = "tool", State = "Native tool call -> run_command", ToolName = "run_command", Kind = EventKind.ToolCall },
        });

        await using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        await using HtmlRenderer renderer = new(services, NullLoggerFactory.Instance);

        string html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent output = await renderer.RenderComponentAsync<SessionTranscript>(
                ParameterView.FromDictionary(new Dictionary<string, object> { ["Tree"] = tree }));

            await output.QuiescenceTask;

            return output.ToHtmlString();
        });

        // Two toggles, one per turn, each with a STRING aria-expanded (a bool would go through Razor's
        // boolean-attribute overload and render neither state usefully) and pointing at its own body.
        // Cut each turn's SECTION out by its opening tag: the toggle's aria attributes sit BEFORE the words
        // "Turn N" inside the button, so a slice starting at the words would miss them entirely.
        int section1 = html.IndexOf("<section", System.StringComparison.Ordinal);
        int section2 = html.IndexOf("<section", section1 + 1, System.StringComparison.Ordinal);
        Assert.True(section1 >= 0 && section2 > section1);

        string head1 = html.Substring(section1, section2 - section1);
        string head2 = html.Substring(section2);

        Assert.Contains("Turn 1", head1);
        Assert.Contains("Turn 2", head2);

        Assert.Contains("class=\"turn-toggle\"", head1);
        Assert.Contains("aria-expanded=\"false\"", head1);   // earlier turn: default closed
        Assert.Contains("aria-controls=\"turn-body-t:1\"", head1);
        Assert.Contains("aria-expanded=\"true\"", head2);    // newest turn: default open
        Assert.Contains("aria-controls=\"turn-body-t:2\"", head2);

        // Both bodies are in the document — a folded one carries `hidden`, which is why SessionTreeTests'
        // assertions on the turn text keep passing instead of going red on a markup change.
        Assert.Contains("id=\"turn-body-t:1\" hidden", html);
        Assert.DoesNotContain("id=\"turn-body-t:2\" hidden", html);
    }
}
