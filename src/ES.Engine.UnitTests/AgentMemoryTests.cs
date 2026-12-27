using ES.Engine.Service;
using ES.Proto.Agents;
using ES.Engine.Service;
using System;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The rules a SECOND writer of an agent's memory has to satisfy: the conflict refusal, the digest
    /// it is measured against, and the ceiling with the name of the level that decided it.
    ///
    /// ⚠️ PURE, deliberately, and none of it needs the engine's app-data directory. A conflict is a
    /// rule about two strings and a cap is a rule about a number, so both are pinned here rather than
    /// by running the product — which is what makes them tested at all rather than merely exercised.
    /// </summary>
    public class AgentMemoryTests
    {
        #region The conflict rule

        /* ⚠️ THE SIGNATURE CARRIES `tracked`, AND THE TESTS BELOW MOVED WITH IT because the RULE moved, not
         * because they failed. An earlier version decoded "untracked" from an empty base sha (a plain proto3
         * string arrives as "" whether unset or set), which is a value that has to mean two things — and it
         * could not refuse the case this card exists for, because "the agent has no memory yet" digests to
         * the same "". Presence is now an explicit argument on the wire's HasMemoryBaseSha, so every call
         * here says which of the three cases it is standing in for.
         */

        [Fact]
        public void A_write_based_on_the_memory_that_is_still_there_is_allowed()
        {
            string sha = AgentMemory.Sha256Hex("Remember the owner's name.");

            Assert.True(AgentMemory.CheckConflict(sha, sha, 24, tracked: true, out string refusal));
            Assert.Null(refusal);
        }

        [Fact]
        public void A_write_based_on_a_memory_somebody_else_has_replaced_is_refused()
        {
            string read = AgentMemory.Sha256Hex("Remember the owner's name.");
            string now = AgentMemory.Sha256Hex("The owner retired. Nothing to remember about their name.");

            Assert.False(AgentMemory.CheckConflict(read, now, 55, tracked: true, out string refusal));

            // ⚠️ One readable line, and it says WHOSE it is: a bare "conflict" sends the owner to look
            // for a fault, while this names the writer that moved it and what to do about it.
            Assert.Contains("someone else wrote", refusal, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("55 bytes", refusal);
        }

        [Fact]
        public void A_refused_conflict_is_ONE_LINE()
        {
            Assert.False(AgentMemory.CheckConflict("aaaa", "bbbb", 12, tracked: true, out string refusal));
            Assert.DoesNotContain("\n", refusal);
        }

        [Fact]
        public void A_refused_conflict_names_the_sizes_rather_than_the_sha_only()
        {
            // Two digests cannot be eyeballed against each other, so the byte count is what a person
            // actually recognises as "that is not the one I read".
            Assert.False(AgentMemory.CheckConflict("aaaa", "bbbb", 12, tracked: true, out string refusal));
            Assert.Contains("12 bytes", refusal);
        }

        [Fact]
        public void An_untracked_write_is_allowed_whatever_the_memory_file_holds_now()
        {
            /* tracked: false IS "the field never arrived" — an old console, the MAUI phone, a routine that
             * predates memory_base_sha. It made no claim about the file, so it cannot be wrong about one
             * and must keep saving exactly as it always has; otherwise adding the field would start
             * refusing every deployed client the moment it shipped.
             */
            string now = AgentMemory.Sha256Hex("The owner retired.");

            Assert.True(AgentMemory.CheckConflict(string.Empty, now, 19, tracked: false, out string refusal),
                        "An old console saving over an agent must not start being refused");
            Assert.Null(refusal);

            // Untracked allows even when the base value happens to match nothing at all — it is presence,
            // not content, that decides this branch.
            Assert.True(AgentMemory.CheckConflict(null, now, 19, tracked: false, out _));
            Assert.True(AgentMemory.CheckConflict("not-a-digest", AgentMemory.NO_MEMORY_SHA, 0, tracked: false,
                                                 out _));
        }

        [Fact]
        public void A_tracked_write_with_no_base_against_a_memory_that_appeared_is_REFUSED()
        {
            /* ⚠️⚠️ THIS IS THE HOLE THE CARD CARES ABOUT, PINNED SHUT HERE.
             *
             * The owner opens the agent editor while the agent has NO memory yet (the first state a person
             * sees, not an edge case), the engine replies with the sha of "no memory" = "", the agent calls
             * write_memory behind them, then the owner presses Save echoing "" back. The engine must read
             * that as "I read this file and it had no memory" — CHECKED — and refuse, because the file now
             * holds memory.
             *
             * It only works because presence travels separately from the value: under the old sentinel rule
             * this same pair of values meant "untracked" and SILENTLY CLOBBERED the agent's write.
             */
            Assert.False(AgentMemory.CheckConflict(AgentMemory.NO_MEMORY_SHA,
                                                  AgentMemory.Sha256Hex("an agent wrote this while I looked"),
                                                  34, tracked: true, out string refusal));

            Assert.Contains("held no memory then", refusal, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("34 bytes", refusal);
            Assert.DoesNotContain("\n", refusal);
        }

        [Fact]
        public void A_tracked_write_with_no_base_against_a_still_empty_file_is_allowed()
        {
            // "I saw no memory" and "there is still no memory" are the same state, so the write goes.
            Assert.True(AgentMemory.CheckConflict(AgentMemory.NO_MEMORY_SHA, AgentMemory.NO_MEMORY_SHA, 0,
                                                 tracked: true, out string refusal));
            Assert.Null(refusal);
        }

        [Fact]
        public void A_tracked_write_whose_base_sha_matches_is_allowed()
        {
            string sha = AgentMemory.Sha256Hex("Remember the owner's name.");

            Assert.True(AgentMemory.CheckConflict(sha, sha, 24, tracked: true, out string refusal));
            Assert.Null(refusal);
        }

        [Fact]
        public void A_tracked_write_whose_base_sha_does_not_match_is_refused()
        {
            Assert.False(AgentMemory.CheckConflict("aaaa", "bbbb", 12, tracked: true, out string refusal));
        }

        [Fact]
        public void A_base_against_a_memory_that_has_been_emptied_is_refused()
        {
            Assert.False(AgentMemory.CheckConflict(AgentMemory.Sha256Hex("there was one"),
                                                   AgentMemory.NO_MEMORY_SHA, 0, tracked: true,
                                                   out string refusal));
            Assert.Contains("emptied", refusal, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void A_digest_that_only_differs_in_case_or_padding_is_the_same_write()
        {
            string sha = AgentMemory.Sha256Hex("memory");

            Assert.True(AgentMemory.CheckConflict(sha.ToUpperInvariant(), sha, 6, tracked: true, out _));
            Assert.True(AgentMemory.CheckConflict("  " + sha + "  ", sha, 6, tracked: true, out _));
        }

        [Fact]
        public void A_whole_agent_save_that_echoes_the_base_it_read_passes_when_nothing_moved()
        {
            // The owner opens the editor, the engine replies with the memory's sha, the owner saves it back
            // unchanged plus their edit: equal bases, so the save goes and the roster is saved with it.
            string baseSha = AgentMemory.Sha256Hex("Remember the owner's name.");

            Assert.True(AgentMemory.CheckConflict(baseSha, baseSha, 24, tracked: true, out string refusal));
            Assert.Null(refusal);
        }

        [Fact]
        public void A_whole_agent_save_whose_base_has_moved_is_refused_on_ONE_line_naming_the_sizes()
        {
            // ⚠️ THIS is the card's headline hazard: an agent called write_memory between the owner opening
            // the editor and pressing Save. The whole-agent save echoes its base sha and is refused instead
            // of silently winning, with the same shape as every other refusal in the engine.
            string read = AgentMemory.Sha256Hex("Remember the owner's name.");
            string now = AgentMemory.Sha256Hex("The agent wrote this itself just now.");

            Assert.False(AgentMemory.CheckConflict(read, now, 37, tracked: true, out string refusal));
            Assert.DoesNotContain("\n", refusal);
            Assert.Contains("37 bytes", refusal);
            Assert.Contains("someone else wrote", refusal, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Tracked_and_untracked_are_different_answers_for_the_same_empty_base()
        {
            // The whole point of moving presence out of the value: the SAME VALUES give different answers
            // once you say whether the field arrived. Under the old ""-means-untracked rule both rows were
            // "allowed", which is how the agent's write got clobbered.
            string now = AgentMemory.Sha256Hex("an agent wrote this while I looked");

            Assert.True(AgentMemory.CheckConflict("", now, 34, tracked: false, out _),
                        "A client that sent no field is still allowed");
            Assert.False(AgentMemory.CheckConflict("", now, 34, tracked: true, out _),
                         "A client that read an empty file is NOT allowed to overwrite");
        }

        #endregion

        #region The digest

        /// <summary>
        /// The published SHA-256 of the ASCII string "abc" — a known vector, so the helper is pinned to
        /// the world rather than to itself.
        /// </summary>
        [Fact]
        public void The_digest_matches_the_published_vector_for_abc()
        {
            Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
                         AgentMemory.Sha256Hex("abc"));
        }

        [Fact]
        public void The_digest_counts_BYTES_so_a_non_ascii_memory_is_not_measured_in_characters()
        {
            // 1 character, 3 bytes. ⚠️ The point of this test: a digest over CHARACTERS would be the same
            // for "é" and for a different one-character string that happens to share its code point in
            // another encoding, and the cap beside it is counted in bytes — so the two would disagree
            // about what the file holds exactly when the memory is not English.
            const string memory = "é";

            Assert.Equal(1, memory.Length);
            Assert.Equal(2, EngineMemory.ByteCount(memory));   // UTF-8: 2 bytes for U+00E9
            Assert.Equal(64, AgentMemory.Sha256Hex(memory).Length);

            // The SHA-256 of the two UTF-8 bytes C3 A9, checked against sha256sum on the raw bytes.
            Assert.Equal("4a99557e4033c3539de2eb65472017cad5f9557f7a0625a09f1c3f6e2ba69c4c",
                         AgentMemory.Sha256Hex(memory));
        }

        [Fact]
        public void Two_memories_that_differ_by_a_single_byte_digest_differently()
        {
            Assert.NotEqual(AgentMemory.Sha256Hex("memory"), AgentMemory.Sha256Hex("memery"));
        }

        [Fact]
        public void No_memory_digests_to_the_empty_string_rather_than_to_a_digest()
        {
            // ⚠️ Deliberately NOT sha256(""). A writer echoes a reply's sha back as its base_sha, so the
            // empty string has to mean "no memory" in both directions — and read as the absence of a
            // digest in the audit trail rather than as one.
            Assert.Equal(string.Empty, AgentMemory.Sha256Hex(string.Empty));
            Assert.Equal(string.Empty, AgentMemory.Sha256Hex(null));
        }

        #endregion

        #region The cap, and which level decided it

        [Fact]
        public void An_agents_own_cap_decides_and_is_reported_as_the_agents()
        {
            Agent agent = new Agent() { MemoryMaxBytes = 8192 };

            Assert.Equal(8192, AgentLimits.MemoryMaxBytes(agent, 2048, out string source));
            Assert.Equal(AgentLimits.CAP_SOURCE_AGENT, source);
        }

        [Fact]
        public void With_no_agent_cap_the_engine_setting_decides_and_is_reported_as_the_engine()
        {
            Assert.Equal(2048, AgentLimits.MemoryMaxBytes(new Agent(), 2048, out string source));
            Assert.Equal(AgentLimits.CAP_SOURCE_ENGINE, source);
        }

        [Fact]
        public void With_neither_an_agent_cap_nor_an_engine_setting_the_literal_default_decides()
        {
            // ⚠️ A blank config field reads as 0, so 0 here is the "not set" case, not a zero-byte cap.
            Assert.Equal(AgentLimits.DEFAULT_MEMORY_MAX_BYTES,
                         AgentLimits.MemoryMaxBytes(new Agent(), 0, out string source));
            Assert.Equal(AgentLimits.CAP_SOURCE_DEFAULT, source);

            Assert.Equal(AgentLimits.DEFAULT_MEMORY_MAX_BYTES,
                         AgentLimits.MemoryMaxBytes(null, 0, out string noAgentSource));
            Assert.Equal(AgentLimits.CAP_SOURCE_DEFAULT, noAgentSource);
        }

        [Fact]
        public void The_source_report_did_not_change_the_number_the_old_overload_returns()
        {
            Agent agent = new Agent() { MemoryMaxBytes = 8192 };

            // ⚠️ The existing two-argument overload is what the tool and the agent save still call, so
            // it has to keep answering exactly what it answered before the source was reported.
            Assert.Equal(AgentLimits.MemoryMaxBytes(agent, 2048), AgentLimits.MemoryMaxBytes(agent, 2048, out _));
            Assert.Equal(AgentLimits.MemoryMaxBytes(new Agent(), 0),
                         AgentLimits.MemoryMaxBytes(new Agent(), 0, out _));
        }

        [Fact]
        public void A_zero_agent_cap_falls_to_the_engine_setting_and_the_source_says_so()
        {
            // ⚠️ 0 is a blank field, not an instruction to refuse every write. (The proto field is a
            // uint32, so a negative agent cap cannot even be expressed — nonsense below int.MaxValue
            // can only come from the engine setting, and that is ClampMemoryMaxBytes' job.)
            Assert.Equal(1024, AgentLimits.MemoryMaxBytes(new Agent() { MemoryMaxBytes = 0 }, 1024,
                                                          out string source));
            Assert.Equal(AgentLimits.CAP_SOURCE_ENGINE, source);
        }

        [Fact]
        public void A_negative_or_zero_value_never_becomes_a_zero_byte_cap()
        {
            // ⚠️ Both read as "not set" and fall to the literal default rather than to a cap that
            // refuses every write and reads as "the engine cannot hold its memory".
            Assert.Equal(AgentLimits.DEFAULT_MEMORY_MAX_BYTES, AgentLimits.ClampMemoryMaxBytes(0));
            Assert.Equal(AgentLimits.DEFAULT_MEMORY_MAX_BYTES, AgentLimits.ClampMemoryMaxBytes(-5));
        }

        [Fact]
        public void A_huge_agent_cap_is_clamped_rather_than_cast_to_a_negative_cap()
        {
            // A uint32 above int.MaxValue lands on a NEGATIVE int when cast, and a negative cap falls
            // through every "<= 0" fallback into refusing everything. Clamped, it means "no cap".
            Assert.Equal(int.MaxValue,
                         AgentLimits.MemoryMaxBytes(new Agent() { MemoryMaxBytes = uint.MaxValue }, 0,
                                                    out string clampedSource));
            Assert.Equal(AgentLimits.CAP_SOURCE_AGENT, clampedSource);
        }

        #endregion

        #region The over-cap refusal still names all three sizes

        [Fact]
        public void An_over_cap_refusal_names_the_current_size_the_attempted_size_and_the_cap()
        {
            string refusal = EngineMemory.Refusal(100, 5000, 1024);

            Assert.Contains("100", refusal);
            Assert.Contains("5000", refusal);
            Assert.Contains("1024", refusal);
            Assert.DoesNotContain("\n", refusal);
        }

        #endregion
    }
}
