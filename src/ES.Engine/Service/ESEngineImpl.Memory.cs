using Grpc.Core;
using ES.Proto.Engine;
using Fe.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using FPC = Fe.Proto.Clients;

namespace ES.Engine.Service
{
    /// <summary>
    /// An agent's memory as a FILE the owner can read and write from the console, without saving the
    /// whole agent definition — and every write traced to a writer.
    ///
    /// ⚠️ The WRITE goes through <see cref="ESEngineImpl.WriteMemory"/>, the one path the agent's
    /// write_memory tool uses as well. A second File.WriteAllText here would be a second cap, a second
    /// traversal check and a second atomic write, and the estate has already learned that a rule
    /// enforced in one writer is a rule half of it ignores.
    ///
    /// ⚠️ PROVENANCE IS A SIDECAR, NOT PART OF THE TEXT. The memory file is loaded wholesale into the
    /// model's context at the start of EVERY run and is phrased as instructions the model believes. A
    /// line in that text reading "written by owner (console) at 2026-10-06" would be read as an
    /// instruction about the agent — acted on, and counted against its cap on every run forever. So
    /// each write appends ONE JSON line to <c>&lt;agent id&gt;.history.jsonl</c> beside the memory, and
    /// the memory itself stays clean text that <see cref="ESEngineImpl.ReadMemory"/> and
    /// <see cref="EngineMemory.ByteCount"/> never see anything else in.
    /// </summary>
    public partial class ESEngineImpl
    {
        #region The provenance sidecar

        /// <summary>
        /// The history file for an agent's memory, or null if the id is not a plain one.
        ///
        /// Same check as <see cref="MemoryPath"/>: this id also arrives from a client and becomes a
        /// filename, so it is checked rather than trusted, and the two files always sit beside each
        /// other.
        /// </summary>
        internal static string MemoryHistoryPath(string agentId)
        {
            string path = MemoryPath(agentId);

            return path == null ? null : Path.ChangeExtension(path, ".history.jsonl");
        }

        /// <summary>
        /// The entries this engine can still account for, NEWEST LAST, or empty.
        ///
        /// ⚠️ Never throws and never fails a read: a missing history is the normal state for an agent
        /// that has never been written, and a corrupt line is a truncated write, not a memory the
        /// owner cannot see. An unreadable audit trail must not hide the thing being audited.
        /// </summary>
        internal static List<AgentMemoryProvenance> MemoryHistory(string agentId)
        {
            List<AgentMemoryProvenance> entries = new List<AgentMemoryProvenance>();

            string path = MemoryHistoryPath(agentId);

            if (path == null || !File.Exists(path))
                return entries;

            try
            {
                foreach (string line in File.ReadLines(path))
                {
                    AgentMemoryProvenance entry = ParseProvenance(line);

                    if (entry != null)
                        entries.Add(entry);
                }
            }
            catch (Exception exc)
            {
                // The memory itself is still readable, and that is the thing that matters.
                Logging.Warn($"Could not read the memory history for agent [{agentId}]: {exc.Message}");

                return new List<AgentMemoryProvenance>();
            }

            return entries;
        }

        /// <summary>
        /// Append ONE provenance line for a successful write. Both writers funnel through here: the
        /// owner's console save (actor as the client named it) and the agent's own write_memory tool
        /// (actor = the agent's own id).
        ///
        /// ⚠️ Best effort, never fatal. A write that has already succeeded is not rolled back because
        /// its audit line could not be appended — losing the trace is a smaller harm than refusing a
        /// memory an agent needs. The failure is logged so it is not silent.
        /// </summary>
        /// <param name="actor">Who wrote it, e.g. "owner (console)" or an agent id.</param>
        /// <param name="text">The text the write left behind; empty means "no memory".</param>
        internal static void RecordMemoryWrite(string agentId, string actor, string text)
        {
            string path = MemoryHistoryPath(agentId);

            if (path == null)
                return;

            try
            {
                // One compact JSON object per line — appended, never rewritten, so two writers do not
                // have to agree about the ordering of a whole file.
                string line = JsonSerializer.Serialize(new ProvenanceLine(
                    DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss'Z'"),
                    string.IsNullOrWhiteSpace(actor) ? agentId : actor.Trim(),
                    EngineMemory.ByteCount(text),
                    AgentMemory.Sha256Hex(text)));

                Directory.CreateDirectory(MEMORY_DIRECTORY);
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (Exception exc)
            {
                Logging.Warn($"Could not record the memory write for agent [{agentId}]: {exc.Message}");
            }
        }

        /// <summary>One provenance line read back, or null when the line is not a line we wrote.</summary>
        private static AgentMemoryProvenance ParseProvenance(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return null;

            try
            {
                ProvenanceLine entry = JsonSerializer.Deserialize<ProvenanceLine>(line);

                return entry == null
                    ? null
                    : new AgentMemoryProvenance
                    {
                        At = entry.At ?? string.Empty,
                        Actor = entry.Actor ?? string.Empty,
                        Bytes = entry.Bytes,
                        Sha = entry.Sha ?? string.Empty,
                    };
            }
            catch (JsonException)
            {
                // A corrupt line is skipped, not fatal: the rest of the history is still worth showing.
                return null;
            }
        }

        /// <summary>
        /// The on-disk shape of one provenance line.
        ///
        /// ⚠️ Deliberately NOT the proto message: the sidecar is a file an operator can open, and
        /// binding it to a generated proto type would tie the audit trail to a codegen version rather
        /// than to the four values in it.
        /// </summary>
        private sealed class ProvenanceLine
        {
            public string At { get; set; }
            public string Actor { get; set; }
            public int Bytes { get; set; }
            public string Sha { get; set; }

            public ProvenanceLine() { }

            public ProvenanceLine(string at, string actor, int bytes, string sha)
            {
                At = at;
                Actor = actor;
                Bytes = bytes;
                Sha = sha;
            }
        }

        #endregion

        #region The reply

        /// <summary>
        /// Everything a client needs to show and safely re-write one memory: the text, its size, its
        /// digest, the ceiling that bounds it and which level set it, and the writes so far.
        /// </summary>
        private static AgentMemoryReply MemoryReply(string agentId, string text,
                                                    List<AgentMemoryProvenance> history)
        {
            int capBytes = AgentLimits.MemoryMaxBytes(FindAgent(agentId), MemoryMaxBytesSetting(),
                                                      out string capSource);

            AgentMemoryProvenance newest = history.Count > 0 ? history[history.Count - 1] : null;

            return new AgentMemoryReply()
            {
                Status = new FPC.Status() { Success = true },
                Text = text ?? string.Empty,
                Bytes = EngineMemory.ByteCount(text),
                Sha = AgentMemory.Sha256Hex(text),
                CapBytes = capBytes,
                CapSource = capSource,
                LastChanged = newest?.At ?? string.Empty,
                LastActor = newest?.Actor ?? string.Empty,
                History = { history.ToArray() },
            };
        }

        /// <summary>A refused reply: one readable line in Status.Messages, nothing else decided.</summary>
        private static AgentMemoryReply RefusedReply(params string[] messages)
        {
            AgentMemoryReply reply = new AgentMemoryReply();

            reply.Status.Success = false;

            foreach (string message in messages)
                if (!string.IsNullOrWhiteSpace(message))
                    reply.Status.Messages.Add(message);

            return reply;
        }

        #endregion

        /// <summary>
        /// Read an agent's memory as a file. A memory that does not exist is NOT an error: it is the
        /// normal state for most agents, and it answers with empty text and an empty digest.
        /// </summary>
        public override async Task<AgentMemoryReply> GetAgentMemory(AgentMemoryRequest request,
                                                                    ServerCallContext context)
        {
            try
            {
                string agentId = request?.Agentid;

                string text = ReadMemory(agentId);

                return MemoryReply(agentId, text, MemoryHistory(agentId));
            }
            catch (Exception exc)
            {
                Logging.Error($"Could not read the memory for agent [{request?.Agentid}]", exc);

                return RefusedReply($"Could not read the memory: {exc.Message}");
            }
        }

        /// <summary>
        /// Write an agent's memory WITHOUT saving the whole agent definition.
        ///
        /// ⚠️ ORDER MATTERS. The ceiling is resolved first (so a refusal can name the cap), then the
        /// conflict is checked against the file as it stands NOW (so a writer that read a stale memory
        /// is refused rather than merged), and only then is the single write path called — with the
        /// refusal passed straight back, because "could not be written" sends an owner to the wrong
        /// fix while a refusal naming the sizes does not.
        /// </summary>
        public override async Task<AgentMemoryReply> WriteAgentMemory(AgentMemoryWriteRequest request,
                                                                      ServerCallContext context)
        {
            try
            {
                string agentId = request?.Agentid;
                string text = request?.Text;

                // ⚠️ The id arrives from a client and becomes a FILENAME, so it is refused here exactly
                // the way the rest of the engine refuses it — the same MemoryPath check the write
                // itself makes. Checking twice is not paranoia: this one refuses BEFORE the conflict
                // rule reads the current file, so a traversing id cannot even learn what is on disk.
                if (MemoryPath(agentId) == null)
                    return RefusedReply($"Refused: [{agentId}] is not a plain agent id, so it has no memory "
                                        + "file. An id is letters, digits, dash, underscore and dot.");

                string current = ReadMemory(agentId);
                string currentSha = AgentMemory.Sha256Hex(current);

                // ⚠️ tracked: true unconditionally. This RPC REQUIRES a base_sha — it is the writer's own
                // claim about what it read, "" included ("I read it, there was none") — so there is no
                // untracked client here and nothing to skip. Presence only has to be negotiated on the
                // whole-agent envelope, whose shape older clients cannot be asked to change.
                if (!AgentMemory.CheckConflict(request.BaseSha, currentSha, EngineMemory.ByteCount(current),
                                               tracked: true, out string conflict))
                    return RefusedReply(conflict);

                int capBytes = AgentLimits.MemoryMaxBytes(FindAgent(agentId), MemoryMaxBytesSetting(),
                                                          out string capSource);

                // ⚠️ THE ONE WRITE PATH. The cap lives there so both writers are bounded by it, and its
                // refusal — which names the current size, the attempted size and the cap — is the
                // refusal this RPC returns verbatim.
                if (!WriteMemory(agentId, text, capBytes, out string refusal))
                    return RefusedReply(refusal);

                // Traced where BOTH writers funnel through: the write has succeeded at this point, so a
                // failure to record it must not turn a successful save into a failure.
                RecordMemoryWrite(agentId, request.Actor, text);

                return MemoryReply(agentId, string.IsNullOrWhiteSpace(text) ? string.Empty : text,
                                   MemoryHistory(agentId));
            }
            catch (Exception exc)
            {
                Logging.Error($"Could not write the memory for agent [{request?.Agentid}]", exc);

                return RefusedReply($"Could not write the memory: {exc.Message}");
            }
        }
    }
}
