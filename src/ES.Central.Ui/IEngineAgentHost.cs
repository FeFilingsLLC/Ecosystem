using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ES.Central.Ui
{
    /// <summary>
    /// One model turn of an agent's prompt. Carried, not edited, except for the text: the id and the tag are
    /// what the engine records about the prompt and an editor that dropped them would change the record.
    /// </summary>
    public sealed class AgentPrompt
    {
        public string Id { get; set; } = "sysPrompt";
        public string Tag { get; set; } = "Assistant";
        public string Text { get; set; } = string.Empty;

        /// <summary>
        /// The files this prompt carried, as bare REFERENCES (see <see cref="PromptPart"/>).
        ///
        /// ⚠️ CARRIED, NOT EDITED, and it is on the draft on purpose: the manager REPLACES a definition on
        /// update, so a draft that omitted these would delete every attachment the system prompt ever carried.
        /// </summary>
        public List<PromptPart> Parts { get; set; } = new();

        public AgentPrompt Clone() => new()
        {
            Id = Id,
            Tag = Tag,
            Text = Text,
            Parts = (Parts ?? new List<PromptPart>()).ToList()
        };
    }

    /// <summary>
    /// One proxy service an agent may use, and which of that proxy's models it means.
    ///
    /// ⚠️ <see cref="ProxyConnectionId"/> is what actually chooses the model: the proxy asks the connection's
    /// own model and ignores any name the caller sends. An entry with no connection id has no model, and a run
    /// that starts on one fails — which is why the page shows such entries rather than quietly keeping them.
    /// </summary>
    public sealed class AgentProxyChoice
    {
        /// <summary>The proxy SERVICE's id, as the engine's catalogue names it.</summary>
        public string Id { get; set; } = string.Empty;

        /// <summary>Carried, not edited: the endpoint the catalogue entry pointed at when it was chosen.</summary>
        public string Url { get; set; } = string.Empty;

        public string Model { get; set; } = string.Empty;

        /// <summary>Carried, not edited: the engine's own label for the entry.</summary>
        public string Tag { get; set; } = string.Empty;

        public string ProxyConnectionId { get; set; } = string.Empty;

        public AgentProxyChoice Clone() => new()
        {
            Id = Id, Url = Url, Model = Model, Tag = Tag, ProxyConnectionId = ProxyConnectionId
        };
    }

    /// <summary>
    /// An agent definition, as the editor holds it.
    ///
    /// ⚠️ EVERY FIELD THE MESSAGE CARRIES IS HERE, INCLUDING THE ONES THIS FORM CANNOT EDIT. The engine
    /// REPLACES the whole definition on update, so a field missing from this type is a field a save that
    /// changed nothing deletes — silently, and only visible by re-reading the agent afterwards. That rule has
    /// already cost this migration `notifyonfail`, `maxconcurrent`, a routine's next-run time and a proxy
    /// connection's context window.
    ///
    /// A class with settable properties rather than a record: the editor mutates it in place and the
    /// checklists append to its lists as boxes are ticked.
    /// </summary>
    public sealed class AgentDefinition
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;

        public List<AgentProxyChoice> LlmProxy { get; set; } = new();
        public AgentPrompt SystemPrompt { get; set; } = new();

        public List<string> ToolIds { get; set; } = new();
        public List<string> SkillIds { get; set; } = new();

        /// <summary>
        /// The owner's memory note. ⚠️ The engine STORES this in /rt/appData/memory/&lt;id&gt;.md and not on its
        /// record. It remains here because the whole-agent save is still a writer and the existing dirty check
        /// compares it; the memory panel's narrow write uses the separate <see cref="AgentMemory"/> snapshot.
        /// </summary>
        public string Memory { get; set; } = string.Empty;

        /// <summary>0 means the engine's own default — never "no steps".</summary>
        public int MaxSteps { get; set; }

        public int MaxTotalSteps { get; set; }
        public int RunDeadlineSeconds { get; set; }
        public int RunWallCapSeconds { get; set; }
        public int MaxConsecutiveFailures { get; set; }

        /// <summary>
        /// How many BYTES this agent's own memory file may occupy — its OVERRIDE of the engine-level cap.
        /// ⚠️ 0 means "use the ENGINE-level memory cap setting" (MEMORYMAXBYTES on the Engine page), NEVER
        /// "no memory": a zero-byte cap is not an instruction the engine has ever meant, and every level of
        /// it falls back rather than refusing every write.
        ///
        /// ⚠️ The unit is BYTES because the ceiling is on the FILE, and because characters and bytes stop
        /// being the same number the moment a line is non-ASCII. Memory is re-sent as part of the system
        /// preface on the FIRST call of every run, so this size is a cost paid on every run, not once.
        /// </summary>
        public int MemoryMaxBytes { get; set; }

        public List<string> DispatchableAgentIds { get; set; } = new();

        /// <summary>
        /// The image-generation connection this agent names, by id. Empty means fall back to the
        /// ENGINE-level image connection — never "may not generate", and never the agent's chat connection.
        /// </summary>
        public string ImageProxyConnectionId { get; set; } = string.Empty;

        public AgentDefinition Clone() => new()
        {
            Id = Id,
            Name = Name,
            Description = Description,
            LlmProxy = (LlmProxy ?? new List<AgentProxyChoice>()).Select(c => c.Clone()).ToList(),
            SystemPrompt = SystemPrompt?.Clone() ?? new AgentPrompt(),
            ToolIds = (ToolIds ?? new List<string>()).ToList(),
            SkillIds = (SkillIds ?? new List<string>()).ToList(),
            Memory = Memory ?? string.Empty,
            MaxSteps = MaxSteps,
            MaxTotalSteps = MaxTotalSteps,
            RunDeadlineSeconds = RunDeadlineSeconds,
            RunWallCapSeconds = RunWallCapSeconds,
            MaxConsecutiveFailures = MaxConsecutiveFailures,
            MemoryMaxBytes = MemoryMaxBytes,
            DispatchableAgentIds = (DispatchableAgentIds ?? new List<string>()).ToList(),
            ImageProxyConnectionId = ImageProxyConnectionId ?? string.Empty
        };

        /// <summary>
        /// Field-wise comparison, which is what "has this been edited?" means here — the protobuf this type
        /// mirrors compares field-wise too, and repeated fields in order.
        /// </summary>
        public bool SameAs(AgentDefinition other)
        {
            if (other == null)
                return false;

            return string.Equals(Id, other.Id, StringComparison.Ordinal)
                && string.Equals(Name, other.Name, StringComparison.Ordinal)
                && string.Equals(Description, other.Description, StringComparison.Ordinal)
                && string.Equals(Memory, other.Memory, StringComparison.Ordinal)
                && string.Equals(ImageProxyConnectionId, other.ImageProxyConnectionId, StringComparison.Ordinal)
                && MaxSteps == other.MaxSteps
                && MaxTotalSteps == other.MaxTotalSteps
                && RunDeadlineSeconds == other.RunDeadlineSeconds
                && RunWallCapSeconds == other.RunWallCapSeconds
                && MaxConsecutiveFailures == other.MaxConsecutiveFailures
                && MemoryMaxBytes == other.MemoryMaxBytes
                && SamePrompt(SystemPrompt, other.SystemPrompt)
                && SameChoices(LlmProxy, other.LlmProxy)
                && SameList(ToolIds, other.ToolIds)
                && SameList(SkillIds, other.SkillIds)
                && SameList(DispatchableAgentIds, other.DispatchableAgentIds);
        }

        private static bool SamePrompt(AgentPrompt left, AgentPrompt right)
        {
            if (left == null || right == null)
                return left == right;

            return string.Equals(left.Id, right.Id, StringComparison.Ordinal)
                && string.Equals(left.Tag, right.Tag, StringComparison.Ordinal)
                && string.Equals(left.Text, right.Text, StringComparison.Ordinal)
                && (left.Parts ?? new List<PromptPart>()).SequenceEqual(right.Parts ?? new List<PromptPart>());
        }

        private static bool SameChoices(List<AgentProxyChoice> left, List<AgentProxyChoice> right)
        {
            left ??= new List<AgentProxyChoice>();
            right ??= new List<AgentProxyChoice>();

            if (left.Count != right.Count)
                return false;

            for (int i = 0; i < left.Count; i++)
            {
                if (!string.Equals(left[i].Id, right[i].Id, StringComparison.Ordinal)
                    || !string.Equals(left[i].ProxyConnectionId, right[i].ProxyConnectionId, StringComparison.Ordinal)
                    || !string.Equals(left[i].Model, right[i].Model, StringComparison.Ordinal)
                    || !string.Equals(left[i].Url, right[i].Url, StringComparison.Ordinal)
                    || !string.Equals(left[i].Tag, right[i].Tag, StringComparison.Ordinal))
                    return false;
            }

            return true;
        }

        private static bool SameList(List<string> left, List<string> right) =>
            (left ?? new List<string>()).SequenceEqual(right ?? new List<string>());
    }

    /// <summary>
    /// A tool the engine offers an agent. A copy of <c>AgentTool</c>, for the same reason every page DTO is a
    /// copy: a page that renders a name and a source has no business holding a message type.
    /// </summary>
    public sealed record AgentToolRow(string Name, string Description, string Source);

    /// <summary>One write in an agent memory file's sidecar provenance history.</summary>
    public sealed class AgentMemoryWrite
    {
        public string At { get; set; } = string.Empty;
        public string Actor { get; set; } = string.Empty;
        public int Bytes { get; set; }
        public string Sha { get; set; } = string.Empty;
    }

    /// <summary>
    /// An agent's memory FILE as the editor last read it, including the digest both write paths must echo.
    /// The page keeps this snapshot separate from the editable definition: its Sha is the base the next write
    /// claims, not a digest the page re-derives from text somebody may have changed since the read.
    /// </summary>
    public sealed class AgentMemory
    {
        public string Text { get; set; } = string.Empty;
        public int Bytes { get; set; }
        public string Sha { get; set; } = string.Empty;
        public int CapBytes { get; set; }
        public string CapSource { get; set; } = string.Empty;
        public string LastChanged { get; set; } = string.Empty;
        public string LastActor { get; set; } = string.Empty;
        public List<AgentMemoryWrite> History { get; set; } = new();

        /// <summary>An absent file and an empty file are both the normal "no memory yet" state.</summary>
        public bool IsEmpty => string.IsNullOrWhiteSpace(Text);
    }

    /// <summary>The page-side input to the narrow memory write; deliberately not an engine proto type.</summary>
    public sealed class AgentMemoryWriteRequest
    {
        /// <summary>Required by the wire request; kept here because this host method has no separate id argument.</summary>
        public string AgentId { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public string BaseSha { get; set; } = string.Empty;
        public string Actor { get; set; } = string.Empty;
    }

    /// <summary>
    /// What a whole-agent save returned. MemoryBaseSha is the sha the engine read back after writing, so the
    /// page can refresh its snapshot without guessing a digest or making another RPC.
    /// </summary>
    public sealed class AgentSaveResult
    {
        public AgentDefinition Agent { get; set; }
        public string MemoryBaseSha { get; set; } = string.Empty;
    }

    /// <summary>
    /// An agent's DEFINITION: list, read, save, delete, and the tools its connection offers.
    ///
    /// ⚠️ ONLY WHAT IS GENUINELY MISSING. The session and live-run surface is <see cref="ICentralHost"/>
    /// (StartAgentAsync, GetSessionAsync, StopOperationAsync — moved with the Sessions page), the skill list is
    /// <see cref="ICentralHost.ListSkillsAsync"/>, and the proxy catalogue is <see cref="IProxyHost"/>. This
    /// interface exists for the definition calls, the memory file and the tool list, which nothing else answers.
    ///
    /// Mirrors the engine's RPCs one-for-one, deliberately: the engine's rules about what a caller may do stay
    /// in one place per host rather than being re-derived in a page.
    /// </summary>
    public interface IEngineAgentHost
    {
        /// <summary>GetAgentList — the ids of the agents this engine has, in the engine's order.</summary>
        Task<List<string>> ListIdsAsync();

        /// <summary>GetAgentInfo — the definition, or a throw carrying the engine's own words.</summary>
        Task<AgentDefinition> GetAsync(string id);

        /// <summary>
        /// UpdateAgentInfo — the engine REPLACES the definition, so the caller sends a whole one. Returns what
        /// the engine stored, which is what the editor then treats as unmodified.
        ///
        /// ⚠️ memoryBaseSha is ALWAYS sent, including an empty string: presence, not its value, is what makes
        /// the engine check for a writer that moved the file. The page gets it from its AgentMemory snapshot,
        /// refreshed on load and after each successful narrow or whole-agent write. The reply's new sha is
        /// returned here so the next save is based on what the engine actually left on disk.
        /// </summary>
        Task<AgentSaveResult> SaveAsync(AgentDefinition agent, string memoryBaseSha);

        Task DeleteAsync(string id);

        /// <summary>GetAgentMemory — the file, its resolved cap and its sidecar provenance.</summary>
        Task<AgentMemory> MemoryAsync(string id);

        /// <summary>
        /// WriteAgentMemory — replace only the memory file. A cap or conflict refusal is thrown with the
        /// engine's own Status.Messages, never re-derived in the page.
        /// </summary>
        Task<AgentMemory> WriteMemoryAsync(AgentMemoryWriteRequest request);

        /// <summary>GetToolList — the tools the agent's own proxy connection offers. Empty is a real answer.</summary>
        Task<List<AgentToolRow>> ToolsAsync(string agentId);
    }
}
