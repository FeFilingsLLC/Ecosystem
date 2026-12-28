using ES.Engine.Service;
using System;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The agent memory file: the rules that decide where a memory may live.
    ///
    /// A memory write arrives from a CLIENT and becomes a FILENAME, which is the shape that turns a
    /// convenience feature into a write primitive if nobody checks it. The check and the path are pure, so
    /// they are pinned here; the read and write themselves need the engine's app-data directory and are
    /// exercised by running the engine.
    /// </summary>
    public class EngineMemoryTests
    {
        [Theory]
        [InlineData("chiefTechnicalOfficer")]
        [InlineData("software-1")]
        [InlineData("kb-verifier")]
        [InlineData("frontDesk")]
        [InlineData("agent.v2")]
        public void A_plain_agent_id_is_accepted(string id)
        {
            Assert.True(ESEngineImpl.IsPlainAgentId(id));
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("../etc/passwd")]
        [InlineData("..")]
        [InlineData(".")]
        [InlineData("a/b")]
        [InlineData("a\\b")]
        [InlineData("a b")]
        [InlineData("a\0b")]
        [InlineData("../../rt/appData/agents")]
        public void An_agent_id_that_is_a_path_is_refused(string id)
        {
            // `.` and `..` are refused by name as well as by charset, because they are made of legal
            // characters and still walk the tree.
            Assert.False(ESEngineImpl.IsPlainAgentId(id));
        }

        [Fact]
        public void A_memory_path_is_the_engine_app_data_directory_and_the_agent_id()
        {
            Assert.Equal("/rt/appData/memory/software-1.md", ESEngineImpl.MemoryPath("software-1"));
        }

        [Fact]
        public void A_traversing_id_has_no_memory_path_at_all()
        {
            Assert.Null(ESEngineImpl.MemoryPath("../../etc/passwd"));
            Assert.Null(ESEngineImpl.MemoryPath("a/b"));
            Assert.Null(ESEngineImpl.MemoryPath(null));
        }

        [Fact]
        public void Reading_and_writing_a_traversing_id_refuses_without_touching_anything()
        {
            // Both refuse before any filesystem call, so neither can be aimed outside the directory even
            // if the charset check were ever loosened by accident.
            Assert.False(ESEngineImpl.WriteMemory("../../tmp/pwned", "text"));
            Assert.Equal(string.Empty, ESEngineImpl.ReadMemory("../../tmp/pwned"));
        }

        [Fact]
        public void An_agent_with_no_memory_file_reads_as_empty_rather_than_failing()
        {
            // The normal state for most agents: memory is the exception, not the rule.
            Assert.Equal(string.Empty, ESEngineImpl.ReadMemory("no-such-agent-anywhere"));
        }

        #region The cap

        /// <summary>
        /// ⚠️ The cap rules are tested as PURE FUNCTIONS of (what is there, what is asked for, the ceiling)
        /// — no engine, no app-data directory, no model. That is the whole reason the rule is a function
        /// rather than something buried in the write: an over-cap case cannot be reached by running the
        /// product without first arranging a full memory file on a real estate, so a rule tested only that
        /// way is a rule nobody tested.
        /// </summary>
        [Fact]
        public void An_over_cap_write_is_refused_and_names_both_sizes_and_the_cap()
        {
            string current = new string('a', 100);
            string attempt = new string('b', 200);

            Assert.True(EngineMemory.OverCap(current, attempt, 150, out int attemptedBytes));

            Assert.Equal(200, attemptedBytes);

            string refusal = EngineMemory.Refusal(100, attemptedBytes, 150);

            // All three numbers, because two of them send a person to the wrong fix.
            Assert.Contains("200", refusal, StringComparison.Ordinal);
            Assert.Contains("150", refusal, StringComparison.Ordinal);
            Assert.Contains("100", refusal, StringComparison.Ordinal);

            // And it says the file was NOT touched: a trim would be invisible to the agent and read as a
            // memory it had been handed corrupted.
            Assert.Contains("Nothing was written", refusal, StringComparison.Ordinal);
        }

        [Fact]
        public void A_write_exactly_at_the_cap_is_allowed()
        {
            // The cap is the size allowed, not the size that is one over: a boundary that refuses equality
            // means an agent can never grow to the number the owner typed.
            Assert.False(EngineMemory.OverCap(string.Empty, new string('a', 150), 150, out _));
            Assert.True(EngineMemory.OverCap(string.Empty, new string('a', 151), 150, out _));
        }

        [Fact]
        public void A_memory_under_the_cap_in_CHARACTERS_but_over_it_in_BYTES_is_refused()
        {
            // ⚠️ THE REGRESSION THIS PINS. A cap counted in characters would let a memory of non-ASCII text
            // be up to four times the cost the owner allowed, silently, on every run — and memory is
            // re-sent on the first call of every one. 40 CJK characters are 120 UTF-8 bytes.
            string attempt = new string('回', 40);

            Assert.Equal(40, attempt.Length);          // under a 100 "character" cap
            Assert.Equal(120, EngineMemory.ByteCount(attempt));

            Assert.True(EngineMemory.OverCap(string.Empty, attempt, 100, out int attempted));

            Assert.Equal(120, attempted);

            // …while the same cap accepts a shorter memory.
            Assert.False(EngineMemory.OverCap(string.Empty, new string('回', 30), 100, out _));
        }

        [Fact]
        public void Empty_or_whitespace_text_deletes_and_no_cap_refuses_a_deletion()
        {
            // ⚠️ An emptied textarea means "no memory", and refusing it because the cap is small would
            // leave an agent unable to empty its own memory — the one write a confused agent most needs.
            Assert.False(EngineMemory.OverCap(new string('a', 500), "", 10, out int bytes));
            Assert.Equal(0, bytes);

            Assert.False(EngineMemory.OverCap(new string('a', 500), "   \n\t ", 10, out _));
            Assert.False(EngineMemory.OverCap(new string('a', 500), null, 0, out _));
        }

        [Fact]
        public void A_non_ascii_memory_is_measured_in_bytes_not_characters()
        {
            Assert.Equal(0, EngineMemory.ByteCount(null));
            Assert.Equal(0, EngineMemory.ByteCount(string.Empty));
            Assert.Equal(3, EngineMemory.ByteCount("abc"));

            // An accent is two bytes, an emoji up to four.
            Assert.Equal(2, EngineMemory.ByteCount("é"));
            Assert.Equal(4, EngineMemory.ByteCount("🦊"));
        }

        [Fact]
        public void A_traversing_id_is_refused_by_the_capped_write_too()
        {
            // The cap overload must not be a way around the traversal check: a path-shaped id has no
            // memory path at all, so it is refused before anything is measured or written.
            Assert.False(ESEngineImpl.WriteMemory("../../tmp/pwned", new string('a', 50), 1000, out string refusal));

            Assert.NotNull(refusal);

            Assert.Contains("not a plain agent id", refusal, StringComparison.Ordinal);
        }

        [Fact]
        public void A_capped_write_over_the_cap_refuses_without_touching_the_file()
        {
            // A traversal-free id that does not exist yet: the refusal has to come from the CAP, and the
            // message has to name the sizes rather than "could not be written".
            Assert.False(ESEngineImpl.WriteMemory("cap-rule-check", new string('a', 50), 10, out string refusal));

            Assert.NotNull(refusal);

            Assert.Contains("50", refusal, StringComparison.Ordinal);
            Assert.Contains("10", refusal, StringComparison.Ordinal);

            // Nothing was left behind by the refused write.
            Assert.Equal(string.Empty, ESEngineImpl.ReadMemory("cap-rule-check"));
        }

        #endregion

        #region The global system prompt store

        // ⚠️ ENGINE-FREE: the path and the rules are pinned here; nothing under /rt/appData/memory is
        // ever read or written from a test. The store lives in the memory namespace (owner's decision),
        // so these tests prove the namespace claim without touching a live file.

        [Fact]
        public void The_global_prompt_path_is_the_memory_namespace()
        {
            // The file, the directory and the stem, spelled out once so a rename cannot hide.
            Assert.Equal("/rt/appData/memory/global-system-prompt.md", ESEngineImpl.GlobalSystemPromptPath());

            // …and it is reached THROUGH MemoryPath, i.e. the store shares the agents' memory namespace.
            Assert.Equal(ESEngineImpl.MemoryPath(ESEngineImpl.GLOBAL_PROMPT_ID), ESEngineImpl.GlobalSystemPromptPath());
        }

        [Theory]
        [InlineData("global-system-prompt", true)]
        [InlineData("GLOBAL-SYSTEM-PROMPT", true)]
        [InlineData("Global-System-Prompt", true)]
        [InlineData("  global-system-prompt  ", true)]
        [InlineData("GLOBAL-SYSTEM-PROMPT ", true)]
        [InlineData("global-system-prompt-2", false)]
        [InlineData("my-global-system-prompt", false)]
        [InlineData("global-system-prompt-backup", false)]
        [InlineData("global-system-prompt.md", false)]
        [InlineData("not-global-system-prompt", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void The_reserved_id_is_equality_not_substring(string id, bool reserved)
        {
            // Equality, not substring: "global-system-prompt-2" merely CONTAINS the name and is an
            // ordinary id. The acceptance criterion of card #43.
            Assert.Equal(reserved, ESEngineImpl.IsReservedAgentId(id));
        }

        [Fact]
        public void The_reserved_id_is_still_a_plain_agent_id_for_reads()
        {
            // The collision card #43 exists to close: an agent that ALREADY has this id must stay
            // readable and listable, and reads gate on MemoryPath alone — so the read path and the
            // store's write path keep working for that id. (Writes of an agent under it are refused
            // elsewhere; this is the read half of the rule.)
            Assert.True(ESEngineImpl.IsPlainAgentId(ESEngineImpl.GLOBAL_PROMPT_ID));
            Assert.NotNull(ESEngineImpl.MemoryPath(ESEngineImpl.GLOBAL_PROMPT_ID));
        }

        [Fact]
        public void The_default_prompt_is_measured_in_bytes_like_every_other_prompt()
        {
            // ⚠️ The default is no longer the ~330-byte placeholder this test was written against: card
            // #47 replaced it with the real wording — two defaults, with this machine's facts
            // interpolated — so the "under 2000 bytes" bound that pinned the PLACEHOLDER is gone on
            // purpose, and the size rule now lives with the words, in
            // EngineGlobalPromptDefaultsTests (which asserts the ~4096-TOKEN order of magnitude, in
            // BYTES, and that no number that goes stale is quoted).
            //
            // What this test still owns, and what it is for: the default is non-blank, and its cost is
            // measured by the estate's own BYTE count rather than by a second measurement.
            Assert.False(string.IsNullOrWhiteSpace(ESEngineImpl.DEFAULT_GLOBAL_SYSTEM_PROMPT));

            int bytes = ESEngineImpl.GlobalSystemPromptBytes(ESEngineImpl.DEFAULT_GLOBAL_SYSTEM_PROMPT);

            Assert.True(bytes > 0);

            // The byte count is the estate's measurement, not a second one.
            Assert.Equal(EngineMemory.ByteCount(ESEngineImpl.DEFAULT_GLOBAL_SYSTEM_PROMPT), bytes);
        }

        [Fact]
        public void The_global_prompt_is_uncapped_by_a_zero_ceiling()
        {
            // The owner's decision: UNCAPPED, no cap setting, no over-cap refusal. 0 is not a new rule —
            // it is the rule WriteMemory already reads as "no ceiling" (its cap test is maxBytes > 0),
            // so a 100 KB prompt is refused by nothing. Proved PURELY, without writing anything.
            Assert.Equal(0, ESEngineImpl.GLOBAL_PROMPT_MAX_BYTES);

            Assert.False(EngineMemory.OverCap(string.Empty, new string('a', 100000), ESEngineImpl.GLOBAL_PROMPT_MAX_BYTES, out int attempted));
            Assert.Equal(100000, attempted);
        }

        [Fact]
        public void The_reserved_name_is_pinned_as_one_literal_in_ES_Proto()
        {
            // One pin on the literal, so a rename cannot slip through silently: the constant is the
            // single source of truth, and this test fails the moment anyone changes it without a card.
            Assert.Equal("global-system-prompt", ES.Proto.GlobalPromptId.VALUE);
        }

        #endregion
    }
}
