using Grpc.Core;
using ES.Proto.Engine;
using Fe.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using FPC = Fe.Proto.Clients;

namespace ES.Engine.Service
{
    /// <summary>
    /// THE GLOBAL SYSTEM PROMPT'S RPC SURFACE (card #44): read it, write it, revert it — three narrow
    /// unary calls modelled on <see cref="ESEngineImpl.GetAgentMemory"/> and
    /// <see cref="ESEngineImpl.WriteAgentMemory"/>, with the global prompt as the one thing that is NOT
    /// an agent's memory.
    ///
    /// ⚠️ WHY NOT REUSE THE MEMORY RPCs WITH THE RESERVED ID. The memory path resolves a PER-AGENT
    /// ceiling (<c>AgentLimits.MemoryMaxBytes</c>) and writes AGENT-scoped provenance, neither of which
    /// applies here: the global prompt is uncapped (#41) and its trail belongs to the owner, not to any
    /// agent. And #43 made <see cref="ESEngineImpl.GLOBAL_PROMPT_ID"/> exactly the one id an agent may
    /// not be, so a client reaching for it by name would be reaching for a name the roster refuses.
    /// Three explicit RPCs keep the memory path an agent path and make this one legible in a proto
    /// reader.
    ///
    /// ⚠️ NO CAP, ANYWHERE. There is no CapBytes, no CapSource and no over-cap refusal in this file or
    /// in its messages: the owner decided the global prompt is UNCAPPED and a write cannot be refused
    /// for being long. What it costs is reported in BYTES and nothing else — the byte count is the only
    /// bound anyone will ever see on something nothing bounds.
    ///
    /// ⚠️ EVERY WRITE AND EVERY REVERT GOES THROUGH ONE PATH:
    /// <see cref="ESEngineImpl.WriteGlobalSystemPrompt"/>, which is itself one call to
    /// <see cref="ESEngineImpl.WriteMemory"/> with a zero ceiling. So the id-as-filename check, the
    /// empty-text-DELETES rule and the atomic write all apply unchanged, and there is no second writer
    /// for the next change to miss.
    ///
    /// ⚠️ PROVENANCE IS A SIDECAR AND IT CARRIES NO TEXT. Each write appends one JSON line
    /// (when, who, bytes, sha) to <c>&lt;reserved id&gt;.history.jsonl</c> beside the file, through the
    /// same <see cref="ESEngineImpl.RecordMemoryWrite"/> both writers funnel into — because the prompt
    /// text is loaded at the head of every run as instructions a model believes, and a note about who
    /// wrote it would become an instruction too. The consequence, recorded rather than assumed away:
    /// the trail says what a write COST and which text it produced, but not what it SAID, so a previous
    /// custom prompt cannot be recovered from the trail alone. That is card #46's decision to make;
    /// adding text storage here would be a side effect nobody asked for.
    /// </summary>
    public partial class ESEngineImpl
    {
        #region Actors and words

        /// <summary>
        /// The actor named in the provenance trail when the OWNER pressed "revert to default".
        ///
        /// Named as a constant for the same reason <see cref="OWNER_EDITOR_ACTOR"/> is: the trail is only
        /// useful if the same hand is always spelled the same way. It is DISTINCT from anything an owner
        /// typing text produces, because "somebody reverted" and "somebody typed this" are different facts
        /// and collapsing them would lose the one thing an audit trail is for.
        /// </summary>
        internal const string GLOBAL_PROMPT_REVERT_ACTOR = "owner (global prompt revert)";

        /// <summary>The actor named when a whole-engine default is written without a console asking.</summary>
        internal const string GLOBAL_PROMPT_DEFAULT_ACTOR = "engine (default prompt)";

        /// <summary>The reply's `state` when a custom prompt is stored.</summary>
        internal const string GLOBAL_PROMPT_STATE_CUSTOM = "custom";

        /// <summary>The reply's `state` when nothing is stored and the composed default answers.</summary>
        internal const string GLOBAL_PROMPT_STATE_DEFAULT = "default";

        #endregion

        #region The pure half — a reply built from values, no box and no file around it

        /// <summary>
        /// Everything a client needs to show and safely re-write the global prompt: the text in force,
        /// its size, whether it is custom, the default and WHICH default was composed with the evidence
        /// behind it, and the writes so far. PURE apart from the arguments handed to it.
        ///
        /// ⚠️ The default and its provenance travel TOGETHER, from
        /// <see cref="EngineGlobalPromptDefaults.Composed"/> rather than being re-derived here: the panel
        /// cannot probe this machine, and a choice it cannot inspect reads as a guess.
        /// </summary>
        internal static GlobalPromptReply BuildGlobalPromptReply(string text, bool isCustom,
                                                                 EngineGlobalPromptDefaults.Composed def,
                                                                 List<AgentMemoryProvenance> history)
        {
            AgentMemoryProvenance newest = history != null && history.Count > 0
                ? history[history.Count - 1]
                : null;

            return new GlobalPromptReply()
            {
                Status = new FPC.Status() { Success = true },
                Text = text ?? string.Empty,
                Bytes = EngineMemory.ByteCount(text),
                Sha = AgentMemory.Sha256Hex(text),
                State = isCustom ? GLOBAL_PROMPT_STATE_CUSTOM : GLOBAL_PROMPT_STATE_DEFAULT,
                IsCustom = isCustom,
                DefaultText = def?.Text ?? string.Empty,
                DefaultBytes = def?.Bytes ?? 0,
                DefaultKind = def?.Which ?? string.Empty,
                DefaultEvidence = def?.Evidence ?? string.Empty,
                LastChanged = newest?.At ?? string.Empty,
                LastActor = newest?.Actor ?? string.Empty,
                History = { history == null ? Array.Empty<AgentMemoryProvenance>() : history.ToArray() }
            };
        }

        /// <summary>A refused reply: one readable line in Status.Messages, nothing else decided.</summary>
        private static GlobalPromptReply RefusedGlobalPromptReply(params string[] messages)
        {
            GlobalPromptReply reply = new GlobalPromptReply();

            reply.Status.Success = false;

            foreach (string message in messages)
                if (!string.IsNullOrWhiteSpace(message))
                    reply.Status.Messages.Add(message);

            return reply;
        }

        /// <summary>
        /// Whether a write may go over the prompt as it stands now, and if not why.
        ///
        /// The SAME rule as an agent's memory — <see cref="AgentMemory.CheckConflict"/>, reused rather
        /// than reinvented, so a stale editor is refused in one line here exactly as it is on the agent
        /// page. `tracked: true` unconditionally: this RPC takes base_sha from a caller that has just
        /// read (GetGlobalPrompt), so there is no legacy client to spare.
        ///
        /// INTERNAL AND PURE-ish so the conflict branch can be exercised by the unit suite without a
        /// live store: pass the digests you want compared.
        /// </summary>
        internal static bool CheckGlobalPromptConflict(string baseSha, string currentSha, int currentBytes,
                                                       out string refusal) =>
            AgentMemory.CheckConflict(baseSha, currentSha, currentBytes, tracked: true, out refusal);

        #endregion

        /// <summary>
        /// Read the global system prompt IN FORCE. Answers a console that has read nothing yet: the text
        /// either the store holds or the engine composed, its size, whether it is custom, and the
        /// default — WHICH default and how the engine knows.
        ///
        /// Never fails on absence: "no custom prompt" is the normal state and the composed default is
        /// the answer, not an error.
        /// </summary>
        public override async Task<GlobalPromptReply> GetGlobalPrompt(GlobalPromptRequest request,
                                                                      ServerCallContext context)
        {
            try
            {
                bool isCustom = GlobalSystemPromptIsCustom();

                // ⚠️ Read the FILE when a custom prompt is stored, otherwise use the composed default the
                // way every run does — so what the console shows is byte for byte what a future thread's
                // first message begins with, rather than a second reading that could differ from it.
                string text = isCustom ? ReadGlobalSystemPrompt() : DEFAULT_GLOBAL_SYSTEM_PROMPT;

                return BuildGlobalPromptReply(text, isCustom, DefaultGlobalSystemPrompt(),
                                               MemoryHistory(GLOBAL_PROMPT_ID));
            }
            catch (Exception exc)
            {
                Logging.Error("Could not read the global system prompt", exc);

                return RefusedGlobalPromptReply($"Could not read the global system prompt: {exc.Message}");
            }
        }

        /// <summary>
        /// Write the global prompt with owner-authored text — UNCAPPED, so length is never a reason to
        /// refuse. Conflict on base_sha first, then the one write path, then the trail.
        /// </summary>
        public override async Task<GlobalPromptReply> WriteGlobalPrompt(GlobalPromptWriteRequest request,
                                                                         ServerCallContext context)
        {
            try
            {
                string text = request?.Text ?? string.Empty;

                // The digest the prompt stands at RIGHT NOW, taken before the write so a writer that read
                // a stale value is refused rather than merged over somebody else's newer text.
                string currentSha = AgentMemory.Sha256Hex(StoredGlobalPromptText());

                if (!CheckGlobalPromptConflict(request.BaseSha, currentSha,
                                               EngineMemory.ByteCount(StoredGlobalPromptText()),
                                               out string conflict))
                    return RefusedGlobalPromptReply(conflict);

                // ⚠️ THE ONE WRITE PATH, with the zero ceiling that means "no ceiling". Its own refusal is
                // returned verbatim: it names sizes and the rule, which sends an owner somewhere useful.
                if (!WriteGlobalSystemPrompt(text, out string refusal))
                    return RefusedGlobalPromptReply(refusal);

                TraceGlobalPromptWrite(ActorOrDefault(request.Actor, GLOBAL_PROMPT_DEFAULT_ACTOR), text);

                return CurrentGlobalPromptReply();
            }
            catch (Exception exc)
            {
                Logging.Error("Could not write the global system prompt", exc);

                return RefusedGlobalPromptReply($"Could not write the global system prompt: {exc.Message}");
            }
        }

        /// <summary>
        /// Revert to the engine's default: write empty text through the SAME path, which deletes the file
        /// and lets the composed default answer again.
        ///
        /// ⚠️ This exists as its own call rather than a Save carrying "" because the console must never
        /// hold the default — the default is composed per machine from the box facts (#49) and only this
        /// engine can compose it. Sending text from a browser would send a copy of some other machine's
        /// facts back as the prompt.
        ///
        /// ⚠️ Traced as <see cref="GLOBAL_PROMPT_REVERT_ACTOR"/> whatever name arrives on the wire: the
        /// KIND of change is the fact an audit trail is for, and a revert typed under an owner's name is
        /// indistinguishable afterwards from an owner who pasted the default in by hand.
        /// </summary>
        public override async Task<GlobalPromptReply> RevertGlobalPrompt(GlobalPromptRevertRequest request,
                                                                          ServerCallContext context)
        {
            try
            {
                string currentSha = AgentMemory.Sha256Hex(StoredGlobalPromptText());

                if (!CheckGlobalPromptConflict(request?.BaseSha, currentSha,
                                               EngineMemory.ByteCount(StoredGlobalPromptText()),
                                               out string conflict))
                    return RefusedGlobalPromptReply(conflict);

                // Empty text is the encoding of "no custom prompt": the writer DELETES the file. Not an
                // error and not capped, so the only failure worth reporting is the writer's own.
                if (!WriteGlobalSystemPrompt(string.Empty, out string refusal))
                    return RefusedGlobalPromptReply(refusal);

                TraceGlobalPromptWrite(GLOBAL_PROMPT_REVERT_ACTOR, string.Empty);

                return CurrentGlobalPromptReply();
            }
            catch (Exception exc)
            {
                Logging.Error("Could not revert the global system prompt", exc);

                return RefusedGlobalPromptReply($"Could not revert the global system prompt: {exc.Message}");
            }
        }

        #region Small helpers shared by the three calls

        /// <summary>
        /// What the STORE holds, as opposed to what is in force: the custom text when there is one and
        /// empty string when there is not. Distinct from <see cref="ReadGlobalSystemPrompt"/>, which
        /// answers with the composed default — a conflict check has to compare against the file, not
        /// against text that lives only in code.
        /// </summary>
        private static string StoredGlobalPromptText()
        {
            string path = GlobalSystemPromptPath();

            if (path == null || !File.Exists(path))
                return string.Empty;

            try
            {
                string text = File.ReadAllText(path);

                return string.IsNullOrWhiteSpace(text) ? string.Empty : text;
            }
            catch (Exception exc)
            {
                // Unreadable store: treat as empty so a write is attempted rather than blocked forever,
                // and say so — the conflict check compares against nothing in that case.
                Logging.Warn($"Could not read the global system prompt while checking a write: {exc.Message}");

                return string.Empty;
            }
        }

        /// <summary>Build the reply from the CURRENT state of the box and the store.</summary>
        private static GlobalPromptReply CurrentGlobalPromptReply()
        {
            bool isCustom = GlobalSystemPromptIsCustom();

            string text = isCustom ? ReadGlobalSystemPrompt() : DEFAULT_GLOBAL_SYSTEM_PROMPT;

            return BuildGlobalPromptReply(text, isCustom, DefaultGlobalSystemPrompt(),
                                          MemoryHistory(GLOBAL_PROMPT_ID));
        }

        /// <summary>
        /// Append the trail line for a successful write. Best effort through
        /// <see cref="RecordMemoryWrite"/>: a write that has landed is not rolled back because its audit
        /// line could not be appended, but the failure is logged rather than swallowed.
        /// </summary>
        private static void TraceGlobalPromptWrite(string actor, string text)
        {
            RecordMemoryWrite(GLOBAL_PROMPT_ID, actor, text);
        }

        /// <summary>
        /// An actor for the trail, falling back to a constant when the caller sent nothing: the trail must
        /// name a writer on every line, and an empty actor is how two writers become indistinguishable.
        /// </summary>
        internal static string ActorOrDefault(string actor, string fallback) =>
            string.IsNullOrWhiteSpace(actor) ? fallback : actor.Trim();

        #endregion
    }
}
