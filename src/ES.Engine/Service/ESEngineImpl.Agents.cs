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
        /// Write the memory file. Empty text DELETES it, because an emptied textarea means "no memory",
        /// not "a memory consisting of whitespace" — and a blank file would still be loaded every run.
        /// </summary>
        internal static bool WriteMemory(string agentId, string text)
        {
            string path = MemoryPath(agentId);

            if (path == null)
            {
                // No logging here on purpose: this is the RULE, and the estate's rules are pure so they can
                // be tested without an engine around them. The caller reports the refusal to whoever asked.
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

                Directory.CreateDirectory(MEMORY_DIRECTORY);
                File.WriteAllText(path, text);

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Could not write the memory file for agent [{agentId}]", exc);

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
