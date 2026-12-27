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
}
