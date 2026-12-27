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
