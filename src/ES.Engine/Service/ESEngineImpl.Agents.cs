using ES.Proto.Agents;
using Fe.Core;
using System;
using System.Collections.Generic;
using System.IO;

namespace ES.Engine.Service
{
    /// <summary>
    /// Agent lookup for the engine's own tools.
    ///
    /// A tool that acts on the agent roster — dispatch, today — has to be able to answer "does this
    /// agent exist, and what does it hold" without a round trip to its own RPC surface. The roster
    /// is already in memory here; this exposes it read-only rather than a second copy of the truth.
    /// </summary>
    public partial class ESEngineImpl
    {
        /// <summary>One agent by id, or null. The id is matched exactly: no fuzzy matching on a grant.</summary>
        internal static Agent FindAgent(string agentId)
        {
            if (string.IsNullOrWhiteSpace(agentId))
                return null;

            lock (_agents)
            {
                Agent agent;

                return _agents.TryGetValue(agentId.Trim(), out agent) ? agent : null;
            }
        }

        /// <summary>Every agent id on this engine, so a refusal can say what does exist.</summary>
        internal static List<string> AgentIds()
        {
            lock (_agents)
                return new List<string>(_agents.Keys);
        }

        #region Memory

        /// <summary>
        /// Where an agent's memory file lives.
        ///
        /// A file, not a field of the roster. Memory is loaded into every run — so it has to be short,
        /// easy to read whole, and editable by the owner by hand as well as in the console. In
        /// agents.json it would be one more long string in a machine-written file; here it is a text
        /// file with a name you can guess.
        /// </summary>
        internal const string MEMORY_DIRECTORY = "/rt/appData/memory";

        /// <summary>
        /// The memory file for an agent, or null if the id is not a plain one.
        ///
        /// The id arrives from a CLIENT, and it becomes a filename, so it is checked rather than
        /// trusted: letters, digits, dash, underscore and dot, nothing else. Without that, `../../etc/x`
        /// is a memory file and this is a write primitive.
        /// </summary>
        internal static string MemoryPath(string agentId)
        {
            if (string.IsNullOrWhiteSpace(agentId))
                return null;

            string id = agentId.Trim();

            if (!IsPlainAgentId(id))
                return null;

            return Path.Combine(MEMORY_DIRECTORY, id + ".md");
        }

        internal static bool IsPlainAgentId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return false;

            foreach (char c in id)
            {
                if (!char.IsLetterOrDigit(c) && c != '-' && c != '_' && c != '.')
                    return false;
            }

            return id != "." && id != "..";
        }

        /// <summary>
        /// Whether an id names the global system prompt rather than an agent.
        ///
        /// ⚠️ **The rule lives in <see cref="ES.Proto.GlobalPromptId"/>, and this only delegates.** The
        /// console refuses an import under the same id and cannot reference this assembly, so the rule
        /// lives in `ES.Proto` for exactly the reason <see cref="ES.Proto.EndpointLocality"/> lives
        /// there. Do not re-implement it here: a reserved name with two homes drifts, and the copy that
        /// drifts is the one that lets an agent shadow the global prompt.
        /// </summary>
        internal static bool IsReservedAgentId(string id) => ES.Proto.GlobalPromptId.IsReservedAgentId(id);

        /// <summary>The agent's memory, or empty when there is none (which is the normal state).</summary>
        internal static string ReadMemory(string agentId)
        {
            string path = MemoryPath(agentId);

            if (path == null || !File.Exists(path))
                return string.Empty;

            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception exc)
            {
                Logging.Warn($"Could not read the memory file for agent [{agentId}]: {exc.Message}");

                return string.Empty;
            }
        }

        /// <summary>
        /// Write the memory file, with no override from the agent: the engine's own cap decides.
        ///
        /// Kept so a caller that has no agent to resolve an override against (and every caller that predates
        /// the cap) still goes through the one write path rather than reaching for File.WriteAllText.
        /// </summary>
        internal static bool WriteMemory(string agentId, string text)
        {
            // No agent, so no override: the engine setting falls back to the literal default inside the
            // resolver. Same three levels the tool and the owner's save use, so there is one ceiling.
            return WriteMemory(agentId, text,
                               AgentLimits.MemoryMaxBytes(null, MemoryMaxBytesSetting()),
                               out _);
        }

        /// <summary>
        /// Write the memory file under a ceiling, in BYTES. Empty text DELETES it, because an emptied
        /// textarea means "no memory", not "a memory consisting of whitespace" — and a blank file would
        /// still be loaded every run.
        ///
        /// ⚠️ THE CEILING IS AN ARGUMENT, NOT SOMETHING READ HERE. The caller resolves it (agent override →
        /// engine setting → literal default, see <see cref="AgentLimits.MemoryMaxBytes"/>), because this
        /// method is the WRITE and must not be the thing that decides policy — and because the two callers
        /// hold the agent definition in hand already (the run's own agent, or the definition being saved)
        /// while reading the roster back here would be a second lookup of a value they are holding.
        ///
        /// ⚠️ THE CAP COVERS BOTH WRITERS ON PURPOSE. Two things produce a memory file: the agent's own
        /// write_memory tool, and the owner editing it on the agent page. The ceiling lives HERE so neither
        /// can walk around it — the owner's edit is the one that is meant to WIN, and a rule enforced only
        /// in the tool is a rule that half the estate ignores.
        ///
        /// ⚠️ AN OVER-CAP WRITE IS REFUSED WHOLE, NEVER TRIMMED. A memory cut to fit ends mid-sentence and
        /// reads as a memory the agent was handed corrupted, and the agent cannot tell — so the refusal
        /// names the sizes and the writer decides.
        /// </summary>
        /// <param name="maxBytes">The resolved ceiling in bytes for this writer.</param>
        /// <param name="refusal">Why the write was refused, naming the current size, the attempted size and the cap.</param>
        internal static bool WriteMemory(string agentId, string text, int maxBytes, out string refusal)
        {
            refusal = null;

            string path = MemoryPath(agentId);

            if (path == null)
            {
                // No logging here on purpose: this is the RULE, and the estate's rules are pure so they can
                // be tested without an engine around them. The caller reports the refusal to whoever asked.
                refusal = $"Refused: [{agentId}] is not a plain agent id, so it has no memory file.";

                return false;
            }

            // Deleting is not writing, so no ceiling applies to it — see the comment on the whitespace case
            // below. Without this, a confused agent could never empty its own memory.
            bool overCap = maxBytes > 0
                        && !string.IsNullOrWhiteSpace(text)
                        && EngineMemory.ByteCount(text) > maxBytes;

            if (overCap)
            {
                int currentBytes = EngineMemory.ByteCount(ReadMemory(agentId));
                int attemptedBytes = EngineMemory.ByteCount(text);

                refusal = EngineMemory.Refusal(currentBytes, attemptedBytes, maxBytes);

                return false;
            }

            try
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    if (File.Exists(path))
                        File.Delete(path);

                    return true;
                }

                // AtomicFile.Write, not File.WriteAllText: memory is READ at the start of every run, so a
                // half-written file does not merely look wrong for a moment — it begins a run with
                // truncated instructions, and the agent acts on them believing them. Staged beside the
                // file and moved over it, so the previous memory survives a crash mid-write.
                Directory.CreateDirectory(MEMORY_DIRECTORY);
                AtomicFile.Write(path, text);

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Could not write the memory file for agent [{agentId}]", exc);

                refusal = $"The memory file for [{agentId}] could not be written: {exc.Message}";

                return false;
            }
        }

        #region Global system prompt

        /// <summary>
        /// The id under which the GLOBAL system prompt is stored — which is also a filename stem in
        /// the memory namespace, because the prompt IS a memory file (owner's decision: it lives beside
        /// the agents' memory files, in the same namespace).
        ///
        /// ⚠️ ONE STRING, in <see cref="ES.Proto.GlobalPromptId"/>, referenced here and never retyped:
        /// the engine and the console both have to agree on this name (the console refuses an agent
        /// import that shadows it), and two literals would be two spellings that can drift apart.
        /// </summary>
        internal const string GLOBAL_PROMPT_ID = ES.Proto.GlobalPromptId.VALUE;

        /// <summary>
        /// The global prompt's ceiling: ZERO, because the owner decided the global prompt is UNCAPPED —
        /// no cap setting, no ceiling, no over-cap refusal for it.
        ///
        /// 0 is not a magic new rule, it is the rule that already exists: <see cref="WriteMemory(string, string, int, out string)"/>
        /// reads a non-positive maxBytes as "no ceiling" (its cap test is `maxBytes > 0`), so an uncapped
        /// prompt is one call through the SAME write path with 0. Deliberately NOT an engine setting and
        /// NOT MEMORYMAXBYTES / <see cref="AgentLimits.MemoryMaxBytes"/> — those stay per-agent memory
        /// ceilings, and a ceiling for the global prompt would be a second policy nobody asked for.
        /// </summary>
        internal const int GLOBAL_PROMPT_MAX_BYTES = 0;

        /// <summary>
        /// The DEFAULT system prompt every run starts from until the owner stores a custom one.
        ///
        /// ⚠️ THE WORDS ARE NOT HERE. Card #47 owns them and they live in ONE file,
        /// <see cref="EngineGlobalPromptDefaults"/>: two defaults — one for a docker container, one for
        /// a bare-metal box — with the box facts interpolated at the moment the prompt is built, and
        /// the rule that picks between them. A wording change is a diff in that file and nothing else.
        ///
        /// ⚠️ THIS IS A PROPERTY, NOT A CONST, AND THAT IS THE POINT: the text cannot be a compiled
        /// string, because every engine would then describe somebody else's box. It is composed from
        /// this machine's facts each time it is asked for, so it states the machine the run is on.
        ///
        /// ⚠️ It is read at the START of a run and nowhere else (see
        /// <see cref="ReadGlobalSystemPrompt"/>), so the bytes at the head of a thread do not change
        /// under a prefix cache while that thread is running.
        /// </summary>
        internal static string DEFAULT_GLOBAL_SYSTEM_PROMPT => DefaultGlobalSystemPrompt().Text;

        /// <summary>
        /// The default prompt AND how it was arrived at: the text, WHICH of the two defaults was
        /// picked, the evidence for that choice, and the text's size in BYTES.
        ///
        /// ⚠️ The last three travel with the text rather than being re-derived by whoever wants to show
        /// them (#44/#45). The prompt is uncapped, so its byte count is the only bound anyone will ever
        /// see; and a detected choice nobody can inspect is indistinguishable from a guess.
        ///
        /// Never throws: a fact that cannot be read arrives as "unknown" and the text still builds.
        /// </summary>
        internal static EngineGlobalPromptDefaults.Composed DefaultGlobalSystemPrompt() =>
            EngineGlobalPromptDefaults.Read();

        /// <summary>
        /// Where the global system prompt lives: the memory file named by <see cref="GLOBAL_PROMPT_ID"/>.
        ///
        /// The same namespace as every agent's memory (owner's decision), reached through the same
        /// <see cref="MemoryPath"/> so the id-as-filename check applies to the prompt exactly as it
        /// applies to an agent id.
        /// </summary>
        internal static string GlobalSystemPromptPath() => MemoryPath(GLOBAL_PROMPT_ID);

        /// <summary>
        /// The global system prompt for this run: the owner's file when it holds real text, otherwise
        /// <see cref="DEFAULT_GLOBAL_SYSTEM_PROMPT"/>.
        ///
        /// The file exists exactly while a custom value is stored — an empty write DELETES it (the
        /// empty-text-deletes rule in <see cref="WriteMemory(string, string, int, out string)"/>), so
        /// "no file" means "no custom prompt", never "a blank prompt every run".
        /// </summary>
        internal static string ReadGlobalSystemPrompt()
        {
            string path = GlobalSystemPromptPath();

            if (path != null && File.Exists(path))
            {
                try
                {
                    string text = File.ReadAllText(path);

                    if (!string.IsNullOrWhiteSpace(text))
                        return text;
                }
                catch (Exception exc)
                {
                    Logging.Warn($"Could not read the global system prompt file: {exc.Message}");
                }
            }

            return DEFAULT_GLOBAL_SYSTEM_PROMPT;
        }

        /// <summary>
        /// Whether a custom prompt is stored: true iff the file exists and holds non-blank text.
        ///
        /// Same test as <see cref="ReadGlobalSystemPrompt"/> applies, so the console can say "custom"
        /// without reading a file it would only throw away.
        /// </summary>
        internal static bool GlobalSystemPromptIsCustom()
        {
            string path = GlobalSystemPromptPath();

            if (path == null || !File.Exists(path))
                return false;

            try
            {
                return !string.IsNullOrWhiteSpace(File.ReadAllText(path));
            }
            catch (Exception)
            {
                // Unreadable means "cannot tell that it is custom" — fall back to the default.
                return false;
            }
        }

        /// <summary>
        /// THE ONLY WRITER of the global system prompt: one call through <see cref="WriteMemory(string, string, int, out string)"/>.
        ///
        /// ⚠️ This keeps the id-as-filename check, the empty-text-DELETES rule (an empty prompt means
        /// "no custom prompt", which is how a custom prompt is reverted) and the atomic
        /// <see cref="AtomicFile.Write"/> all applying UNCHANGED. A bare File.Delete or
        /// File.WriteAllText here would be a second rule set: a non-atomic write that can leave a
        /// half-written prompt for the next run to believe, and a deletion that skips the memory rules.
        ///
        /// UNCAPPED by construction: <see cref="GLOBAL_PROMPT_MAX_BYTES"/> is 0, which the writer reads
        /// as "no ceiling".
        /// </summary>
        /// <param name="refusal">Why the write was refused (null on success) — the writer's own text.</param>
        internal static bool WriteGlobalSystemPrompt(string text, out string refusal) =>
            WriteMemory(GLOBAL_PROMPT_ID, text, GLOBAL_PROMPT_MAX_BYTES, out refusal);

        /// <summary>
        /// What a prompt costs, in bytes — the prompt is uncapped, so this number is the only bound
        /// anyone will ever see. Delegates to the same measurement every memory uses, because a
        /// prompt measured differently is a prompt that costs differently than it looks.
        /// </summary>
        internal static int GlobalSystemPromptBytes(string text) => EngineMemory.ByteCount(text);

        #endregion

        /// <summary>
        /// The agent as a client should see it: a COPY, with its memory read in.
        ///
        /// A copy because the roster must never acquire a memory value — anything stored on the live
        /// object is what SaveAgents writes to agents.json, and two homes for memory is a drift waiting
        /// to happen.
        /// </summary>
        internal static Agent WithMemory(Agent agent)
        {
            if (agent == null)
                return null;

            Agent copy = agent.Clone();
            copy.Memory = ReadMemory(agent.Id);

            return copy;
        }

        #endregion
    }
}
