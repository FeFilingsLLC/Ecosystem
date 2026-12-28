using System;
using System.Text;

namespace ES.Central.Ui
{
    /// <summary>
    /// Pure presentation rules for the GLOBAL SYSTEM PROMPT panel (card #45) on the Engine behaviour page.
    ///
    /// ⚠️ THERE IS NO CAP MACHINERY HERE AND THERE MUST NOT BE. The global prompt is UNCAPPED (#41): no
    /// ceiling, no over-cap warning, no refusal line about sizes. What replaces it is the size in BYTES and
    /// the one fact that makes the size matter — this text is re-sent on the first call of every run, at the
    /// very beginning of the history (#42). <see cref="AgentMemoryPanel"/>'s CapBytes / CapSourceLabel /
    /// OverCapWarning belong to the memory file and are deliberately not reused.
    ///
    /// The engine stays the authority on conflicts: nothing here decides that a write may overwrite. These
    /// helpers compose the request and word what the page shows.
    /// </summary>
    public static class GlobalPromptPanel
    {
        /// <summary>Named on the provenance trail, so the same hand is always spelled the same way.</summary>
        public const string PanelActor = "owner (global prompt panel)";

        /// <summary>
        /// The digest the engine compares a writer's base against when NOTHING custom is stored: the sha256
        /// of the empty string, which <c>AgentMemory.NO_MEMORY_SHA</c> defines as the empty string itself.
        /// Kept as a named constant because an empty base sha reads like a value nobody filled in, and it is
        /// not — it is the honest digest of the empty file, and <see cref="BaseShaFor"/> is why it is sent.
        /// </summary>
        public const string NoStoredPromptSha = "";

        /// <summary>UTF-8 BYTES, not UTF-16 characters: the engine measures the file and reports bytes.</summary>
        public static int ByteCount(string text) => Encoding.UTF8.GetByteCount(text ?? string.Empty);

        /// <summary>
        /// THE BASE SHA TO SEND — and NOT simply the sha the reply reported.
        ///
        /// ⚠️ THE TRAP THIS EXISTS FOR. <see cref="GlobalPromptState.Sha"/> is the digest of the text IN
        /// FORCE, so on an engine with nothing stored it is the digest of the COMPOSED DEFAULT. The engine's
        /// write compares the base against the digest of the STORED FILE, which is
        /// <see cref="NoStoredPromptSha"/> when nothing is stored. Echoing the reply's sha back on a fresh
        /// engine is therefore refused on the very first save — the state every owner begins in
        /// (see GlobalPromptRpcTests: the two digests are asserted to differ there, on the engine's own
        /// code).
        ///
        /// Both halves of the conflict rule are kept exactly: a stored prompt is compared digest for
        /// digest, and a reader that saw the default while somebody else stored a prompt has an empty base
        /// that no longer matches the file, so it is refused rather than winning.
        /// </summary>
        public static string BaseShaFor(GlobalPromptState state) =>
            state != null && state.IsCustom ? (state.Sha ?? string.Empty) : NoStoredPromptSha;

        /// <summary>
        /// The narrow write: the whole text, the base the panel read, and the panel's own actor. Null is
        /// never sent as a sentinel — the base is always a real string, empty included.
        /// </summary>
        public static GlobalPromptWriteRequest WriteRequest(GlobalPromptState read, string text) => new()
        {
            Text = text ?? string.Empty,
            BaseSha = BaseShaFor(read),
            Actor = PanelActor
        };

        /// <summary>Which value is in force, in the words a reader needs to tell custom from default.</summary>
        public static string InForceLine(GlobalPromptState state)
        {
            if (state == null)
                return "unknown";

            return state.IsCustom
                ? "a custom prompt stored on this engine"
                : "the engine's default — nothing custom is stored";
        }

        /// <summary>
        /// WHICH default the engine composed and the box fact that decided it. The console cannot probe the
        /// machine, so both halves arrive from the engine (#49) and are shown rather than re-derived; a
        /// detected choice nobody can inspect is indistinguishable from a guess.
        /// </summary>
        public static string DefaultLine(GlobalPromptState state)
        {
            if (state == null)
                return "unknown";

            string label = string.IsNullOrWhiteSpace(state.DefaultLabel) ? "the engine's default" : state.DefaultLabel;
            string evidence = string.IsNullOrWhiteSpace(state.DefaultEvidence)
                ? "the engine recorded no evidence for the choice"
                : state.DefaultEvidence;

            return $"{label}, decided by: {evidence}";
        }

        /// <summary>The size in BYTES, and that nothing bounds it. No ceiling is named because none exists.</summary>
        public static string SizeLine(int bytes) =>
            $"{bytes:N0} bytes — uncapped: no size refuses a save.";

        /// <summary>
        /// The one line that makes a size matter here: the prompt is the FIRST thing in the history and is
        /// re-sent on the first call of every run (#42).
        /// </summary>
        public const string CostLine =
            "This text is re-sent on the FIRST call of every run, at the very beginning of the history.";

        /// <summary>
        /// ⚠️ THE HONEST TIMING WORDING (#39's rule, kept word for word): this reaches NEW sessions only.
        /// A continued thread keeps the preface it began with — and because the global prompt is the first
        /// thing in a history, changing it costs a full re-prefill. Nothing here promises that a running
        /// session learns the new text now.
        /// </summary>
        public const string TimingLine =
            "It reaches NEW sessions only: a continued thread keeps the preface it began with, and because "
            + "this text is the first thing in the history, changing it costs a full re-prefill.";

        /// <summary>The provenance line, or null when the engine has no write to account for yet.</summary>
        public static string ProvenanceLine(GlobalPromptState state)
        {
            if (state == null)
                return null;

            if (string.IsNullOrWhiteSpace(state.LastChanged) && string.IsNullOrWhiteSpace(state.LastActor))
                return null;

            return $"Last changed {(string.IsNullOrWhiteSpace(state.LastChanged) ? "at an unknown time" : state.LastChanged)}"
                   + $" by {(string.IsNullOrWhiteSpace(state.LastActor) ? "an unknown writer" : state.LastActor)}.";
        }

        /// <summary>
        /// A digest short enough to connect a refusal to the version it names. The engine prints twelve
        /// characters in its own refusals, so the panel shows the same twelve rather than sixty-four.
        /// </summary>
        public static string ShaShort(string sha) =>
            string.IsNullOrWhiteSpace(sha) ? "(none)" : sha.Trim().Substring(0, Math.Min(12, sha.Trim().Length));

        /// <summary>
        /// The engine's refusal verbatim, folded to one readable line. The panel does not re-word it: the
        /// engine is the authority on why a write was refused.
        /// </summary>
        public static string RefusalLine(string engineMessage)
        {
            if (string.IsNullOrWhiteSpace(engineMessage))
                return "The engine refused the write without giving a reason.";

            return string.Join(" ", engineMessage.Split(
                new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        }

        // ─────────────────────────── "Revert to default" (card #46) ───────────────────────────

        /// <summary>
        /// Whether there is anything for "Revert to default" to do — DECIDED BY CONTENT, not by the
        /// <see cref="GlobalPromptState.IsCustom"/> flag alone.
        ///
        /// ⚠️ THE IMPLEMENTER'S QUESTION, ANSWERED (#46). The engine calls the prompt custom when the file
        /// exists and holds non-blank text, so a custom value that happens to be EXACTLY the composed
        /// default reads as "custom" on the wire (ESEngineImpl.GlobalSystemPromptIsCustom). The panel shows
        /// that case as the default instead: a button labelled "Revert to default" sitting on a prompt that
        /// IS the default is a button that does nothing, and the owner's next click is spent discovering
        /// that. So the test is the bytes, and the flag is only consulted where it can still change the
        /// answer — a value that is not the default is custom whatever the flag says, and an engine that
        /// reported no default text at all (<see cref="GlobalPromptState.DefaultText"/> empty, e.g. a
        /// reply built without one) leaves the flag as the only witness there is.
        ///
        /// ⚠️ NOTHING IS HIDDEN BY THIS. Where the bytes match, the state BEFORE the click is a file on
        /// the engine either way; the difference is what the owner is told, and "already the default" is
        /// the truth of it.
        /// </summary>
        public static bool HasCustomToRevert(GlobalPromptState state)
        {
            if (state == null)
                return false;

            if (!state.IsCustom)
                return false;

            // The flag says custom and the engine sent a default to compare against: the bytes decide.
            if (!string.IsNullOrEmpty(state.DefaultText))
                return !string.Equals(state.Text ?? string.Empty, state.DefaultText, StringComparison.Ordinal);

            return true;
        }

        /// <summary>
        /// Whether the owner EDITED the editor since the panel read the prompt. The revert writes the
        /// engine's own value, so unsaved edits are not what it erases — but the confirm has to say so,
        /// or "this discards your custom text" would be read as covering the half-typed paragraph as well.
        /// </summary>
        public static bool ConfirmNamesUnsavedEdit(GlobalPromptState state, string editorText) =>
            state != null && !string.Equals(editorText ?? string.Empty, state.Text ?? string.Empty, StringComparison.Ordinal);

        /// <summary>
        /// THE BASE SHA A REVERT CARRIES. The same rule as any save (#44), and the same asymmetry (#45):
        /// the reply's Sha digests the text IN FORCE, while RevertGlobalPrompt compares the base against
        /// the digest of the STORED FILE — empty when nothing is stored. Composed with
        /// <see cref="BaseShaFor"/> rather than duplicated, so a revert cannot carry a base a save would
        /// not: a person who pressed revert while somebody else was saving is REFUSED by the engine, not
        /// allowed to win.
        /// </summary>
        public static string RevertBaseSha(GlobalPromptState read) => BaseShaFor(read);

        /// <summary>
        /// ⚠️ A REVERT IS NOT A SAVE OF EMPTY TEXT from this side. The panel sends the base and its own
        /// actor to <c>RevertGlobalPrompt</c> and nothing else: the ENGINE composes the default from this
        /// box's facts, writes it through the one write path, and names the revert on the trail with its
        /// own actor (<c>GLOBAL_PROMPT_REVERT_ACTOR</c>). <see cref="PanelActor"/> is the hand that ASKED;
        /// the engine decides what the trail calls the change. So there is no revert request type here —
        /// only <see cref="RevertBaseSha"/>, and the actor constant the panel has always used.
        /// </summary>

        /// <summary>
        /// ⚠️ WHAT A REVERT CANNOT DO — one clause, said in the confirm text itself. #44 established it and
        /// #46 must not soften it: the provenance sidecar stores At/Actor/Bytes/Sha and NO TEXT
        /// (ESEngineImpl.Memory.cs, <c>ProvenanceLine</c>, written by RecordMemoryWrite). The engine holds
        /// no copy of a custom prompt, and the revert DELETES the file, so the text being discarded cannot
        /// be read back afterwards — from the console, from the trail, or from anywhere else on this box.
        /// The trail says which write produced which digest and how big it was, which is enough to prove
        /// what happened and not enough to undo it.
        /// </summary>
        public const string NotRecoverableClause =
            "The prompt's trail records only when, who, how many bytes and the digest — never the text — and "
            + "the engine keeps no other copy, so this custom text cannot be recovered afterwards.";

        /// <summary>
        /// ⚠️ THE REACH CLAUSE, in the confirm text because "revert" is exactly when a reader assumes it
        /// reached further. The global prompt is stored in the agents' memory namespace under a reserved
        /// name (a reserved id no agent can be), and it is the preface every run begins with. Reverting
        /// touches that one file and nothing else: no agent's <c>memory.md</c> is read, written or
        /// deleted, and the trail of any agent is untouched.
        /// </summary>
        public const string NotAgentMemoryClause =
            "This does not touch any agent's memory file: agent memories live in the same directory, but "
            + "this reverts the one global prompt and nothing else.";

        /// <summary>
        /// ⚠️ THE PER-BOX CLAUSE, in one clause because the owner asked for one. The default is COMPOSED,
        /// not a fixed string (#41/#47/#49): it carries THIS box's facts, and a custom value is static text
        /// that no longer changes when the box does. So a revert on a box that has moved — a new container,
        /// a new address — returns the default FOR THIS BOX, and the confirm says so or the changed address
        /// reads as a bug.
        /// </summary>
        public const string PerBoxClause =
            "The default is composed on this engine from THIS box's facts, so it reflects where the box is "
            + "now — a moved box or a new container returns the default for the box as it is today.";

        /// <summary>
        /// The ONE line the button shows before it does anything: what goes, what comes back, in bytes,
        /// and that the engine decides it. Null when there is nothing custom to revert — a confirm for an
        /// action with nothing to act on is noise.
        ///
        /// ⚠️ NO CAP WORDING HERE AND NONE MAY BE ADDED. The prompt is uncapped (#41), so a revert cannot
        /// be refused for being too large; the only thing that can refuse it is the CONFLICT RULE, which
        /// is why the fewest-bytes phrasing carries no ceiling claim either way.
        /// </summary>
        public static string RevertConfirmLine(GlobalPromptState state)
        {
            if (!HasCustomToRevert(state))
                return null;

            string custom = $"{ByteCount(state.Text):N0} bytes";
            string back = string.IsNullOrEmpty(state.DefaultText)
                ? "the engine's default"
                : $"the engine's default ({ByteCount(state.DefaultText):N0} bytes)";

            return $"Revert to default discards the custom prompt stored on this engine ({custom}) and "
                   + $"returns {back}, composed here for this box.";
        }

        /// <summary>
        /// Which default a revert would return to, phrased as the return and not as a fact about the
        /// present: the panel already shows what is in force, and the confirm answers the other question.
        /// </summary>
        public static string RevertReturnsLine(GlobalPromptState state) =>
            "What comes back is " + DefaultLine(state) + ".";

        /// <summary>
        /// The sentence for a prompt that is ALREADY the default while the engine still calls it custom —
        /// the case <see cref="HasCustomToRevert"/> exists to name. It replaces the confirm rather than
        /// sitting beside it, so the owner is not asked to confirm something with nothing to do.
        /// </summary>
        public const string AlreadyDefaultLine =
            "The custom text stored on this engine is byte for byte the default, so there is nothing to "
            + "revert to.";

        /// <summary>The confirm's own button caption, so the second click never looks like the first.</summary>
        public const string RevertConfirmCaption = "Yes, revert — discard my custom text";

        /// <summary>The first-click caption.</summary>
        public const string RevertCaption = "Revert to default";

        /// <summary>
        /// What the panel says once the engine has answered. The revert is a write that reaches new
        /// sessions only (the preface rule, #42), and the panel shows the engine's own state afterwards
        /// rather than an empty editor — "no custom prompt" is a default, never a blank box.
        /// </summary>
        public const string RevertDoneLine =
            "Reverted: the custom prompt is gone and the engine's default is in force again. It reaches new "
            + "sessions only; a continued thread keeps the preface it began with.";

        /// <summary>
        /// The trail line a revert leaves, folded for the panel: the engine names the revert with its own
        /// actor, so the provenance line after a revert reads as a revert rather than as a save.
        /// </summary>
        public static bool ProvenanceNamesRevert(GlobalPromptState state) =>
            state != null && (state.LastActor ?? string.Empty).IndexOf("revert", StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
