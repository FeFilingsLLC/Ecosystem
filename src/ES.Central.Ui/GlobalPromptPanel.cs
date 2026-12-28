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
    }
}
