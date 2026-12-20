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
/// Issue #27: a continued thread keeps each turn's prompt/steps/summary together, in order.
/// </summary>
public sealed class SessionTreeTests
{
    static TranscriptEvent Prompt(int turn, string text) => new()
    {
        Turn = turn,
        Role = "user",
        State = "Prompt received",
        Message = text,
        Kind = EventKind.Prompt,
    };

    static TranscriptEvent SystemLine(int turn, string state) => new()
    {
        Turn = turn,
        Role = "system",
        State = state,
    };

    static TranscriptEvent ToolCall(int turn, int step, string name, string json) => new()
    {
        Turn = turn,
        Step = step,
        Role = "tool",
        State = "Native tool call -> " + name,
        Message = json,
        Kind = EventKind.ToolCall,
        ToolName = name,
    };

    static TranscriptEvent ToolResult(int turn, int step, string name, string message) => new()
    {
        Turn = turn,
        Step = step,
        Role = "tool",
        State = "Result of native tool '" + name + "': exit 0",
        Message = message,
        Kind = EventKind.ToolResult,
        ToolName = name,
    };

    static TranscriptEvent AgentFinish(int turn, int step, string message) => new()
    {
        Turn = turn,
        Step = step,
        Role = "agent",
        State = "The model ended the run with the finish tool",
        Message = message,
        Kind = EventKind.Agent,
    };

    static TranscriptEvent TurnEnding(int turn, string state, string message) => new()
    {
        Turn = turn,
        Role = "agent",
        State = state,
        Message = message,
        Kind = EventKind.Agent,
    };

    static List<TranscriptEvent> ContinuedThread()
    {
        return new List<TranscriptEvent>
        {
            Prompt(1, "first prompt"),
            SystemLine(1, "Starting agent worker thread"),
            ToolCall(1, 1, "run_command", "{\"command\":\"ls\"}"),
            ToolResult(1, 1, "run_command", "file.txt"),
            AgentFinish(1, 2, "Final answer one"),
            TurnEnding(1, "Prompt cache", "100 of 200 prompt tokens served from cache"),
            TurnEnding(1, "Harness operation complete", "Final answer one"),

            Prompt(2, "second prompt"),
            SystemLine(2, "Continuing this thread with 8 earlier message(s) in hand"),
            ToolCall(2, 1, "run_command", "{\"command\":\"pwd\"}"),
            ToolResult(2, 1, "run_command", "/tmp"),
            AgentFinish(2, 1, "Final answer two"),
            TurnEnding(2, "Prompt cache", "200 of 300 prompt tokens served from cache"),
            TurnEnding(2, "Harness operation complete", "Final answer two"),
        };
    }

    [Fact]
    public void Build_keeps_each_turns_prompt_steps_and_summary_inside_that_turn()
    {
        Transcript tree = SessionTree.Build(ContinuedThread());

        Assert.Equal(2, tree.Turns.Count);

        TranscriptTurn first = tree.Turns[0];
        Assert.Equal(1, first.Turn);
        Assert.Collection(first.Before,
            line => Assert.Equal("first prompt", line.Text),
            line => Assert.Equal("Starting agent worker thread", line.Text));
        Assert.Equal(2, first.Steps.Count);
        Assert.Equal("Final answer one", first.Steps[1].Model[0]);
        Assert.Collection(first.After,
            line => Assert.Contains("100 of 200 prompt tokens", line.Text),
            line => Assert.Equal("Final answer one", line.Text));

        TranscriptTurn second = tree.Turns[1];
        Assert.Equal(2, second.Turn);
        Assert.Collection(second.Before,
            line => Assert.Equal("second prompt", line.Text),
            line => Assert.Equal("Continuing this thread with 8 earlier message(s) in hand", line.Text));
        Assert.Single(second.Steps);
        Assert.Collection(second.After,
            line => Assert.Contains("200 of 300 prompt tokens", line.Text),
            line => Assert.Equal("Final answer two", line.Text));
    }

    [Fact]
    public void Build_keeps_events_without_turn_or_step_in_one_ordered_turn()
    {
        Transcript tree = SessionTree.Build(new[]
        {
            new TranscriptEvent { Role = "user", State = "Prompt received", Message = "old prompt", Kind = EventKind.Prompt },
            new TranscriptEvent { Role = "system", State = "Starting agent worker thread" },
        });

        Assert.Single(tree.Turns);
        Assert.Equal(0, tree.Turns[0].Turn);
        Assert.Collection(tree.Turns[0].Before,
            line => Assert.Equal("old prompt", line.Text),
            line => Assert.Equal("Starting agent worker thread", line.Text));
        Assert.Empty(tree.Turns[0].Steps);
        Assert.Empty(tree.Turns[0].After);
    }

    [Fact]
    public async Task Render_shows_turn_1_summary_before_turn_2()
    {
        Transcript tree = SessionTree.Build(ContinuedThread());

        await using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);

        string html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent output = await renderer.RenderComponentAsync<SessionTranscript>(
                ParameterView.FromDictionary(new Dictionary<string, object> { ["Tree"] = tree }));

            await output.QuiescenceTask;

            return output.ToHtmlString();
        });

        int turn1 = html.IndexOf("Turn 1", System.StringComparison.Ordinal);
        int firstSummary = html.IndexOf("Final answer one", System.StringComparison.Ordinal);
        int turn2 = html.IndexOf("Turn 2", System.StringComparison.Ordinal);
        int secondPrompt = html.IndexOf("second prompt", System.StringComparison.Ordinal);
        int secondSummary = html.IndexOf("Final answer two", System.StringComparison.Ordinal);

        Assert.True(turn1 >= 0 && firstSummary > turn1 && turn2 > firstSummary);
        Assert.True(secondPrompt > turn2 && secondSummary > secondPrompt);
    }
}
