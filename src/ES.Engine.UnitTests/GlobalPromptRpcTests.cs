using ES.Engine.Service;
using ES.Proto.Engine;
using System.Collections.Generic;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The GLOBAL system prompt's RPC surface (card #44): what the reply carries, and that a stale writer
    /// is refused while LENGTH never is.
    ///
    /// ⚠️ ENGINE-FREE, on purpose and for the reason recorded in GlobalPromptPrefaceTests: nothing here
    /// reads /rt/appData/memory or asserts a live value from ReadGlobalSystemPrompt(). Such a test goes
    /// red the moment the owner stores a real custom prompt — which is using the feature, not a fault in
    /// it — so every case below passes the text and the composed default IN as arguments.
    ///
    /// What IS production code is exercised directly: <see cref="ESEngineImpl.BuildGlobalPromptReply"/> is
    /// the very method the three RPCs return, and <see cref="ESEngineImpl.CheckGlobalPromptConflict"/> is
    /// the very rule WriteGlobalPrompt and RevertGlobalPrompt call before they write. The WIRING — that the
    /// handlers read the store and trace through RecordMemoryWrite — is verified by reading
    /// ESEngineImpl.GlobalPrompt.cs, not by touching the host's files here.
    /// </summary>
    public class GlobalPromptRpcTests
    {
        private const string CUSTOM = "## House rules\nBe brief. Cite the card.";

        /// <summary>
        /// A composed default, built the PURE way: which template plus a facts string. Same shape
        /// <see cref="EngineGlobalPromptDefaults.Compose"/> takes, so no box and no file is read here.
        /// </summary>
        private static EngineGlobalPromptDefaults.Composed Default(string which)
        {
            string text = EngineGlobalPromptDefaults.Compose(
                "container: yes (evidence: /.dockerenv)\nhostname: agent-box [container]", which);

            return new EngineGlobalPromptDefaults.Composed()
            {
                Text = text,
                Which = which,
                Evidence = which == EngineGlobalPromptDefaults.CONTAINER_DEFAULT ? "/.dockerenv" : EngineBoxFacts.EVIDENCE_NONE,
                Bytes = EngineMemory.ByteCount(text)
            };
        }

        #region The reply carries what a panel cannot guess

        [Fact]
        public void A_custom_prompt_is_said_to_be_custom()
        {
            var reply = ESEngineImpl.BuildGlobalPromptReply(CUSTOM, isCustom: true,
                                                           Default(EngineGlobalPromptDefaults.BOX_DEFAULT),
                                                           new List<AgentMemoryProvenance>());

            Assert.True(reply.IsCustom);
            Assert.Equal(ESEngineImpl.GLOBAL_PROMPT_STATE_CUSTOM, reply.State);
            Assert.Equal(CUSTOM, reply.Text);
        }

        [Fact]
        public void No_stored_prompt_is_said_to_be_the_default_and_the_default_rides_with_it()
        {
            EngineGlobalPromptDefaults.Composed def = Default(EngineGlobalPromptDefaults.BOX_DEFAULT);

            var reply = ESEngineImpl.BuildGlobalPromptReply(def.Text, isCustom: false, def,
                                                            new List<AgentMemoryProvenance>());

            Assert.False(reply.IsCustom);
            Assert.Equal(ESEngineImpl.GLOBAL_PROMPT_STATE_DEFAULT, reply.State);
            Assert.Equal(def.Text, reply.DefaultText);

            // The panel shows WHAT A REVERT RETURNS TO without holding the default itself (#45).
            Assert.NotEmpty(reply.DefaultText);
        }

        [Fact]
        public void WHICH_default_is_container_or_box_travels_with_its_evidence()
        {
            var container = ESEngineImpl.BuildGlobalPromptReply("", false,
                Default(EngineGlobalPromptDefaults.CONTAINER_DEFAULT),
                new List<AgentMemoryProvenance>());

            var box = ESEngineImpl.BuildGlobalPromptReply("", false,
                Default(EngineGlobalPromptDefaults.BOX_DEFAULT),
                new List<AgentMemoryProvenance>());

            // ⚠️ The console cannot probe this machine, so both halves have to arrive rather than be derived.
            Assert.Equal(EngineGlobalPromptDefaults.CONTAINER_DEFAULT, container.DefaultKind);
            Assert.Equal(EngineGlobalPromptDefaults.BOX_DEFAULT, box.DefaultKind);

            Assert.NotEmpty(container.DefaultEvidence);
            Assert.Contains("/.dockerenv", container.DefaultEvidence);
        }

        [Fact]
        public void Size_is_reported_in_bytes_for_both_texts_and_never_as_a_cap()
        {
            EngineGlobalPromptDefaults.Composed def = Default(EngineGlobalPromptDefaults.BOX_DEFAULT);

            var reply = ESEngineImpl.BuildGlobalPromptReply("héllo", isCustom: true, def,
                                                            new List<AgentMemoryProvenance>());

            // 6 bytes, not 5 characters: the number is the wire size, whatever the cap discussion says.
            Assert.Equal(System.Text.Encoding.UTF8.GetByteCount("héllo"), reply.Bytes);
            Assert.Equal(def.Bytes, reply.DefaultBytes);

            // UNCAPPED: there is no ceiling field on this message at all, so nothing in it can refuse a
            // write for being long. Reflection over the type states that better than a comment does.
            foreach (var member in typeof(ES.Proto.Engine.GlobalPromptReply).GetMembers())
            {
                Assert.DoesNotContain("cap", member.Name.ToLowerInvariant());
            }
        }

        #endregion

        #region The trail

        [Fact]
        public void The_newest_history_entry_becomes_last_changed_and_last_actor()
        {
            var history = new List<AgentMemoryProvenance>
            {
                new AgentMemoryProvenance() { At = "2026-01-01T00:00:00Z", Actor = "owner (console)", Bytes = 3 },
                new AgentMemoryProvenance() { At = "2026-12-27T10:30:00Z", Actor = ESEngineImpl.GLOBAL_PROMPT_REVERT_ACTOR, Bytes = 9 },
            };

            var reply = ESEngineImpl.BuildGlobalPromptReply(CUSTOM, true,
                Default(EngineGlobalPromptDefaults.BOX_DEFAULT), history);

            Assert.Equal("2026-12-27T10:30:00Z", reply.LastChanged);
            Assert.Equal(ESEngineImpl.GLOBAL_PROMPT_REVERT_ACTOR, reply.LastActor);

            // Newest last, the order a person reads a history in.
            Assert.Equal(history[history.Count - 1].At, reply.History[reply.History.Count - 1].At);
        }

        [Fact]
        public void An_empty_trail_leaves_the_provenance_fields_empty_rather_than_failing()
        {
            var reply = ESEngineImpl.BuildGlobalPromptReply(CUSTOM, true,
                Default(EngineGlobalPromptDefaults.BOX_DEFAULT), new List<AgentMemoryProvenance>());

            Assert.Equal(string.Empty, reply.LastChanged);
            Assert.Equal(string.Empty, reply.LastActor);
            Assert.Empty(reply.History);
        }

        [Fact]
        public void A_revert_is_named_differently_from_an_owner_typing_the_same_text()
        {
            // ⚠️ Two constants, one per kind of change: "somebody reverted" and "somebody pasted this in"
            // are different facts, and collapsing them loses what the trail is for.
            Assert.NotEqual(ESEngineImpl.GLOBAL_PROMPT_REVERT_ACTOR, ESEngineImpl.OWNER_EDITOR_ACTOR);
            Assert.Contains("revert", ESEngineImpl.GLOBAL_PROMPT_REVERT_ACTOR);

            // A caller that names nobody still gets a name on its line: an empty actor is how two writers
            // become indistinguishable after the fact.
            Assert.Equal(ESEngineImpl.GLOBAL_PROMPT_DEFAULT_ACTOR,
                         ESEngineImpl.ActorOrDefault(null, ESEngineImpl.GLOBAL_PROMPT_DEFAULT_ACTOR));
            Assert.Equal(ESEngineImpl.GLOBAL_PROMPT_DEFAULT_ACTOR,
                         ESEngineImpl.ActorOrDefault("   ", ESEngineImpl.GLOBAL_PROMPT_DEFAULT_ACTOR));

            // An actor that arrives is used as the caller named it — only trimmed, never reworded.
            Assert.Equal("owner (console)",
                         ESEngineImpl.ActorOrDefault("  owner (console)  ", ESEngineImpl.GLOBAL_PROMPT_DEFAULT_ACTOR));
        }

        #endregion

        #region Conflict, and length never refusing

        [Fact]
        public void A_write_that_read_nothing_may_go_over_an_unwritten_prompt()
        {
            // Nothing stored digests to the same sha an empty write claims, so first use is never refused.
            string empty = AgentMemory.Sha256Hex(string.Empty);

            Assert.True(ESEngineImpl.CheckGlobalPromptConflict(empty, empty, 0, out string refusal));
            Assert.Null(refusal);
        }

        [Fact]
        public void A_stale_base_sha_is_refused_in_one_line_and_names_no_size_of_the_attempt()
        {
            string now = AgentMemory.Sha256Hex(CUSTOM);
            string stale = AgentMemory.Sha256Hex("an older prompt");

            Assert.False(ESEngineImpl.CheckGlobalPromptConflict(stale, now, EngineMemory.ByteCount(CUSTOM),
                                                               out string refusal));

            Assert.False(string.IsNullOrWhiteSpace(refusal));
            Assert.Single(refusal.Split('\n'));

            // One line, and it says the file moved — the memory convention reused rather than reinvented.
            Assert.StartsWith("Refused:", refusal);
            Assert.Contains("wrote this", refusal);
        }

        [Fact]
        public void A_long_prompt_is_not_refused_here_because_length_is_not_a_rule()
        {
            // ⚠️ The point of the uncapped decision: a prompt of ANY length passes, because the only thing
            // this rule checks is whether the writer read what is on disk right now. Nothing here counts
            // bytes against anything — there is no ceiling for the global prompt to count against.
            string text = new string('x', 200000);
            string sha = AgentMemory.Sha256Hex(text);

            Assert.True(ESEngineImpl.CheckGlobalPromptConflict(sha, sha, EngineMemory.ByteCount(text),
                                                             out string refusal));
            Assert.Null(refusal);

            // And the size of such a prompt is still REPORTED in bytes rather than refused (#44's "the size
            // is always reported in BYTES"), which is what BuildGlobalPromptReply does with any text.
            var reply = ESEngineImpl.BuildGlobalPromptReply(text, isCustom: true,
                Default(EngineGlobalPromptDefaults.BOX_DEFAULT), new List<AgentMemoryProvenance>());

            Assert.Equal(EngineMemory.ByteCount(text), reply.Bytes);
        }

        #endregion

        #region The digest a panel must send (card #45)

        [Fact]
        public void The_replys_sha_is_the_digest_of_the_text_in_force_not_of_the_stored_file()
        {
            /* ⚠️ THE TRAP A PANEL WALKS INTO, ASSERTED HERE ON THE ENGINE'S OWN CODE.
             *
             * BuildGlobalPromptReply hashes the text IN FORCE — the composed default when nothing is stored —
             * while WriteGlobalPrompt checks a writer's base against `StoredGlobalPromptText()`, the FILE,
             * which digests to AgentMemory.NO_MEMORY_SHA when there is none. On a fresh engine those two
             * digests are NOT equal, so a console that echoes the reported sha back is refused on its very
             * first save — the state every owner begins in.
             *
             * The fix belongs to the console (card #45 in ES.Central.Ui: GlobalPromptPanel.BaseShaFor sends
             * the empty digest when nothing is custom) and NOT to the RPC, whose rule for a stored prompt is
             * right; this test records the asymmetry so the console rule has something to point at. It is
             * asserted against the pure functions only — no file, no box, no live store is read here.
             */
            EngineGlobalPromptDefaults.Composed def = Default(EngineGlobalPromptDefaults.BOX_DEFAULT);

            var reply = ESEngineImpl.BuildGlobalPromptReply(def.Text, isCustom: false, def,
                                                            new List<AgentMemoryProvenance>());

            string fresh = AgentMemory.NO_MEMORY_SHA;      // the digest of the stored file: nothing is stored
            string reported = reply.Sha;                   // the digest of the default now in force

            Assert.Equal(AgentMemory.Sha256Hex(def.Text), reported);
            Assert.NotEqual(fresh, reported);

            // Echoing the reported sha is REFUSED: this is the first save a new panel would attempt.
            Assert.False(ESEngineImpl.CheckGlobalPromptConflict(reported, fresh, 0, out string refusedEcho));
            Assert.StartsWith("Refused:", refusedEcho);

            // And the digest of what is actually stored goes through, which is what the panel sends.
            Assert.True(ESEngineImpl.CheckGlobalPromptConflict(fresh, fresh, 0, out string accepted));
            Assert.Null(accepted);

            // ⚠️ The guard that keeps the console's rule safe: a reader who saw the DEFAULT (empty base) is
            // still refused once somebody else has stored a prompt, because the file no longer digests to
            // empty. The conflict rule is not weakened by sending an empty base.
            string stored = AgentMemory.Sha256Hex(CUSTOM);

            Assert.False(ESEngineImpl.CheckGlobalPromptConflict(fresh, stored, EngineMemory.ByteCount(CUSTOM),
                                                               out string stolen));
            Assert.StartsWith("Refused:", stolen);

            // A custom prompt is compared digest for digest, so its own reported sha goes back unchanged.
            var custom = ESEngineImpl.BuildGlobalPromptReply(CUSTOM, isCustom: true, def,
                                                              new List<AgentMemoryProvenance>());

            Assert.Equal(stored, custom.Sha);
            Assert.True(ESEngineImpl.CheckGlobalPromptConflict(custom.Sha, stored,
                                                              EngineMemory.ByteCount(CUSTOM), out string clean));
            Assert.Null(clean);
        }

        #endregion
    }
}
