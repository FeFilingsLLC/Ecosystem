using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ES.Central.Ui
{
    /// <summary>
    /// One engine behaviour setting: the key it is stored under, and how to describe it.
    ///
    /// ⚠️ The LABEL AND HINT LIVE WITH THE KEY because the key alone says nothing. "SUMMARISEUPPER = 75" is not
    /// readable by anyone who did not write it; "summarise when the run is 75% of the window" is.
    /// </summary>
    public sealed record EngineSetting(string Key, string Label, string Hint, string Default, string Unit = "");

    /// <summary>
    /// How the engine behaves when a run gets long or a proxy stops answering: the settings that used to share a
    /// page with the proxy catalogue.
    ///
    /// ⚠️ A KEY/VALUE BAG, because that is what the engine stores. The nine keys below are the ones it reads; a
    /// page that invented a field would write a key nothing looks at.
    /// </summary>
    public interface IEngineSettingsHost
    {
        Task<Dictionary<string, string>> GetAsync();

        Task SaveAsync(Dictionary<string, string> values);

    }

    /// <summary>
    /// The keys this page edits, with their descriptions. The engine keeps other keys; asking for only these means
    /// a read does not depend on what else happens to be in the bag.
    /// </summary>
    public static class EngineSettingCatalogue
    {
        public static readonly IReadOnlyList<EngineSetting> All = new List<EngineSetting>
        {
            new("CONTEXTWINDOW", "Context window",
                "Tokens an agent run may hold before summarisation is considered. The default an agent falls to "
                + "when its model's connection declares no window of its own.", "32768", "tokens"),

            new("SUMMARISEUPPER", "Summarise above",
                "When a run's context passes this percentage of the window, its history is summarised.", "75", "%"),

            new("SUMMARISETARGET", "Summarise down to",
                "What the summary aims to bring the context back to. Too close to the upper mark and the run "
                + "summarises again immediately.", "30", "%"),

            new("SUMMARISEMODEL", "Summarise with",
                "The model that writes the summary. Blank uses the agent's own selection, which is the expensive "
                + "way to do it — a summary is a small task.", ""),

            new("RUNDEADLINESECONDS", "Step deadline",
                "How long one agent step may take before it is stopped. A step that runs out is reported as a "
                + "failure with this number in the message.", "900", "seconds"),

            new("RUNWALLCAPSECONDS", "Run cap",
                "The longest a whole run may take, across every step. Reaching it ends the run rather than the "
                + "step.", "3600", "seconds"),

            new("IMAGEMAXBYTES", "Image cap",
                "The largest image an agent may be handed. Blank means no cap.", "1048576", "bytes"),

            // The ceiling on an agent's MEMORY FILE, in BYTES. Beside the image cap because it is the same
            // kind of judgement — how much of the estate's budget one agent may spend on itself — but it is
            // a per-run cost rather than a one-off one: memory is re-sent on the first call of EVERY run.
            new("MEMORYMAXBYTES", "Memory cap",
                "The default ceiling on an agent's memory file, in BYTES. It applies to the agent's own "
                + "write_memory tool and to your edit on the agent page alike, and an agent's own memory cap "
                + "field overrides it. Memory is re-sent at the start of every run, so the size of the file "
                + "is a cost paid on every run rather than once.", "4096", "bytes"),

            new("AGENTLLMFALLBACK", "Proxy fallback",
                "Whether an agent moves to the next proxy in its chain when one stops answering. Off means a "
                + "failing proxy fails the run.", "on"),

            new("AGENTIMAGEFALLBACK", "Image connection fallback",
                "The image-generation connection id used when an agent's image connection field is blank. "
                + "Blank refuses image generation; the agent's chat connection is never used.", "")
        };
    }

    // ─────────────────────────── The GLOBAL SYSTEM PROMPT (#44) ───────────────────────────

    /// <summary>
    /// The global system prompt as this engine holds it: the text in force, its size, whether it is custom,
    /// and — crucially — the default the engine composed, WHICH of the two defaults it was and how it knows.
    /// </summary>
    /// <remarks>
    /// ⚠️ THERE IS NO CAP FIELD HERE, and that is not an omission. The global prompt is uncapped, so a
    /// page cannot show a ceiling for it and must not imply one; what it costs is reported in bytes alone.
    ///
    /// ⚠️ The console never holds the default of its own accord: <see cref="DefaultText"/>,
    /// <see cref="DefaultKind"/> and <see cref="DefaultEvidence"/> arrive from the engine, because which
    /// default applies (container or bare-metal box) is DETECTED on that machine and cannot be guessed
    /// here.
    /// </remarks>
    public sealed class GlobalPromptState
    {
        /// <summary>The prompt in force — custom text when stored, else the composed default.</summary>
        public string Text { get; set; } = string.Empty;

        /// <summary>Its size in BYTES. The only measure of size anywhere on this type.</summary>
        public int Bytes { get; set; }

        /// <summary>sha256 hex of <see cref="Text"/>; the next write echoes this back as its base sha.</summary>
        public string Sha { get; set; } = string.Empty;

        /// <summary>"custom" or "default".</summary>
        public string State { get; set; } = string.Empty;

        public bool IsCustom { get; set; }

        /// <summary>The engine's composed default, so a panel can show what reverting would return to.</summary>
        public string DefaultText { get; set; } = string.Empty;

        /// <summary>The size of <see cref="DefaultText"/> in bytes.</summary>
        public int DefaultBytes { get; set; }

        /// <summary>Exactly "container" or "box" — which of the two defaults was composed.</summary>
        public string DefaultKind { get; set; } = string.Empty;

        /// <summary>How the engine decided: the container marker found, or that none was found.</summary>
        public string DefaultEvidence { get; set; } = string.Empty;

        public string LastChanged { get; set; } = string.Empty;
        public string LastActor { get; set; } = string.Empty;

        /// <summary>Every write and revert it can account for, newest last. Reuses the agent memory row: the
        /// trail has the same four fields whatever wrote to it, and a second identical record would drift.</summary>
        public List<AgentMemoryWrite> History { get; set; } = new();

        /// <summary>A readable label for the default in force, for a page that shows one string.</summary>
        public string DefaultLabel => DefaultKind == "container" ? "docker container default" : "bare-metal box default";
    }

    /// <summary>Page-side input to the global prompt write; deliberately not an engine proto type.</summary>
    public sealed class GlobalPromptWriteRequest
    {
        /// <summary>The WHOLE new prompt. Empty means "no custom prompt" and reverts by the engine's rule.</summary>
        public string Text { get; set; } = string.Empty;

        /// <summary>ALWAYS sent, empty included: presence is what lets the engine refuse a stale writer.</summary>
        public string BaseSha { get; set; } = string.Empty;

        /// <summary>Who is writing, for the trail.</summary>
        public string Actor { get; set; } = string.Empty;
    }

    /* ⚠️ WHY THE GLOBAL PROMPT SITS ON THIS HOST AND NOT ON IEngineAgentHost, although it is stored in the
     * agents' memory namespace. It is a whole-engine setting with no agent id, edited on the engine
     * behaviour page (/proxyservers/settings), whose host this is; IEngineAgentHost mirrors the AGENT RPCs
     * one-for-one and takes an id argument every call. Putting it there would give the settings page a
     * second injected client interface for one call.
     */

    /// <summary>
    /// How the engine behaves GLOBALLY rather than per run: the global system prompt every run begins with.
    ///
    /// Mirrors the engine's three RPCs one-for-one — GetGlobalPrompt, WriteGlobalPrompt,
    /// RevertGlobalPrompt — and throws with the engine's own Status.Messages rather than re-deriving a
    /// refusal in a page.
    ///
    /// ⚠️ Revert is a CALL, not a save of empty text: the console must never hold the default, because it
    /// is composed per machine from the box facts and only the engine can compose it.
    /// </summary>
    public interface IEngineGlobalPromptHost
    {
        /// <summary>GetGlobalPrompt — the prompt in force, its size and state, and the composed default.</summary>
        Task<GlobalPromptState> ReadAsync();

        /// <summary>WriteGlobalPrompt — replace the custom prompt. Uncapped: length is never refused.</summary>
        Task<GlobalPromptState> WriteAsync(GlobalPromptWriteRequest request);

        /// <summary>RevertGlobalPrompt — go back to the engine's composed default.</summary>
        Task<GlobalPromptState> RevertAsync(string baseSha, string actor);
    }
}
