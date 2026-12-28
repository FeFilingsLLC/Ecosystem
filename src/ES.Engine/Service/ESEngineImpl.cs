using Grpc.Core;
using Fe.Core;
using Fe.Core.ClassFactory;
using ES.Proto.Chat;
using ES.Proto.Engine;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using static ES.Proto.Engine.esengine;
using FPC = Fe.Proto.Clients;
using Fe.Core.Interfaces.FileSystem;
using System.IO;
using Fe.Proto.Config;
using ES.Proto.Agents;
using System.ComponentModel;
using System.Linq;
using ES.Proto.LLM;

namespace ES.Engine.Service
{
    public partial class ESEngineImpl : esengineBase
    {
        #region Constants
        public const string CONFIG_FILE_NAME = "esengine.cfg";
        public const string AGENTS_LIST_FILE = "agents.json";
        public const string TOOLS_LIST_FILE = "tools.json";

        private static string _version = null;
        private static string VERSION
        {
            get
            {
                if (_version == null)
                    _version = Assembly.GetExecutingAssembly().GetName().Version.ToString();

                return _version;
            }
        }

        #region Config File Keys
        public const string AGENT_LIST = "AGENTS";
        public const string LLM_PROXYS = "LLM_PROXYS";

        /// <summary>
        /// How many stored sessions to keep before the oldest are dropped.
        /// </summary>
        /// <summary>
        /// Whether an agent may fall through its ordered LLM proxy chain when one fails. "off" / "0" /
        /// "false" pins a run to the first entry. Lives here rather than in the box's registry file so it can
        /// be changed from the console: this file is what the Engine page edits, and a switch nobody can
        /// reach is a switch nobody uses.
        /// </summary>
        public const string AGENT_LLM_FALLBACK = "AGENTLLMFALLBACK";

        /// <summary>
        /// The image-generation connection used when an agent names none of its own. Lives in this file,
        /// like AGENTLLMFALLBACK, because the Engine page edits this configuration; an unreachable fallback
        /// would make the per-agent choice impossible to operate consistently.
        /// </summary>
        public const string AGENT_IMAGE_FALLBACK = "AGENTIMAGEFALLBACK";

        public const string SESSION_RETENTION = "SESSIONRETENTION";

        /// <summary>
        /// How many agent threads may run at the same time.
        /// </summary>
        public const string MAX_CONCURRENT_OPERATIONS = "MAXCONCURRENTOPERATIONS";

        /// <summary>
        /// How long a skill's script may run before it is killed.
        /// </summary>
        public const string SKILL_SCRIPT_TIMEOUT = "SKILLSCRIPTTIMEOUTSECONDS";

        /// <summary>
        /// Wall-clock ceiling on one run. A step count alone is not a budget:
        /// at this host's inference speed a long run outlasts the
        /// caller's patience before it runs out of turns.
        /// </summary>
        public const string RUN_DEADLINE_SECONDS = "RUNDEADLINESECONDS";

        /// <summary>
        /// Absolute wall-clock ceiling on one run, sitting above <see cref="RUN_DEADLINE_SECONDS"/>.
        ///
        /// It exists because waiting is exempt from the deadline: a run that keeps waiting would
        /// otherwise never end. "Waiting is free" must not mean "a run may go forever".
        /// </summary>
        public const string RUN_WALL_CAP_SECONDS = "RUNWALLCAPSECONDS";

        /// <summary>
        /// How many background jobs (`run_command` with `background`) may be in flight at once.
        /// </summary>
        public const string MAX_CONCURRENT_JOBS = "MAXCONCURRENTJOBS";

        /// <summary>
        /// How long one background job may run before it is killed. The point of a background job is
        /// to outlive a run, so this is deliberately longer than the run deadline.
        /// </summary>
        public const string BACKGROUND_JOB_LIFETIME = "BACKGROUNDJOBLIFESECONDS";

        private const int DEFAULT_MAX_CONCURRENT_OPERATIONS = 8;
        #endregion

        #endregion

        #region Members
        private static Dictionary<string, AgentWorkerThread> _agentWorkerThreads = new Dictionary<string, AgentWorkerThread>();

        private static Dictionary<string, string> _configuration = new Dictionary<string, string>();
        private static Dictionary<string, Agent> _agents = new Dictionary<string, Agent>();
        private static Dictionary<string, Tool> _tools = new Dictionary<string, Tool>();
        #endregion

        #region Properties

        #endregion

        #region Constructor
        public ESEngineImpl()
        {
            if (!LoadConfig())
                Logging.Error($"Failed to load configuration");

            if (!LoadTools())
                Logging.Error($"Failed to load tools");

            if (!LoadAgents())
                Logging.Error($"Failed to load agents");

            // Reads the engine's own list of LLM proxy services. Must come after
            // the agents: it checks that every proxy an agent names is still in
            // that list, which is the whole point of having one.
            InitializeProxies();

            InitializeSessions();
            InitializeSkills();
            InitializeSkillConfig();
            InitializeSkillFiles();
            InitializeCertificateAuthority();
        }
        #endregion

        #region Methods
        /// <summary>
        /// Ping recieved from client
        /// </summary>
        public override Task<FPC.PingReply> Ping(FPC.PingRequest request, ServerCallContext context)
        {
            return Task.FromResult(new FPC.PingReply()
            {
                Version = VERSION,
                Status = new FPC.Status() { Success = true }
            });
        }

        /// <summary>
        /// Get the configuration settings
        /// </summary>
        public override Task<ConfigReply> GetConfig(ConfigRequest request, ServerCallContext context)
        {
            // ⚠️ Status AND Config built explicitly. In this protobuf version a message field is not created for
            // you, so `reply.Status.Success = true` or `reply.Config.Pairs.Add(...)` on a fresh reply is a
            // NullReferenceException — and the catch below then throws a second one trying to add its message
            // to the same null Status, which is how a handler failure becomes an opaque gRPC "Exception was
            // thrown by handler".
            //
            // The Config one only bites when a requested key EXISTS, which is why it survived a first look:
            // before anything was set, the loop body never ran.
            var reply = new ConfigReply() { Status = new FPC.Status(), Config = new Configuration() };

            try
            {
                foreach (var keyName in request.Config.Pairs)
                {
                    if (_configuration.ContainsKey(keyName.Key))
                    {
                        reply.Config.Pairs.Add(new ConfigPair()
                        {
                            Key = keyName.Key,
                            Value = _configuration[keyName.Key]
                        });
                    }
                }

                // ⚠️ Said out loud. This reply used to leave Success at its default of false on the happy
                // path — so a client that checked it (the Proxy Servers page does) treated a perfectly good
                // answer as a failure and quietly showed its own defaults instead of the stored values. A
                // status that is never true is a status nobody can use.
                reply.Status.Success = true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to get engine configuration", exc);

                reply.Status.Messages.Add($"Failed to get engine configuration: {exc.Message}");

                reply.Status.Success = false;
            }

            return Task.FromResult(reply);
        }

        /// <summary>
        /// Set configuration settings
        /// </summary>
        public override Task<ConfigReply> SetConfig(ConfigRequest request, ServerCallContext context)
        {
            var reply = new ConfigReply() { Status = new FPC.Status(), Config = new Configuration() };

            // A client that sends no configuration at all is told so, rather than met with a null dereference.
            if (request.Config == null || request.Config.Pairs.Count == 0)
            {
                reply.Status.Success = false;
                reply.Status.Messages.Add("Nothing to set: the request carried no configuration pairs.");

                return Task.FromResult(reply);
            }

            try
            {

                foreach (var keyName in request.Config.Pairs)
                {
                    if (_configuration.ContainsKey(keyName.Key))
                        _configuration[keyName.Key] = keyName.Value;
                    else
                        _configuration.Add(keyName.Key, keyName.Value);
                }

                // ⚠️ Written down as well as remembered. A setting that lives only in this process is gone at
                // the next restart, and this engine is restarted by every deploy — so a value the console
                // reported as saved would silently revert, which is worse than never offering the setting.
                if (!SaveConfig(out string writeError))
                {
                    reply.Status.Success = false;

                    reply.Status.Messages.Add(
                        $"Set, but only for this process: the configuration file could not be written "
                        + $"({writeError}). It will be lost when the engine restarts.");

                    return Task.FromResult(reply);
                }

                reply.Status.Success = true;
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to set environmental setting in data source", exc);

                reply.Status.Messages.Add($"Failed to set environmental setting in data source: {exc.Message}");

                reply.Status.Success = false;
            }

            return Task.FromResult(reply);
        }

        /// <summary>
        /// Get the list of known agent ids
        /// </summary>
        public override Task<AgentListReply> GetAgentList(AgentListRequest request, ServerCallContext context)
        {
            try
            {
                AgentListReply reply = new AgentListReply()
                {
                    Status = new FPC.Status() { Success = true }
                };

                lock (_agents)
                    reply.Agentids.AddRange(_agents.Keys);

                return Task.FromResult(reply);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to get the agent list", exc);

                return Task.FromResult(new AgentListReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to get the agent list: {exc.Message}" }
                    }
                });
            }
        }

        /// <summary>
        /// Get agent info
        /// </summary>
        public override async Task<AgentResponse> GetAgentInfo(AgentRequest request, ServerCallContext context)
        {
            try
            {
                if (_agents.ContainsKey(request.Agentid))
                {
                    return new AgentResponse()
                    {
                        Status = new FPC.Status() { Success = true },
                        Info = new AgentInfo() { AgentDefinition = WithMemory(_agents[request.Agentid]) }
                    };
                }
                else
                {
                    return new AgentResponse()
                    {
                        Info = new AgentInfo() { AgentDefinition = _agents[request.Agentid] },
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"No agent found with id {request.Agentid}" }
                        }
                    };
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to get agent info for agent {request.Agentid}", exc);

                return new AgentResponse()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to get agent info for agent {request.Agentid}: {exc.Message}" }
                    }
                };
            }
        }

        /// <summary>
        /// Delete an agent
        /// </summary>
        public override async Task<AgentResponse> DeleteAgent(AgentRequest request, ServerCallContext context)
        {
            try
            {
                string agentId = request.Agentid;

                lock (_agentWorkerThreads)
                {
                    if (_agentWorkerThreads.Any(x => x.Value.Agent.Id.Equals(agentId)))
                        return new AgentResponse()
                        {
                            Status = new FPC.Status()
                            {
                                Success = false,
                                Messages = { $"Cannot delete agent {request.Agentid} because it is currently running" }
                            }
                        };
                }


                Agent removed = null;
                if (_agents.ContainsKey(agentId))
                {
                    removed = _agents[agentId];
                    _agents.Remove(agentId);

                    // Persist, or the agent comes back on the next restart.
                    SaveAgents();
                }
                else
                    return new AgentResponse()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"No agent found with id {request.Agentid}" }
                        }
                    };

                return new AgentResponse()
                {
                    Status = new FPC.Status() { Success = true },
                    Info = new AgentInfo()
                    {
                        AgentDefinition = removed
                    }
                };
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to delete agent {request.Agentid}", exc);

                return new AgentResponse()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to delete agent {request.Agentid}: {exc.Message}" }
                    }
                };
            }
        }

        /// <summary>
        /// The actor named in the provenance trail for a whole-agent save: a person pressing Save in the
        /// agent editor. Named as a constant because it has to read IDENTICALLY on every one of those lines
        /// — "who wrote this" is only useful if the same hand is always spelled the same way, and a
        /// literal repeated at the call site is how two spellings get into an audit trail.
        /// </summary>
        internal const string OWNER_EDITOR_ACTOR = "owner (agent editor)";

        /// <summary>
        /// Update agent info
        /// </summary>
        public override async Task<AgentResponse> UpdateAgentInfo(AgentInfo request, ServerCallContext context)
        {
            try
            {
                string agentId = request.AgentDefinition == null ? null : request.AgentDefinition.Id;

                // The id IS the key the agent is stored and addressed by, so it
                // cannot be blank, and whitespace around it would create a second
                // agent that looks identical in the console.
                if (string.IsNullOrWhiteSpace(agentId) || !string.Equals(agentId, agentId.Trim(), StringComparison.Ordinal))
                {
                    return new AgentResponse()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"An agent needs an id: non-empty, with no leading or trailing whitespace (got [{agentId}])" }
                        }
                    };
                }

                // The id names the GLOBAL system prompt's memory file, which shares the memory namespace
                // with every agent (see ES.Proto.GlobalPromptId). Saving an agent under that id would
                // put that agent's memory ON the global prompt — and it is refused on CREATE/SAVE only:
                // an agent that already has this id stays readable, listable and deletable, and the
                // store keeps writing the prompt through WriteMemory with that id.
                if (IsReservedAgentId(agentId))
                {
                    return new AgentResponse()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"[{GLOBAL_PROMPT_ID}] belongs to the global system prompt, not to an agent: choose another id. An agent that already has this id stays readable, listable and deletable — only creating or saving it is refused." }
                        }
                    };
                }

                Agent newAgentDefinition = request.AgentDefinition;

                // An agent SELECTS proxy services; it does not name endpoints. A
                // selection this engine does not have is refused here rather than
                // accepted, because the alternative is an agent that looks fully
                // configured and cannot run a single step.
                List<string> missingProxies = MissingProxies(newAgentDefinition);

                if (missingProxies.Count > 0)
                {
                    return new AgentResponse()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages =
                            {
                                $"Unknown LLM proxy service(s): {string.Join(", ", missingProxies)}. "
                                + "Add them on the Proxy Servers page, or select one this engine has."
                            }
                        }
                    };
                }

                /* ⚠️ THE CONFLICT CHECK, AND IT RUNS BEFORE THE ROSTER IS TOUCHED. This whole-agent save
                 * writes the agent's memory file out of the textarea, so it is a SECOND writer of that file
                 * — the other being the agent's own write_memory tool (#38). An owner who opened the editor
                 * before an agent wrote its memory and presses Save afterwards must be REFUSED, not allowed
                 * to clobber silently; that is exactly the hazard this card exists for, and the narrow
                 * WriteAgentMemory RPC does not close it because the Save button never goes through it.
                 *
                 * Checked against the file as it stands NOW, using the one rule (AgentMemory.CheckConflict)
                 * rather than a second comparison, and refused with the same shape as every other refusal
                 * here: Status.Success false and ONE readable line in Messages. Nothing above has yet been
                 * applied — the roster below is untouched, so the definition is not half-saved.
                 *
                 * Back-compatibility lives in the rule's `tracked` argument, and its input is the wire's
                 * FIELD PRESENCE rather than the field's value: HasMemoryBaseSha false means an old console,
                 * MAUI phone or routine that has never heard of the field sent nothing at all, so those
                 * clients keep saving exactly as they always have. HasMemoryBaseSha true with an empty value
                 * means "I read this file and it had no memory" — which is CHECKED, because that is precisely
                 * the state a person sees before any agent has written anything and the state the card exists
                 * to protect. Encoding that distinction in the value instead would have skipped the check for
                 * the empty-memory case too.
                 */
                string currentMemory = ReadMemory(agentId);

                if (!AgentMemory.CheckConflict(request.MemoryBaseSha, AgentMemory.Sha256Hex(currentMemory),
                                               EngineMemory.ByteCount(currentMemory),
                                               request.HasMemoryBaseSha, out string conflict))
                {
                    Logging.Warn($"Refused an agent save whose memory base sha had moved for agent [{agentId}]: {conflict}");

                    return new AgentResponse()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"The agent was not saved: {conflict}" }
                        }
                    };
                }

                // The memory is a FILE the owner keeps, not a field of the roster: stored here it would
                // have two homes and drift. Take it off the definition before it is stored, and put it
                // back on the reply so the console's draft keeps what was just saved.
                //
                // ⚠️ The ceiling is resolved HERE and passed in, because the definition being saved holds
                // the agent's own override and the engine holds the setting — this is the one place that
                // has both, and the write itself must not go looking for policy. The refusal is passed
                // back through so the owner sees the SIZES rather than "could not be written", which sends
                // them to the wrong fix.
                if (!WriteMemory(agentId, newAgentDefinition.Memory,
                                 AgentLimits.MemoryMaxBytes(newAgentDefinition, MemoryMaxBytesSetting()),
                                 out string memoryRefusal))
                {
                    Logging.Warn($"Refused a memory write for agent [{agentId}]: {memoryRefusal}");

                    return new AgentResponse()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"The agent was not saved: {memoryRefusal}" }
                        }
                    };
                }

                /* ⚠️ PROVENANCE FOR THE MOST COMMON WRITER OF ALL. Every other writer of a memory traces
                 * itself (the agent's tool records actor = its own id; the console's memory panel names
                 * itself), so without this line these are the ONLY lines in the audit trail with nobody
                 * named beside them — and "every line traceable to who wrote it" would be false for the
                 * path most saves take.
                 *
                 * The actor reads "owner (agent editor)" because that is literally what happened: a person
                 * pressed Save in the agent editor, which is distinct from the memory panel's narrow write,
                 * where the console labels itself and could name any page it came from.
                 *
                 * ⚠️ A DELETION IS TRACED TOO. Whitespace text deletes the file (see ESEngineImpl.
                 * WriteMemory), so this records bytes 0 and sha "" — an emptied memory shows up in the
                 * history as the deletion it was instead of the trail simply stopping.
                 */
                RecordMemoryWrite(agentId, OWNER_EDITOR_ACTOR, newAgentDefinition.Memory);

                newAgentDefinition.Memory = string.Empty;

                // Deliberately allowed while the agent has threads running: a
                // worker holds its own reference to the Agent object it started
                // with, so replacing the definition here cannot disturb a run in
                // flight. Editing the system prompt must not require stopping
                // whatever is currently executing.
                if (!_agents.ContainsKey(agentId))
                    _agents.Add(agentId, newAgentDefinition);
                else
                    _agents[agentId] = newAgentDefinition;

                // Persist, or the change is lost the next time the service
                // restarts and agents.json is re-read.
                SaveAgents();

                return new AgentResponse()
                {
                    Status = new FPC.Status() { Success = true },
                    Info = new AgentInfo()
                    {
                        AgentDefinition = WithMemory(newAgentDefinition),

                        /* ⚠️ THE REPLY CARRIES THE NEW BASE. It is the sha of the memory this save just left
                         * behind, read back OFF DISK rather than digested from what we meant to write, so a
                         * console that stores it and echoes it on its next save can tell "nobody moved it"
                         * from "somebody did". That round trip through the reply is what makes read → edit
                         * → save → edit again work without a second GetAgentMemory call.
                         *
                         * Old clients ignore an unknown field, so setting it costs them nothing.
                         *
                         * ⚠️ The field is `optional`, so assigning it above MARKS IT PRESENT on the reply.
                         * That is wanted here: a reply always claims something about the file, so it should
                         * arrive claiming it — and the console can then echo a present field back verbatim,
                         * including when the memory was emptied (the sha of "no memory").
                         */
                        MemoryBaseSha = AgentMemory.Sha256Hex(ReadMemory(agentId)),
                    }
                };
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to update agent info for agent {request.AgentDefinition.Id}", exc);

                return new AgentResponse()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to update agent info for agent {request.AgentDefinition.Id}: {exc.Message}" }
                    }
                };
            }
        }


        /// <summary>
        ///  Start an agent
        /// </summary>
        public override async Task StartAgent(StartAgentRequest request, IServerStreamWriter<OperationStatusUpdate> responseStream, ServerCallContext context)
        {
            try
            {
                string operationId = Guid.NewGuid().ToString();

                // A thread to continue keeps its id: the session id IS the
                // operation id, so a client that names a stored thread reuses it
                // and the log, the conversation and the handle all stay one thing.
                bool continuing = request != null && !string.IsNullOrWhiteSpace(request.Threadid);

                if (continuing)
                {
                    operationId = request.Threadid.Trim();

                    // Validated before it is ever used to build a path.
                    if (!SessionStore.IsValidId(operationId))
                    {
                        await responseStream.WriteAsync(new OperationStatusUpdate()
                        {
                            Status = new FPC.Status()
                            {
                                Success = false,
                                Messages = { $"Not a valid thread id [{operationId}]" }
                            },
                            Progress = new OperationProgress()
                            {
                                Info = new OperationInfo() { Agentid = request.Agentid, Operationid = operationId, Starttime = Proto.Utilities.Now() },
                                Agentcontext = $"Not a valid thread id [{operationId}]",
                                Agentmsg = "",
                                State = "Error",
                                Timestamp = Proto.Utilities.Now()
                            }
                        });

                        return;
                    }
                }

                OperationInfo info = new OperationInfo()
                {
                    Agentid = request.Agentid,
                    Operationid = operationId,
                    Starttime = Proto.Utilities.Now(),
                    Originalprompt = request.Prompt
                };

                // There is no agent with the specified id
                if (!_agents.ContainsKey(request.Agentid))
                {
                    await responseStream.WriteAsync(new OperationStatusUpdate()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"No agent found with id {request.Agentid}" }
                        },
                        Progress = new OperationProgress()
                        {
                            Info = info,
                            Agentcontext = $"No agent found with id {request.Agentid}",
                            Agentmsg = "",
                            State = "Error",
                            Timestamp = Proto.Utilities.Now()
                        }
                    });

                    return;
                }

                // Multiple threads may run at once, including several for the
                // same agent: every run gets its own session and the caller holds
                // a handle on it by operation id. The guard is a global ceiling,
                // so a routine fan-out cannot start unbounded work.
                int running = 0;
                lock (_agentWorkerThreads)
                    running = _agentWorkerThreads.Count;

                int maxConcurrent = MaxConcurrentOperations();

                if (running >= maxConcurrent)
                {
                    await responseStream.WriteAsync(new OperationStatusUpdate()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"Engine is at its limit of {maxConcurrent} concurrent operations" }
                        },
                        Progress = new OperationProgress()
                        {
                            Info = info,
                            Agentcontext = $"Engine is at its limit of {maxConcurrent} concurrent operations",
                            Agentmsg = "",
                            State = "Blocked",
                            Timestamp = Proto.Utilities.Now()
                        }
                    });

                    return;
                }

                Agent agent = _agents[request.Agentid];

                // Record the thread from the moment it starts, so a session is
                // still readable after every client watching it has gone. A
                // continuing prompt appends to the stored thread instead, and
                // brings its conversation back so the model resumes where it was.
                ChatHistory resumeHistory = null;

                if (_sessions != null)
                {
                    if (continuing)
                    {
                        Session resumed = _sessions.Resume(operationId, request.Prompt);

                        if (resumed == null)
                        {
                            // Either there is no such thread, or it is already
                            // running. Both are refusals, and both need saying.
                            await responseStream.WriteAsync(new OperationStatusUpdate()
                            {
                                Status = new FPC.Status()
                                {
                                    Success = false,
                                    Messages = { $"No stored thread with id {operationId}, or it is already running" }
                                },
                                Progress = new OperationProgress()
                                {
                                    Info = info,
                                    Agentcontext = $"No stored thread with id {operationId}, or it is already running",
                                    Agentmsg = "",
                                    State = "Error",
                                    Timestamp = Proto.Utilities.Now()
                                }
                            });

                            return;
                        }

                        resumeHistory = new ChatHistory();
                        resumeHistory.Messages.AddRange(resumed.Conversation);

                        // ⚠️ A stored conversation is not always a SENDABLE one: a run that ended on the
                        // `finish` terminator has an assistant message whose call was deliberately never
                        // answered, and the provider refuses to be handed that ("An assistant message with
                        // 'tool_calls' must be followed by tool messages responding to each 'tool_call_id'").
                        // Repair it here — at the seam where a record becomes a request — so threads written
                        // before this rule existed are continuable too. See SessionReplay.
                        SessionReplay.Report repaired = SessionReplay.Normalize(resumeHistory);

                        if (repaired.Changed)
                            Logging.Info($"Session [{operationId}] replayed with the history repaired: {repaired}");
                    }
                    else
                    {
                        _sessions.Start(operationId, agent.Id, agent.Name, request.Prompt, request.Tags);
                    }
                }

                AgentWorkerThread worker = new AgentWorkerThread(
                    agent,
                    info,
                    responseStream,
                    FinishOperation,
                    (eventState, eventContext, eventMessage, eventSuccess, eventStep, eventKind, eventToolName,
                     promptTokens, cachedTokens) =>
                    {
                        if (_sessions != null)
                            _sessions.Record(operationId, eventState, eventContext, eventMessage, eventSuccess, eventStep,
                                             eventKind, eventToolName, promptTokens, cachedTokens);
                    },
                    resumeHistory,
                    (conversation) =>
                    {
                        if (_sessions != null)
                            _sessions.SaveConversation(operationId, conversation);
                    });

                // Tracked by OPERATION id, which is also the session id.
                lock (_agentWorkerThreads)
                    _agentWorkerThreads.Add(operationId, worker);

                if (!worker.Start())
                {
                    lock (_agentWorkerThreads)
                        _agentWorkerThreads.Remove(operationId);

                    if (_sessions != null)
                        _sessions.Complete(operationId, SessionStore.STATE_FAILED,
                            $"Failed to start agent worker thread for operation {operationId}");

                    await responseStream.WriteAsync(new OperationStatusUpdate()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"Failed to start agent worker thread for operation {operationId}" }
                        },
                        Progress = new OperationProgress()
                        {
                            Info = info,
                            Agentcontext = $"Failed to start agent worker thread for operation {operationId}",
                            Agentmsg = "",
                            State = "Error",
                            Timestamp = Proto.Utilities.Now()
                        }
                    });

                    return;
                }

                // The run belongs to the engine, not to this connection. A client
                // that navigates away must not kill the thread — it stays readable
                // from any other client, and an event-triggered routine will have no
                // client at all. A thread ends when it finishes or when someone
                // stops it; FinishOperation closes its session either way.
                //
                // Keep this handler alive for the whole run so progress streams out.
                // Returning here completes the server side of the stream, which is
                // why no progress update ever reached a client: the run started, but
                // the channel it had to report on was already shut.
                try
                {
                    await worker.Work;
                }
                catch (Exception exc)
                {
                    Logging.Warn($"Progress stream for operation {operationId} ended early", exc);
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to start agent {request.Agentid}", exc);

                OperationStatusUpdate message = new OperationStatusUpdate()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to start agent {request.Agentid}: {exc.Message}" }
                    },
                    Progress = new OperationProgress()
                    {
                        Info = new OperationInfo()
                        {
                            Agentid = request.Agentid,
                            Operationid = "",
                            Starttime = Proto.Utilities.Now(),
                        },
                        Agentcontext = $"Failed to start agent {request.Agentid}: {exc.Message}",
                        Agentmsg = "",
                        State = "Error",
                        Timestamp = Proto.Utilities.Now()
                    }
                };

                await responseStream.WriteAsync(message);

            }
        }

        /// <summary>
        /// Get operation status
        /// </summary>
        public override async Task<StatusReply> OperationStatus(StatusRequest request, ServerCallContext context)
        {
            try
            {
                bool operationRunning = false;
                lock (_agentWorkerThreads)
                    operationRunning = _agentWorkerThreads.ContainsKey(request.Operationid);

                if (operationRunning)
                {
                    return new StatusReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = true,
                            Messages = { $"Operation {request.Operationid} is running" }
                        }
                    };
                }
                else
                {
                    return new StatusReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = true,
                            Messages = { $"Operation {request.Operationid} is not running" }
                        }
                    };
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to get operation status for operation {request.Operationid}", exc);
                return new StatusReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to get operation status for operation {request.Operationid}: {exc.Message}" }
                    }
                };
            }
        }

        /// <summary>
        /// Stop operation
        /// </summary>
        public override async Task<StopOperationReply> StopOperation(StopOperationRequest request, ServerCallContext context)
        {
            try
            {
                lock (_agentWorkerThreads)
                {
                    if (_agentWorkerThreads.ContainsKey(request.Operationid))
                    {
                        _agentWorkerThreads[request.Operationid].Stop();
                        _agentWorkerThreads.Remove(request.Operationid);

                        // The session records that a person stopped this thread,
                        // not that it failed.
                        if (_sessions != null)
                            _sessions.MarkStopped(request.Operationid);

                        return new StopOperationReply()
                        {
                            Status = new FPC.Status()
                            {
                                Success = true,
                                Messages = { $"Operation {request.Operationid} stopped successfully" }
                            }
                        };
                    }
                    else
                    {
                        return new StopOperationReply()
                        {
                            Status = new FPC.Status()
                            {
                                Success = false,
                                Messages = { $"No running operation found with id {request.Operationid}" }
                            }
                        };
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to stop operation {request.Operationid}", exc);
                return new StopOperationReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to stop operation {request.Operationid}: {exc.Message}" }
                    }
                };
            }
        }

        #region Configuration
        /// <summary>
        /// Remove a finished operation from the running set. Called by the worker
        /// on completion, so a completed run stops blocking its agent.
        /// </summary>
        private void UnregisterOperation(AgentWorkerThread worker)
        {
            if (worker == null || worker.Info == null)
                return;

            lock (_agentWorkerThreads)
            {
                AgentWorkerThread tracked;

                if (_agentWorkerThreads.TryGetValue(worker.Info.Operationid, out tracked) && ReferenceEquals(tracked, worker))
                    _agentWorkerThreads.Remove(worker.Info.Operationid);
            }
        }

        /// <summary>
        /// Called by the worker when a run ends, whoever else may or may not still
        /// be listening.
        ///
        /// Closing the session here rather than in the RPC handler is what makes a
        /// thread independent of its client: if the log were finalized by the
        /// StartAgent call, a client that went away (or a routine that never had
        /// one) would leave a session stuck at Running forever.
        /// </summary>
        private void FinishOperation(AgentWorkerThread worker)
        {
            UnregisterOperation(worker);

            if (worker == null || worker.Info == null || _sessions == null)
                return;

            _sessions.Complete(worker.Info.Operationid, FinalSessionState(worker.State, worker.Cap), worker.FinalMessage, worker.Cap);
        }

        private bool LoadConfig()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                string fullPath = Path.Combine(fs.LocalAppData, CONFIG_FILE_NAME);
                if (!File.Exists(fullPath))
                {
                    Logging.Info($"No configuration file found at {fullPath}, saving default configuration");

                    SaveDefaultConfig();

                    return true;
                }

                Configuration cfg = Configuration.Parser.ParseJson(File.ReadAllText(fullPath));

                foreach (var pair in cfg.Pairs)
                {
                    if (!_configuration.ContainsKey(pair.Key))
                        _configuration.Add(pair.Key, pair.Value);
                    else
                        _configuration[pair.Key] = pair.Value;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to load configuration", exc);

                return false;
            }

            return true;
        }

        /// <summary>
        /// Save default config file
        /// </summary>
        private void SaveDefaultConfig()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();
                string fullPath = Path.Combine(fs.LocalAppData, CONFIG_FILE_NAME);

                Configuration defaultConfig = new Configuration();

                defaultConfig.Pairs.Add(
                    new ConfigPair()
                    {
                        Key = "exampleKey",
                        Value = "exampleValue"
                    });

                File.WriteAllText(fullPath, defaultConfig.ToString());
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to save default configuration", exc);
            }
        }
        #endregion

        #region Agents List
        /// <summary>
        ///  Load agents from file
        /// </summary>
        private bool LoadAgents()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();
                string fullPath = Path.Combine(fs.LocalAppData, "agents.json");

                // No file found, save default agents
                if (!File.Exists(fullPath))
                {
                    Logging.Info($"No agents file found at {fullPath}, saving default agents");

                    // Save default agents to file
                    SaveDefaultAgents();
                }

                // Parse
                AgentList agentsList = AgentList.Parser.ParseJson(File.ReadAllText(fullPath));

                // Add to dictionary, no duplicates
                foreach (var agent in agentsList.Agents)
                {
                    if (!_agents.ContainsKey(agent.Id))
                        _agents.Add(agent.Id, agent);
                    else
                        _agents[agent.Id] = agent;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to load agents", exc);

                return false;
            }

            return true;
        }

        /// <summary>
        /// Save default agents to the agents.json file in the local app data folder
        /// </summary>
        private void SaveDefaultAgents()
        {
            try
            {
                // File system
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                string fullPath = Path.Combine(fs.LocalAppData, AGENTS_LIST_FILE);
                AgentList defaultAgents = new AgentList();

                // Default Agent for the list
                List<string> allTools = new List<string>();
                foreach (var tool in _tools)
                    allTools.Add(tool.Key);

                // Default agent with all tools and a default system prompt
                Agent defaultAgent = new Agent()
                {
                    SystemPrompt = new Prompt()
                    {
                        Id = "defaultSysPrompt",
                        Tag = "Assistant",
                        Text = "You are a helpful assistant."
                    },
                    Description = "Default agent for the engine",
                    Id = "defaultAgent",
                    LlmProxy =
                    {
                        new LLMProxyConnection()
                        {
                            Id = "defaultLLMProxy",
                            Url = "http://127.0.0.1:11434",
                            Model = "defaultModel",
                            Tag = "defaults"
                        }
                    },
                    Name = "Default Agent",
                    ToolIds = { allTools }
                };

                // Add to list
                defaultAgents.Agents.Add(defaultAgent);

                // Write to file
                File.WriteAllText(fullPath, defaultAgents.ToString());
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to save default agents", exc);
            }
        }
        #endregion

        #region Tools List
        /// <summary>
        /// Load tool list
        /// </summary>
        private bool LoadTools()
        {
            try
            {
                IFileSystem fileSystem = ClassRegistry.GetStaticInstance<IFileSystem>();

                string toolsFolder = Path.Combine(fileSystem.LocalAppData, TOOLS_LIST_FILE);

                if (!File.Exists(toolsFolder))
                {
                    Logging.Info($"No tools file found at {toolsFolder}, saving default tools");

                    SaveDefaultTools();
                }

                ToolList toolList = ToolList.Parser.ParseJson(File.ReadAllText(toolsFolder));

                // The parsed list was previously discarded, so _tools stayed empty
                // and the default agent was written with no tool ids at all.
                foreach (var tool in toolList.Tools)
                {
                    if (string.IsNullOrEmpty(tool.Id))
                        continue;

                    if (!_tools.ContainsKey(tool.Id))
                        _tools.Add(tool.Id, tool);
                    else
                        _tools[tool.Id] = tool;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to load tools", exc);
                return false;
            }
            return true;
        }

        /// <summary>
        /// Save default tools
        /// </summary>
        private void SaveDefaultTools()
        {
            try
            {
                // File system
                IFileSystem fileSystem = ClassRegistry.GetStaticInstance<IFileSystem>();

                // Tools file
                string toolsFile = Path.Combine(fileSystem.LocalAppData, TOOLS_LIST_FILE);

                // Default tools list
                ToolList defaultTools = new ToolList();

                // Add repeater tool
                defaultTools.Tools.Add(new Tool()
                {
                    Id = "repeater",
                    Name = "Repeater Tool",
                    Inputs = new Configuration()
                    {
                        Pairs =
                        {
                            new ConfigPair() { Key = "input", Value = "string" }
                        }
                    },
                    Description = "Echo your input",
                });

                // Write to file
                File.WriteAllText(toolsFile, defaultTools.ToString());
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to save default tools", exc);
            }
        }
        #endregion

        #endregion
    }
}
