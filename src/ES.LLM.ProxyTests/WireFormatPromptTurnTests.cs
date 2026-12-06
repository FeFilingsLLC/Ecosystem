using ES.LLM.Shared;
using ES.Proto.Chat;
using System.Collections.Generic;
using Xunit;

namespace ES.LLM.ProxyTests
{
    /// <summary>
    /// The wire shape the engine sends on the FIRST call of a run: the history already ends with the
    /// user's ask, and the per-step prompt is appended after it.
    ///
    /// A second consecutive `user` message is legal for OpenRouter and fatal for a strict chat template —
    /// llama.cpp serving Mistral answers HTTP 500, "Jinja Exception: After the optional system message,
    /// conversation roles must alternate user and assistant roles except for tool calls and results",
    /// and the engine reports it as "the proxy returned no response". These tests pin the merge.
    /// </summary>
    public class WireFormatPromptTurnTests
    {
        static ChatHistory History(params (string Role, string Content)[] turns)
        {
            ChatHistory history = new ChatHistory();

            foreach ((string role, string contents) in turns)
                history.Messages.Add(new ChatMessage() { Role = role, Content = contents });

            return history;
        }

        [Fact]
        public void TheStepPromptJoinsTheAsksTurnInsteadOfFollowingIt()
        {
            ChatHistory history = History(
                ("system", "You are Software Engineer I."),
                ("user", "Tell me about your runtime environment."));

            WireFormat.AppendPromptTurn(history, "Take the next step of this run.");

            Assert.Equal(2, history.Messages.Count);
            Assert.Equal("user", history.Messages[1].Role);
            Assert.Contains("Tell me about your runtime environment.", history.Messages[1].Content);
            Assert.Contains("Take the next step of this run.", history.Messages[1].Content);
        }

        /// <summary>
        /// The invariant the template enforces, stated as a test: no two consecutive turns share a role,
        /// except a tool result following an assistant turn that called it.
        /// </summary>
        [Fact]
        public void NoTwoConsecutiveTurnsShareARoleAfterTheMerge()
        {
            ChatHistory history = History(
                ("system", "You are Software Engineer I."),
                ("user", "Tell me about your runtime environment."));

            WireFormat.AppendPromptTurn(history, "Take the next step of this run.");

            for (int index = 2; index < history.Messages.Count; index++)
            {
                string previous = history.Messages[index - 1].Role;
                string current = history.Messages[index].Role;

                bool tool = string.Equals(current, "tool", System.StringComparison.OrdinalIgnoreCase);

                Assert.True(tool || !string.Equals(previous, current, System.StringComparison.OrdinalIgnoreCase),
                            $"messages[{index - 1}] and [{index}] are both [{current}]");
            }
        }

        [Fact]
        public void AfterTheAssistantHasSpokenThePromptIsANewTurn()
        {
            ChatHistory history = History(
                ("system", "You are Software Engineer I."),
                ("user", "Tell me about your runtime environment."),
                ("assistant", "I can see a Linux box."));

            WireFormat.AppendPromptTurn(history, "Take the next step of this run.");

            Assert.Equal(4, history.Messages.Count);
            Assert.Equal("user", history.Messages[3].Role);
            Assert.Equal("Take the next step of this run.", history.Messages[3].Content);
        }

        [Fact]
        public void AfterAToolResultThePromptJoinsTheResultInsteadOfFollowingIt()
        {
            ChatHistory history = History(
                ("system", "You are Software Engineer I."),
                ("user", "List the services."),
                ("assistant", ""),
                ("tool", "{\"services\":[]}"));

            WireFormat.AppendPromptTurn(history, "Continue. This is turn 2 of at most 120.");

            Assert.Equal(4, history.Messages.Count);
            Assert.Equal("tool", history.Messages[3].Role);
            Assert.StartsWith("{\"services\":[]}", history.Messages[3].Content);
            Assert.Contains("Continue. This is turn 2", history.Messages[3].Content);

            // The marker keeps the harness's words distinguishable from the tool's own output.
            Assert.Contains("--- end of tool output ---", history.Messages[3].Content);
        }

        [Fact]
        public void AnEmptyPromptAddsNothing()
        {
            ChatHistory history = History(("system", "x"), ("user", "y"));

            WireFormat.AppendPromptTurn(history, "   ");

            Assert.Equal(2, history.Messages.Count);
        }

        [Fact]
        public void AnEmptyHistorySimplyGetsTheTurn()
        {
            ChatHistory history = new ChatHistory();

            WireFormat.AppendPromptTurn(history, "Hello.");

            Assert.Single(history.Messages);
            Assert.Equal("user", history.Messages[0].Role);
        }

        [Fact]
        public void NullHistoryIsNotAnError()
        {
            WireFormat.AppendPromptTurn(null, "Hello.");
        }

        /// <summary>
        /// The turn being continued keeps its attachments: the merge edits text, never parts.
        /// </summary>
        [Fact]
        public void TheMergeKeepsTheAsksAttachments()
        {
            ChatHistory history = new ChatHistory();

            ChatMessage ask = new ChatMessage() { Role = "user", Content = "What is in this picture?" };

            ask.Parts.Add(new ContentPart() { Type = "image", Path = "/tmp/a.png", Mime = "image/png" });

            history.Messages.Add(new ChatMessage() { Role = "system", Content = "x" });
            history.Messages.Add(ask);

            WireFormat.AppendPromptTurn(history, "Take the next step of this run.");

            Assert.Equal(2, history.Messages.Count);
            Assert.Single(history.Messages[1].Parts);
            Assert.Equal("/tmp/a.png", history.Messages[1].Parts[0].Path);
        }
    }
}
