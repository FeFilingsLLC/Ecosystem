using System;
using System.Text;
using ES.Proto.Engine;
using Fe.Core;
using Fe.Proto.Config;

namespace ES.Engine.Service
{
    /// <summary>
    /// The agent's OWN memory file, from the agent's side: the <c>write_memory</c> tool and the cap that
    /// bounds it.
    ///
    /// ⚠️ THE RULES HERE ARE PURE. The size rule is a rule about a number, so it is a function of two
    /// strings and a ceiling — nothing in this file touches the filesystem to DECIDE anything. That is what
    /// lets the over-cap case be tested without an engine, an app-data directory, or a model: the estate's
    /// rules are written so they can be exercised by the suite rather than by running the product. Only
    /// <see cref="Run"/> reaches the engine, and it does so through <see cref="ESEngineImpl.WriteMemory"/>
    /// — the one write path the owner's save uses as well.
    ///
    /// ⚠️ The cap lives in <see cref="WriteMemory"/> rather than here or in the tool, because TWO writers
    /// produce a memory file: the agent's tool, and the owner editing the file on the agent page. A cap
    /// checked in one of them is a cap that half the estate walks around, and the owner's edit is the one
    /// that is meant to win — so the ceiling has to be enforced where the write happens, not where a
    /// particular caller happens to come in.
    /// </summary>
    internal static class EngineMemory
    {
        public const string TOOL_NAME = "write_memory";

        /// <summary>
        /// The one input. ⚠️ There is deliberately NO agent-id parameter: the file written is always the
        /// CALLER's own memory, taken from the run's agent (<c>_agent.Id</c>). A tool that took an id would
        /// be a way for a model to rewrite another agent's memory, which is a different grant entirely —
        /// and one the model would be asked to supply correctly, every call.
        /// </summary>
        public const string TEXT_PARAM = "text";

        /// <summary>How many BYTES a piece of memory occupies on disk.</summary>
        /// <remarks>
        /// ⚠️ BYTES, never characters. Memory is re-sent in full on the first call of every run, so the
        /// number that matters is what the file costs on the wire and in the context window — and the two
        /// stop being the same number the moment a line is non-ASCII. A cap counted in characters would
        /// let a memory of CJK text be three times the size the owner allowed, silently, on every run.
        /// </remarks>
        internal static int ByteCount(string text) =>
            string.IsNullOrEmpty(text) ? 0 : Encoding.UTF8.GetByteCount(text);

        /// <summary>
        /// Whether this write is allowed, and why not.
        ///
        /// ⚠️ Empty or whitespace text is NEVER refused by the cap: it means "no memory", and it DELETES the
        /// file rather than writing bytes. Refusing a deletion would leave an agent unable to empty its own
        /// memory, which is the one write a confused agent most needs.
        ///
        /// ⚠️ A refusal is WHOLE. The file is never trimmed to fit: a memory cut at the cap would end mid
        /// sentence and read as a memory the agent had been given corrupted, and the agent would carry the
        /// damage forward because the truncation is invisible to it. The caller reports the three sizes and
        /// the writer decides what to do.
        /// </summary>
        /// <param name="currentMemory">What the memory file holds now (empty when there is none).</param>
        /// <param name="newText">The text this write would leave behind.</param>
        /// <param name="maxBytes">The resolved ceiling in bytes (see <see cref="AgentLimits.MemoryMaxBytes"/>).</param>
        internal static bool OverCap(string currentMemory, string newText, int maxBytes, out int attemptedBytes)
        {
            // Deleting is not writing, so no ceiling applies to it.
            if (string.IsNullOrWhiteSpace(newText))
            {
                attemptedBytes = 0;

                return false;
            }

            attemptedBytes = ByteCount(newText);

            return maxBytes > 0 && attemptedBytes > maxBytes;
        }

        /// <summary>
        /// The refusal, in the writer's terms: what the file holds, what this write would have made it, and
        /// the cap. All three, because two of them alone send a person to the wrong fix — the current size
        /// without the cap reads as a full file, the cap without the attempt reads as an empty file.
        /// </summary>
        internal static string Refusal(int currentBytes, int attemptedBytes, int maxBytes) =>
            $"Refused: this write would make your memory {attemptedBytes} bytes, over the {maxBytes}-byte cap "
            + $"for it (it holds {currentBytes} bytes now). Nothing was written — a memory is never trimmed to "
            + "fit. Write less and replace it in one go, or ask the owner to raise the cap: the agent's own "
            + "memory cap field, or MEMORYMAXBYTES on the Engine page.";

        /// <summary>
        /// Run the tool: read what the memory holds, check the size, and write through the ONE path.
        ///
        /// ⚠️ The write is <see cref="ESEngineImpl.WriteMemory"/> and not a second File.WriteAllText, so the
        /// cap, the traversal check and the atomic write cannot drift apart between the tool and the
        /// owner's save. This method adds only the refusal text.
        /// </summary>
        /// <param name="agentId">The CALLING agent's id, from the run — never from the tool's inputs.</param>
        /// <param name="inputs">The tool's inputs; <see cref="TEXT_PARAM"/> is the whole file.</param>
        /// <param name="maxBytes">The resolved ceiling for this agent (see <see cref="AgentLimits.MemoryMaxBytes"/>).</param>
        internal static bool Run(string agentId, Configuration inputs, int maxBytes, out string output)
        {
            string text = inputs == null ? null : Value(inputs, TEXT_PARAM);

            if (string.IsNullOrWhiteSpace(agentId))
            {
                output = "This run has no agent id, so there is no memory file to write.";

                return false;
            }

            // A blank call is a deletion, and it does not need the size of what is there to be checked.
            if (string.IsNullOrWhiteSpace(text))
                return Delete(agentId, text, out output);

            string current = ESEngineImpl.ReadMemory(agentId);
            int currentBytes = ByteCount(current);

            if (OverCap(current, text, maxBytes, out int attemptedBytes))
            {
                output = Refusal(currentBytes, attemptedBytes, maxBytes);

                return false;
            }

            return Write(agentId, text, maxBytes, out output);
        }

        /// <summary>Empty text means "no memory": the file goes away, and that is never refused.</summary>
        private static bool Delete(string agentId, string text, out string output)
        {
            if (!ESEngineImpl.WriteMemory(agentId, text, AgentLimits.DEFAULT_MEMORY_MAX_BYTES, out string refusal))
            {
                output = refusal ?? $"The memory for [{agentId}] could not be written.";

                return false;
            }

            // ⚠️ A deletion is a WRITE and it is traced like one: "who emptied this agent's memory" is
            // the first question an owner asks when a memory vanishes. The line records bytes 0 and an
            // empty sha, which is exactly what "no memory" is.
            ESEngineImpl.RecordMemoryWrite(agentId, agentId, text);

            output = "Your memory is now empty: the file has been deleted. It will not be loaded at the start "
                     + "of a future run.";

            return true;
        }

        private static bool Write(string agentId, string text, int maxBytes, out string output)
        {
            if (!ESEngineImpl.WriteMemory(agentId, text, maxBytes, out string refusal))
            {
                // Either over the cap (refusal names the sizes) or the id is not a plain one.
                output = refusal ?? $"The memory for [{agentId}] could not be written.";

                return false;
            }

            // ⚠️ Traced where BOTH writers funnel through — the agent's tool and the owner's console save
            // — so the audit trail names the writer rather than only the file. THIS writer is the agent
            // itself, so the actor is the agent's own id: the tool's inputs deliberately carry no
            // identity of its own, and a model that could name the writer could name anybody. Recorded
            // AFTER the write succeeded and never allowed to fail it: losing a trace line is a smaller
            // harm than refusing a memory the agent needs.
            ESEngineImpl.RecordMemoryWrite(agentId, agentId, text);

            output = $"Your memory has been replaced ({ByteCount(text)} bytes). ⚠️ It takes effect at the START "
                     + "of a future run: this thread keeps the memory it began with.";

            return true;
        }

        private static string Value(Configuration inputs, string key)
        {
            if (inputs == null || inputs.Pairs == null)
                return null;

            foreach (ConfigPair pair in inputs.Pairs)
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value;

            return null;
        }
    }
}
