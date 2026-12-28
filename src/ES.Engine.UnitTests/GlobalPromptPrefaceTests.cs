using ES.Engine.Service;
using ES.Proto.Agents;
using ES.Proto.Chat;
using ES.Proto.Skills;
using System;
using System.Collections.Generic;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The GLOBAL system prompt in the standing preface: that it rides in the ONE system message, and
    /// that it is the FIRST part of it.
    ///
    /// Both rules were the whole of card #42 and both have a failure behind them. One message, because a
    /// self-hosted model's chat template raises "System message must be at the beginning." for any system
    /// message that is not first, so a second system tag killed every local run on its opening call
    /// (see the note in <see cref="AgentWorkerThread"/>). First, because the preface is the beginning of
    /// every thread, so the global prompt has to be the first bytes of the history the prefix cache holds.
    ///
    /// These tests call <see cref="AgentWorkerThread.BuildPrefaceText"/> — the method BuildHistory itself
    /// calls — so the ordering under test is the production ordering, not a copy of it in the test.
    ///
    /// ENGINE-FREE, deliberately: the global text arrives as an ARGUMENT here. Nothing in this file reads
    /// the host's app-data directory, because such a test goes red the moment the owner stores a real
    /// prompt (#45's panel, or a typed-in prompt) — a build failure caused by using the feature.
    /// The WIRING is therefore verified by READING AgentWorkerThread.BuildHistory, which passes
    /// ESEngineImpl.ReadGlobalSystemPrompt() into BuildPrefaceText as its global argument; the
    /// store's own default-vs-custom rule is pinned by the #41/#43 cases in EngineMemoryTests.cs.
    /// </summary>
    public class GlobalPromptPrefaceTests
    {
        const string GLOBAL = "GLOBAL PROMPT MARKER — read this before anything else.";
        const string AGENT_PROMPT = "You are the front desk agent.";
        const string MEMORY = "The owner prefers short reports.";
        const string SKILL_ID = "knowledge-base-service";
        const string MEMORY_HEADING = "## Memory";
        const string SKILLS_HEADING = "## Skills granted to you";

        /// <summary>An agent with the smallest shape the preface needs: its own prompt.</summary>
        static Agent Agent(string promptText)
        {
            Agent agent = new Agent() { Id = "frontDesk" };

            if (promptText != null)
                agent.SystemPrompt = new Prompt() { Id = "p1", Text = promptText };

            return agent;
        }

        static List<Skill> PinnedSkills() => new List<Skill>()
        {
            new Skill() { Id = SKILL_ID, Name = "Knowledge base", Description = "Find a document and read it as text." }
        };

        // ---- A. ONE MESSAGE ---------------------------------------------------

        /// <summary>
        /// The history a run would start a thread with: the preface text through the SAME method
        /// BuildHistory uses to put it on the history as a message.
        /// </summary>
        static ChatHistory History(string agentPrompt, string memory, IList<Skill> skills, string global)
        {
            ChatHistory history = new ChatHistory();

            AgentWorkerThread.AppendPrefaceMessage(
                history, AgentWorkerThread.BuildPrefaceText(Agent(agentPrompt), memory, skills, global));

            return history;
        }

        [Fact]
        public void The_preface_with_a_global_prompt_is_a_single_system_message_that_comes_first()
        {
            // THE regression guard for the shape that broke the local runs: every part present at once
            // still yields exactly ONE message with Role "system", and it is the first message.
            ChatHistory history = History(AGENT_PROMPT, MEMORY, PinnedSkills(), GLOBAL);

            Assert.Equal(1, history.Messages.Count);
            Assert.Equal("system", history.Messages[0].Role);

            int systemMessages = 0;

            foreach (ChatMessage message in history.Messages)
            {
                if (message.Role == "system")
                    systemMessages++;
            }

            Assert.Equal(1, systemMessages);
        }

        [Fact]
        public void The_one_system_message_carries_the_global_prompt_agent_prompt_memory_and_skills()
        {
            // The same guarantee from the other side: all four parts are present in the ONE string.
            string preface = AgentWorkerThread.BuildPrefaceText(
                Agent(AGENT_PROMPT), MEMORY, PinnedSkills(), GLOBAL);

            Assert.Contains(GLOBAL, preface);
            Assert.Contains(AGENT_PROMPT, preface);
            Assert.Contains(MEMORY_HEADING, preface);
            Assert.Contains(SKILLS_HEADING, preface);
        }

        // ---- B. ORDER ---------------------------------------------------------

        [Fact]
        public void The_global_prompt_comes_before_the_agents_own_prompt_memory_and_skills()
        {
            string preface = AgentWorkerThread.BuildPrefaceText(
                Agent(AGENT_PROMPT), MEMORY, PinnedSkills(), GLOBAL);

            // Indices compared rather than a Contains chain, so a later tidy-up cannot pass by accident:
            // each part must be present and each must start before the next.
            int global = preface.IndexOf(GLOBAL, StringComparison.Ordinal);
            int agent = preface.IndexOf(AGENT_PROMPT, StringComparison.Ordinal);
            int memory = preface.IndexOf(MEMORY_HEADING, StringComparison.Ordinal);
            int skills = preface.IndexOf(SKILLS_HEADING, StringComparison.Ordinal);

            Assert.True(global >= 0, "the global prompt is missing from the preface");
            Assert.True(agent >= 0, "the agent's own prompt is missing from the preface");
            Assert.True(memory >= 0, "the memory heading is missing from the preface");
            Assert.True(skills >= 0, "the skills heading is missing from the preface");

            Assert.True(global < agent, "the global prompt must come before the agent's own prompt");
            Assert.True(agent < memory, "the agent's prompt must come before the memory");
            Assert.True(memory < skills, "the memory must come before the skills index");
        }

        [Fact]
        public void The_global_prompt_occupies_the_very_beginning_of_the_preface()
        {
            // Not merely before the agent prompt — FIRST, at byte 0, because the prefix cache keys on
            // the beginning of the history and an edit anywhere later is cheaper than an edit here.
            string preface = AgentWorkerThread.BuildPrefaceText(
                Agent(AGENT_PROMPT), MEMORY, PinnedSkills(), GLOBAL);

            Assert.Equal(0, preface.IndexOf(GLOBAL, StringComparison.Ordinal));
            Assert.True(preface.StartsWith(GLOBAL, StringComparison.Ordinal));
        }

        [Fact]
        public void With_no_agent_prompt_the_global_prompt_is_still_first()
        {
            // The order rule does not depend on the agent having words of its own.
            string preface = AgentWorkerThread.BuildPrefaceText(Agent(null), MEMORY, PinnedSkills(), GLOBAL);

            Assert.True(preface.StartsWith(GLOBAL, StringComparison.Ordinal));
            Assert.True(preface.IndexOf(MEMORY_HEADING, StringComparison.Ordinal)
                      > preface.IndexOf(GLOBAL, StringComparison.Ordinal));
        }

        // ---- C. EXACTLY ONCE --------------------------------------------------

        [Fact]
        public void The_global_prompt_appears_exactly_once_in_the_preface()
        {
            string global = "Count me: count me: count me.";

            string preface = AgentWorkerThread.BuildPrefaceText(
                Agent(AGENT_PROMPT), MEMORY, PinnedSkills(), global);

            // A duplicate would mean the prompt is in the message twice — twice the bytes on every call,
            // and a second copy of the same instructions the model has to reconcile.
            Assert.Equal(1, Occurrences(preface, global));
        }

        // ---- D. BLANK ADDS NOTHING -------------------------------------------

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("\n\t \r\n")]
        [InlineData(null)]
        public void A_blank_global_prompt_adds_nothing_and_leaves_the_today_preface_unchanged(string global)
        {
            // THE regression guard for "a blank prompt sends nothing new". Two claims, and the exact
            // one is possible because the parts are known:
            //   1. With ONLY an agent prompt, the preface is the agent prompt and nothing else — no
            //      leading separator, no empty part. That is byte-for-byte today's preface.
            //   2. With memory and skills too, the agent prompt is still the FIRST part and the blank
            //      global prompt leaves no gap where it would have gone.
            Assert.Equal(AGENT_PROMPT,
                         AgentWorkerThread.BuildPrefaceText(Agent(AGENT_PROMPT), null, new List<Skill>(), global));

            string withParts = AgentWorkerThread.BuildPrefaceText(Agent(AGENT_PROMPT), MEMORY, PinnedSkills(), global);

            Assert.StartsWith(AGENT_PROMPT, withParts);
            Assert.DoesNotContain("\n\n\n", withParts);
            Assert.Contains(MEMORY_HEADING, withParts);
            Assert.Contains(SKILLS_HEADING, withParts);

            // Whitespace-only takes the same path as empty: AppendPrefacePart skips it.
            Assert.Equal(AgentWorkerThread.BuildPrefaceText(Agent(AGENT_PROMPT), MEMORY, PinnedSkills(), null),
                         withParts);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public void A_blank_global_prompt_with_no_memory_and_no_skills_emits_no_system_message_at_all(string global)
        {
            // An empty preface string is what BuildHistory tests before it adds the system message, so an
            // empty string here means NO system message is sent — not an empty one.
            string preface = AgentWorkerThread.BuildPrefaceText(
                Agent(null), null, new List<Skill>(), global);

            Assert.Equal(string.Empty, preface);

            // And through the message seam: an empty preface adds NO message, so the history is empty.
            Assert.Equal(0, History(null, null, new List<Skill>(), global).Messages.Count);
        }

        [Fact]
        public void An_agent_with_a_blank_prompt_gets_no_stray_separator_before_its_memory()
        {
            // The blank-skip path must not leave "\n\n" at the front of the message.
            string preface = AgentWorkerThread.BuildPrefaceText(Agent("   "), MEMORY, new List<Skill>(), null);

            Assert.False(preface.StartsWith("\n"));
            Assert.StartsWith(MEMORY_HEADING, preface);
        }

        // ---- E. THE DEFAULT IS WHAT EVERY RUN STARTS FROM --------------------

        [Fact]
        public void The_default_global_prompt_is_present_and_first()
        {
            // "No file" means the DEFAULT is returned (ReadGlobalSystemPrompt never returns blank), so
            // the default must arrive first in the preface exactly as a custom one would.
            string preface = AgentWorkerThread.BuildPrefaceText(
                Agent(AGENT_PROMPT), MEMORY, PinnedSkills(), ESEngineImpl.DEFAULT_GLOBAL_SYSTEM_PROMPT);

            Assert.True(preface.StartsWith(ESEngineImpl.DEFAULT_GLOBAL_SYSTEM_PROMPT, StringComparison.Ordinal));

            int global = preface.IndexOf(ESEngineImpl.DEFAULT_GLOBAL_SYSTEM_PROMPT, StringComparison.Ordinal);
            int agent = preface.IndexOf(AGENT_PROMPT, StringComparison.Ordinal);

            Assert.True(agent > global);
        }

        // ---- helpers ---------------------------------------------------------

        /// <summary>How many times <paramref name="needle"/> occurs in <paramref name="haystack"/>, overlapped counted once each.</summary>
        static int Occurrences(string haystack, string needle)
        {
            if (string.IsNullOrEmpty(needle))
                return 0;

            int count = 0;
            int at = 0;

            while ((at = haystack.IndexOf(needle, at, StringComparison.Ordinal)) >= 0)
            {
                count++;
                at += needle.Length;
            }

            return count;
        }
    }
}
