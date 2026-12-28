using ES.Engine.Service;
using ES.Proto.Engine;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// Card #46: what a REVERT to the default does on the engine's side — the parts of it that are rules
    /// rather than wiring.
    ///
    /// ⚠️ ENGINE-FREE, for the reason GlobalPromptRpcTests records: nothing here reads /rt/appData/memory or
    /// asserts a live value from ReadGlobalSystemPrompt(). A test that read the real store would go red the
    /// moment the owner stored a custom prompt, which is using the feature and not a fault in it. Every case
    /// below passes the digests, the texts and the trail IN as arguments, and the production code exercised
    /// is the very code the RPC runs: <see cref="ESEngineImpl.CheckGlobalPromptConflict"/> (called by
    /// RevertGlobalPrompt before it writes), <see cref="ESEngineImpl.BuildGlobalPromptReply"/>,
    /// <see cref="ESEngineImpl.GLOBAL_PROMPT_REVERT_ACTOR"/> and
    /// <see cref="ESEngineImpl.GLOBAL_PROMPT_MAX_BYTES"/>.
    ///
    /// ⚠️ THE HONESTY THIS CARD TURNS ON IS ASSERTED HERE AS A SHAPE, not as a promise: the provenance
    /// sidecar is <c>ProvenanceLine</c> — At, Actor, Bytes, Sha — and there is no text field to hold what was
    /// discarded. The test reads the serialised type by reflection so that adding a text field to the trail
    /// cannot happen silently while the console goes on telling the owner the text cannot be recovered.
    /// </summary>
    public class GlobalPromptRevertTests
    {
        private const string CUSTOM = "## House rules\nBe brief. Cite the card.";

        /// <summary>A composed default, built PURELY: which template plus a facts string, no box read.</summary>
        private static EngineGlobalPromptDefaults.Composed Default()
        {
            string text = EngineGlobalPromptDefaults.Compose(
                "container: yes (evidence: /.dockerenv)\nhostname: agent-box [container]",
                EngineGlobalPromptDefaults.CONTAINER_DEFAULT);

            return new EngineGlobalPromptDefaults.Composed()
            {
                Text = text,
                Which = EngineGlobalPromptDefaults.CONTAINER_DEFAULT,
                Evidence = "/.dockerenv",
                Bytes = EngineMemory.ByteCount(text)
            };
        }

        #region The actor, so a revert reads as a revert

        [Fact]
        public void A_revert_is_named_by_its_own_actor_and_is_never_mistaken_for_an_owner_typing_the_default()
        {
            // RevertGlobalPrompt traces GLOBAL_PROMPT_REVERT_ACTOR whatever name arrives on the wire: the
            // KIND of change is the fact an audit trail is for. An owner who pastes the default in by hand
            // and an owner who pressed the button leave different lines.
            Assert.Equal("owner (global prompt revert)", ESEngineImpl.GLOBAL_PROMPT_REVERT_ACTOR);

            Assert.NotEqual(ESEngineImpl.OWNER_EDITOR_ACTOR, ESEngineImpl.GLOBAL_PROMPT_REVERT_ACTOR);
            Assert.NotEqual(ESEngineImpl.GLOBAL_PROMPT_DEFAULT_ACTOR, ESEngineImpl.GLOBAL_PROMPT_REVERT_ACTOR);

            // ⚠️ AND IT IS DISTINCT FROM THE CONSOLE'S PANEL ACTOR, which is the name the PAGE sends: the
            // trail must say "somebody reverted", not "the panel saved something".
            Assert.NotEqual("owner (global prompt panel)", ESEngineImpl.GLOBAL_PROMPT_REVERT_ACTOR);
            Assert.Contains("revert", ESEngineImpl.GLOBAL_PROMPT_REVERT_ACTOR);
        }

        [Fact]
        public void The_reply_after_a_revert_names_the_revert_on_the_provenance_line()
        {
            // The newest line is what BuildGlobalPromptReply puts on LastChanged/LastActor, and it is what the
            // panel's provenance line reads. A revert therefore arrives at the console already named.
            var history = new List<AgentMemoryProvenance>
            {
                new AgentMemoryProvenance() { At = "2026-01-01T00:00:00Z", Actor = "owner (global prompt panel)", Bytes = 40 },
                new AgentMemoryProvenance() { At = "2026-12-27T10:30:00Z", Actor = ESEngineImpl.GLOBAL_PROMPT_REVERT_ACTOR, Bytes = 0 }
            };

            var reply = ESEngineImpl.BuildGlobalPromptReply(Default().Text, isCustom: false, Default(), history);

            Assert.False(reply.IsCustom);
            Assert.Equal(ESEngineImpl.GLOBAL_PROMPT_STATE_DEFAULT, reply.State);
            Assert.Equal("2026-12-27T10:30:00Z", reply.LastChanged);
            Assert.Equal(ESEngineImpl.GLOBAL_PROMPT_REVERT_ACTOR, reply.LastActor);
            Assert.Contains("revert", reply.LastActor);

            // The trail is kept: the writes before the revert are still accounted for.
            Assert.Equal(2, reply.History.Count);
        }

        #endregion

        #region The default a revert returns to is composed, per box

        [Fact]
        public void A_revert_returns_the_default_composed_for_this_box_not_a_stored_copy_of_one()
        {
            // ⚠️ The owner's second point (#46/#49): the default is COMPOSED, and the reply after a revert
            // carries the text the engine composed NOW, with this box's facts in it. Two boxes compose two
            // different defaults, so a revert on a box that has moved returns the default for where it is —
            // not the text some earlier console pasted in.
            string container = EngineGlobalPromptDefaults.Compose(
                "container: yes (evidence: /.dockerenv)\nhostname: agent-box [container]",
                EngineGlobalPromptDefaults.CONTAINER_DEFAULT);

            string bareMetal = EngineGlobalPromptDefaults.Compose(
                "container: no (no container marker found)\nhostname: other-box",
                EngineGlobalPromptDefaults.BOX_DEFAULT);

            Assert.NotEqual(container, bareMetal);
            Assert.Contains("agent-box", container);
            Assert.Contains("other-box", bareMetal);

            // A revert on each box answers with ITS OWN default — built from the reply, as a client would
            // see it, with nothing stored.
            var onContainer = ESEngineImpl.BuildGlobalPromptReply(container, isCustom: false,
                new EngineGlobalPromptDefaults.Composed()
                {
                    Text = container, Which = EngineGlobalPromptDefaults.CONTAINER_DEFAULT,
                    Evidence = "/.dockerenv", Bytes = EngineMemory.ByteCount(container)
                }, new List<AgentMemoryProvenance>());

            var onBox = ESEngineImpl.BuildGlobalPromptReply(bareMetal, isCustom: false,
                new EngineGlobalPromptDefaults.Composed()
                {
                    Text = bareMetal, Which = EngineGlobalPromptDefaults.BOX_DEFAULT,
                    Evidence = EngineBoxFacts.EVIDENCE_NONE, Bytes = EngineMemory.ByteCount(bareMetal)
                }, new List<AgentMemoryProvenance>());

            Assert.Equal(container, onContainer.Text);
            Assert.Equal(bareMetal, onBox.Text);
            Assert.Equal(EngineGlobalPromptDefaults.CONTAINER_DEFAULT, onContainer.DefaultKind);
            Assert.Equal(EngineGlobalPromptDefaults.BOX_DEFAULT, onBox.DefaultKind);

            // And the reply's size is that text's size, so the console's confirm can name what comes back.
            Assert.Equal(EngineMemory.ByteCount(container), onContainer.Bytes);
            Assert.Equal(EngineMemory.ByteCount(container), onContainer.DefaultBytes);
        }

        [Fact]
        public void A_custom_prompt_is_static_text_and_does_not_follow_the_box()
        {
            // The complement of the clause the confirm carries: WHILE a custom prompt is stored the default
            // composed for the box does not reach a run — the file does — so reverting is exactly what puts
            // the box's own facts back in front of the model. Asserted on the reply's shape only.
            EngineGlobalPromptDefaults.Composed def = Default();

            var custom = ESEngineImpl.BuildGlobalPromptReply(CUSTOM, isCustom: true, def,
                                                             new List<AgentMemoryProvenance>());

            Assert.True(custom.IsCustom);
            Assert.Equal(CUSTOM, custom.Text);
            Assert.Equal(def.Text, custom.DefaultText);        // the default is still REPORTED, so a confirm
                                                               // can say what returning to it means
            Assert.DoesNotContain("agent-box", custom.Text);   // …while the text in force carries no box facts
            Assert.Contains("agent-box", custom.DefaultText);
        }

        #endregion

        #region The conflict rule, which is the only thing that can refuse a revert

        [Fact]
        public void A_revert_pressed_while_somebody_else_was_saving_is_refused_and_not_allowed_to_win()
        {
            // ⚠️ THE BASE SHA OF A REVERT IS THE SAVE'S BASE SHA (#44's rule, #45's asymmetry kept). The
            // reply's Sha digests the text IN FORCE; the stored file digests to AgentMemory.NO_MEMORY_SHA
            // when nothing is stored. RevertGlobalPrompt compares the base against the FILE, so the console
            // must send "" on a fresh engine and the reported sha when a custom prompt is stored.
            EngineGlobalPromptDefaults.Composed def = Default();

            var fresh = ESEngineImpl.BuildGlobalPromptReply(def.Text, isCustom: false, def,
                                                            new List<AgentMemoryProvenance>());

            // On a fresh engine the reported sha is the default's, NOT the empty digest the revert compares
            // against — echoing it back is refused. (Same trap GlobalPromptRpcTests pins for a save.)
            Assert.NotEqual(AgentMemory.NO_MEMORY_SHA, fresh.Sha);
            Assert.False(ESEngineImpl.CheckGlobalPromptConflict(fresh.Sha, AgentMemory.NO_MEMORY_SHA, 0,
                                                               out string refusedEcho));
            Assert.StartsWith("Refused:", refusedEcho);

            // A stale revert: the owner saw the DEFAULT (so the panel sends "") and somebody has since stored
            // a custom prompt. Refused, rather than silently reverting their save away.
            string storedSha = AgentMemory.Sha256Hex(CUSTOM);

            Assert.False(ESEngineImpl.CheckGlobalPromptConflict(AgentMemory.NO_MEMORY_SHA, storedSha,
                                                               EngineMemory.ByteCount(CUSTOM), out string stale));
            Assert.StartsWith("Refused:", stale);
            Assert.Contains("Refused:", stale);

            // The same stale revert IS let through once it was based on the stored prompt: the file still
            // digests to what the panel read.
            Assert.True(ESEngineImpl.CheckGlobalPromptConflict(storedSha, storedSha,
                                                              EngineMemory.ByteCount(CUSTOM), out string clean));
            Assert.Null(clean);
        }

        [Fact]
        public void A_revert_can_never_be_refused_for_being_too_large_because_nothing_bounds_the_prompt()
        {
            // ⚠️ THE OWNER'S FIRST POINT (#46/#41), asserted so no cap refusal can creep back into the
            // revert: the ceiling is ZERO and the writer reads zero as "no ceiling", so a 100 KB custom
            // prompt a revert is about to discard is refused by nothing — the CONFLICT RULE is the only
            // thing that can still refuse it.
            Assert.Equal(0, ESEngineImpl.GLOBAL_PROMPT_MAX_BYTES);

            Assert.False(EngineMemory.OverCap(new string('x', 100000), string.Empty,
                                              ESEngineImpl.GLOBAL_PROMPT_MAX_BYTES, out int attempted));
            Assert.Equal(0, attempted);   // an empty write — the write a revert performs — is measured at 0

            // And the conflict rule has no size half at all: the size it names is only for the message.
            Assert.True(ESEngineImpl.CheckGlobalPromptConflict(string.Empty, string.Empty, 0, out string none));
            Assert.Null(none);
        }

        #endregion

        #region What the trail keeps, and therefore what a revert cannot undo

        [Fact]
        public void The_trail_keeps_no_text_so_a_reverted_custom_prompt_cannot_be_recovered_afterwards()
        {
            /* ⚠️ THE HONESTY #46 TURNS ON, PINNED AS A SHAPE.
             *
             * #39's sidecar stores ONE JSON LINE per write and that line is At, Actor, Bytes, Sha — NO TEXT.
             * RecordMemoryWrite serialises ProvenanceLine (ESEngineImpl.Memory.cs), and the revert DELETES
             * the file by writing empty text through the same path. So the console's confirm says plainly
             * that the discarded custom text cannot be recovered, and this test is why that sentence stays
             * true: it fails the moment a text field is added to the trail without the wording changing.
             *
             * The type is private to ESEngineImpl, so it is read by reflection — deliberately: this is an
             * assertion about what the serialised line CONTAINS, which is the thing the console's claim is
             * about. Nothing is written: a serialised instance is inspected, no file and no box.
             */
            System.Type line = typeof(ESEngineImpl).GetNestedType("ProvenanceLine",
                BindingFlags.NonPublic);

            Assert.NotNull(line);

            string[] names = new string[]
            {
                "At", "Actor", "Bytes", "Sha"
            };

            PropertyInfo[] properties = line.GetProperties(BindingFlags.Public | BindingFlags.Instance);

            Assert.Equal(names.Length, properties.Length);

            foreach (string name in names)
                Assert.Contains(properties, p => p.Name == name);

            // No property of the line can hold prompt text: there is no such field, under any name, and the
            // four that exist are a timestamp, a name, a count and a digest — string or int, nothing that
            // could carry a document.
            foreach (PropertyInfo property in properties)
                Assert.True(property.PropertyType == typeof(string) || property.PropertyType == typeof(int),
                    $"ProvenanceLine.{property.Name} is {property.PropertyType.Name}; the trail keeps no text.");

            object instance = System.Activator.CreateInstance(line,
                "2026-12-27T10:30:00Z", ESEngineImpl.GLOBAL_PROMPT_REVERT_ACTOR, 0,
                AgentMemory.Sha256Hex(string.Empty));

            string json = JsonSerializer.Serialize(instance);

            // The line a revert leaves says when, who, 0 bytes and the digest of nothing — and no text.
            Assert.Contains(ESEngineImpl.GLOBAL_PROMPT_REVERT_ACTOR, json);
            Assert.Contains("2026-12-27T10:30:00Z", json);

            foreach (string forbidden in new[] { "\"Text\"", "\"Content\"", "\"Prompt\"", "\"Value\"" })
                Assert.DoesNotContain(forbidden, json, System.StringComparison.Ordinal);
        }

        [Fact]
        public void The_reply_carries_a_digest_and_a_size_and_never_a_previous_text()
        {
            // The other half of the same honesty: nothing in the REPLY hands the console a previous prompt
            // either. A client that wanted an undo would have nowhere to get the text from — which is why
            // the confirm must not imply one.
            var history = new List<AgentMemoryProvenance>
            {
                new AgentMemoryProvenance()
                {
                    At = "2026-01-01T00:00:00Z", Actor = "owner (global prompt panel)",
                    Bytes = EngineMemory.ByteCount(CUSTOM), Sha = AgentMemory.Sha256Hex(CUSTOM)
                }
            };

            var afterRevert = ESEngineImpl.BuildGlobalPromptReply(Default().Text, isCustom: false, Default(), history);

            string everything = JsonSerializer.Serialize(afterRevert);

            Assert.DoesNotContain("House rules", everything);
            Assert.Contains(AgentMemory.Sha256Hex(CUSTOM), everything);   // the digest is there, the text is not
        }

        #endregion
    }
}
