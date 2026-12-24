using ES.Proto.Engine;
using ES.Proto.Routine;
using ES.Routine.Interfaces;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.IO;
using Fe.Proto.Clients;
using Fe.Proto.Config;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using EPR = ES.Proto.Routine;

namespace ES.Routine.Manager
{
    public partial class ESRoutineImpl : ES.Proto.Routine.esroutine.esroutineBase
    {
        #region Constants
        const string ROUTINE_FILE_NAME = "routines.dat";
        public const int MAX_MESSAGE_LENGTH = 100 * 1024 * 1024; // 100 MB
        #endregion

        #region Members
        Dictionary<string, EPR.Routine> _routines = new Dictionary<string, EPR.Routine>();
        #endregion

        #region Properties

        #endregion

        #region Constructor
        public ESRoutineImpl()
        {
            if (!OpenRoutines())
                throw new Exception("Failed to open routines");

            // Before the scheduler: the scheduler's loop is what picks up queued
            // runs, so the store has to exist first.
            InitializeRuns();

            if (!InitializeScheduler())
                throw new Exception("Failed to start routine scheduler");
        }
        #endregion

        #region Methods

        #region Private
        private bool OpenRoutines()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                if (fs == null)
                {
                    Logging.Warn($"Open routines failed, file system is null");
                    return false;
                }

                string routinesFilePath = Path.Combine(fs.LocalAppData, ROUTINE_FILE_NAME);
                if (!Files.TryReadFile(routinesFilePath, out string fileContent, false))
                {
                    Logging.Warn($"Open routines failed, no file found at {routinesFilePath}");

                    SaveRoutines(); // Save an empty routine file for next time

                    return true;
                }

                if (string.IsNullOrEmpty(fileContent))
                {
                    Logging.Info($"No routines to load");

                    return true;
                }

                RoutineList routineList = RoutineList.Parser.ParseJson(fileContent);
                foreach (var routine in routineList.Routines)
                {
                    if (string.IsNullOrEmpty(routine.Routineid))
                    {
                        Logging.Warn($"Open routines warning, found routine with null or empty id, skipping");
                        continue;
                    }
                    if (_routines.ContainsKey(routine.Routineid))
                    {
                        Logging.Warn($"Open routines warning, found duplicate routine id {routine.Routineid}, skipping");
                        continue;
                    }
                    _routines.Add(routine.Routineid, routine);
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Open routines failed", exc);

                return false;
            }

            return true;
        }

        private bool SaveRoutines()
        {
            try
            {
                RoutineList routineList = new RoutineList();

                foreach (var kvp in _routines)
                    routineList.Routines.Add(kvp.Value);
                
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                if (fs == null)
                {
                    Logging.Warn($"Save routines failed, file system is null");
                    return false;
                }

                string localAppData = fs.LocalAppData;
                if (string.IsNullOrEmpty(localAppData))
                {
                    Logging.Warn($"Save routines failed, local app data path is null or empty");

                    return false;
                }

                string routinesFilePath = Path.Combine(localAppData, ROUTINE_FILE_NAME);
                if (!Files.TrySaveToFile(routinesFilePath, routineList.ToString()))
                {
                    Logging.Warn($"Save routines failed");

                    return false;
                }
            }
            catch (Exception exc)
            {
                Console.WriteLine($"Save routines failed", exc);
                return false;
            }
            return true;
        }
        #endregion

        /// <summary>
        /// Initialize a routine using 
        ///  a routine definition provided
        ///  by the client.
        /// </summary>
        public override async Task<CreateRoutineReply> CreateRoutine(CreateRoutineRequest request, ServerCallContext context)
        {
            try
            {
                if (request == null || request.Routine == null)
                {
                    Logging.Error($"Create routine failed, invalid request");
                    return new CreateRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Create routine failed, invalid request" } },
                        Routineid = ""
                    };
                }

                string routineId = request.Routine.Routineid;
                if (string.IsNullOrEmpty(routineId))
                {
                    Logging.Error($"Create routine failed, routine id is null or empty");
                    return new CreateRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Create routine failed, routine id is null or empty" } },
                        Routineid = ""
                    };
                }

                if (_routines.ContainsKey(routineId))
                {
                    Logging.Error($"Create routine failed, routine with id {routineId} already exists");
                    return new CreateRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Create routine failed, routine with id {routineId} already exists" } },
                        Routineid = ""
                    };
                }

                // ⚠️ Refuse only what cannot work; a warning saves. The console shows both, and the operator
                // decides — an operator refused for something legitimate learns to route around the check.
                RoutineValidation.Report report = ValidateRoutine(request.Routine);

                if (!report.CanSave)
                {
                    Logging.Warn($"Create routine refused for {routineId}: {string.Join(" ", report.Errors)}");

                    return new CreateRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { report.Errors } },
                        Routineid = "",
                        Warnings = { report.Warnings }
                    };
                }

                _routines.Add(routineId, request.Routine);

                if (!SaveRoutines())
                {
                    Logging.Error($"Create routine failed, failed to save routines");
                    return new CreateRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Create routine failed, failed to save routines" } },
                        Routineid = ""
                    };
                }

                return new CreateRoutineReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = true, Messages = { $"Create routine succeeded" } },
                    Routineid = routineId,
                    Warnings = { report.Warnings }
                };

            }
            catch (Exception exc)
            {
                Logging.Error($"Create routine failed", exc);

                return new CreateRoutineReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Create routine failed: {exc.Message}" } },
                    Routineid = ""
                };
            }
        }

        public override async Task<DeleteRoutineReply> DeleteRoutine(DeleteRoutineRequest request, ServerCallContext context)
        {
            try
            {
                if (request == null || string.IsNullOrEmpty(request.Routineid))
                {
                    Logging.Error($"Delete routine failed, invalid request");
                    return new DeleteRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Delete routine failed, invalid request" } }
                    };
                }

                string routineId = request.Routineid;

                if (!_routines.ContainsKey(routineId))
                {
                    Logging.Error($"Delete routine failed, routine with id {routineId} does not exist");
                    return new DeleteRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Delete routine failed, routine with id {routineId} does not exist" } }
                    };
                }

                // ⚠️ A ROUTINE WITH A RUN IN FLIGHT IS REFUSED, not deleted underneath it. The running run holds
                // the routine's steps; deleting the definition leaves it executing a routine nothing can look up,
                // and the operator has no page left on which to see it finish or cancel it.
                List<EPR.RoutineRun> inFlight = _runs == null
                    ? new List<EPR.RoutineRun>()
                    : _runs.List(routineId, 500).Where(r => RunStore.IsInFlight(r)).ToList();

                if (inFlight.Count > 0)
                {
                    Logging.Warn($"Delete of routine [{routineId}] refused: {inFlight.Count} run(s) in flight");

                    return new DeleteRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status()
                        {
                            Success = false,
                            Messages =
                            {
                                $"Routine [{routineId}] has {inFlight.Count} run(s) in flight ({string.Join(", ", inFlight.Select(r => r.State))}) "
                                + "— cancel them first, or the work would continue with no routine to point at"
                            }
                        }
                    };
                }

                _routines.Remove(routineId);
                
                if (_lastRunTimes.ContainsKey(routineId))
                    _lastRunTimes.Remove(routineId);

                if (!SaveRoutines())
                {
                    Logging.Error($"Delete routine failed, failed to save routines");
                    return new DeleteRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Delete routine failed, failed to save routines" } }
                    };
                }

                return new DeleteRoutineReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = true, Messages = { $"Delete routine succeeded" } }
                };
            }
            catch (Exception exc)
            {
                Logging.Error($"Delete routine failed", exc);
                return new DeleteRoutineReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Delete routine failed: {exc.Message}" } }
                };
            }
        }

        public override async Task<GetRoutineReply> GetRoutine(GetRoutineRequest request, ServerCallContext context)
        {
            try
            {
                if (request == null || string.IsNullOrEmpty(request.Routineid))
                {
                    Logging.Error($"Get routine failed, invalid request");
                    return new GetRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Get routine failed, invalid request" } },
                        Routine = null
                    };
                }

                string routineId = request.Routineid;

                if (!_routines.ContainsKey(routineId))
                {
                    Logging.Error($"Get routine failed, routine with id {routineId} does not exist");
                    return new GetRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Get routine failed, routine with id {routineId} does not exist" } },
                        Routine = null
                    };
                }

                return new GetRoutineReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = true, Messages = { $"Get routine succeeded" } },
                    Routine = _routines[routineId]
                };
            }
            catch (Exception exc)
            {
                Logging.Error($"Get routine failed", exc);

                return new GetRoutineReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Get routine failed: {exc.Message}" } },
                    Routine = null
                };
            }
        }

        public override async Task<RoutineIdListReply> GetRoutineIds(RoutineIdListRequest request, ServerCallContext context)
        {
            try
            {
                RoutineIdListReply reply = new RoutineIdListReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = true, Messages = { $"Get routine ids succeeded" } },
                    Routineids = { _routines.Keys }
                };

                return reply;
            }
            catch (Exception exc)
            {
                Logging.Error($"Get routine ids failed", exc);

                return new RoutineIdListReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Get routine ids failed: {exc.Message}" } },
                    Routineids = { }
                };
            }
        }

        public override async Task<GetConfigReply> GetConfig(GetConfigRequest request, ServerCallContext context)
        {
            try
            {
                // There is no config for now
                return new GetConfigReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = true, Messages = { $"Get config succeeded" } },
                    Configuration = new Fe.Proto.Config.Configuration()
                };
            }
            catch (Exception exc)
            {
                Logging.Error($"Get config failed", exc);
                return new GetConfigReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Get config failed: {exc.Message}" } },
                    Configuration = null
                };
            }
        }

        public override async Task<SetConfigReply> SetConfig(SetConfigRequest request, ServerCallContext context)
        {
            try
            {
                if (request == null || request.Configuration == null)
                {
                    Logging.Error($"Set config failed, invalid request");
                    return new SetConfigReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Set config failed, invalid request" } }
                    };
                }

                foreach (ConfigPair pair in request.Configuration.Pairs)
                {
                    Logging.Info($"Set config pair: {pair.Key} = {pair.Value}");

                    // Do nothing for now
                }

                return new SetConfigReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = true, Messages = { $"Set config succeeded" } }
                };
            }
            catch (Exception exc)
            {
                Logging.Error($"Set config failed", exc);
                return new SetConfigReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Set config failed: {exc.Message}" } }
                };
            }
        }

        public override async Task<PingReply> Ping(PingRequest request, ServerCallContext context)
        {
            try
            {
                return new PingReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = true, Messages = { $"Ping succeeded" } }
                };
            }
            catch (Exception exc)
            {
                Logging.Error($"Ping failed", exc);

                return new PingReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Ping failed: {exc.Message}" } },
                    Version = Assembly.GetExecutingAssembly().GetName().Version.ToString()
                };
            }
        }

        public override async Task<EnableRoutineReply> EnableRoutine(EnableRoutineRequest request, ServerCallContext context)
        {
            try
            {
                if (request == null || string.IsNullOrEmpty(request.Routineid))
                {
                    Logging.Error($"Enable routine failed, invalid request");
                    return new EnableRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Enable routine failed, invalid request" } }
                    };
                }

                string routineId = request.Routineid;

                if (!_routines.ContainsKey(routineId))
                {
                    Logging.Error($"Enable routine failed, routine with id {routineId} does not exist");
                    return new EnableRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Enable routine failed, routine with id {routineId} does not exist" } }
                    };
                }

                _routines[routineId].Enabled = true;

                // ⚠️ Enabling is what promotes a draft: from here the routine is live, and an authoring key may
                // no longer touch it (the HTTP surface decides that by this field). Cleared here, in the same
                // write, so "enabled but still marked draft" is not a state that can exist.
                _routines[routineId].Draft = false;

                if (!SaveRoutines())
                {
                    Logging.Error($"Enable routine succeeded in memory but failed to save for routine {routineId}");
                }

                return new EnableRoutineReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = true, Messages = { $"Enable routine succeeded" } }
                };
            }
            catch (Exception exc)
            {
                Logging.Error($"Enable routine failed", exc);

                return new EnableRoutineReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Enable routine failed: {exc.Message}" } }
                };
            }
        }

        public override async Task<DisableRoutineReply> DisableRoutine(DisableRoutineRequest request, ServerCallContext context)
        {
            try
            {
                if (request == null || string.IsNullOrEmpty(request.Routineid))
                {
                    Logging.Error($"Disable routine failed, invalid request");
                    return new DisableRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Disable routine failed, invalid request" } }
                    };
                }

                string routineId = request.Routineid;

                if (!_routines.ContainsKey(routineId))
                {
                    Logging.Error($"Disable routine failed, routine with id {routineId} does not exist");
                    return new DisableRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Disable routine failed, routine with id {routineId} does not exist" } }
                    };
                }

                _routines[routineId].Enabled = false;

                if (!SaveRoutines())
                {
                    Logging.Error($"Disable routine succeeded in memory but failed to save for routine {routineId}");
                }

                return new DisableRoutineReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = true, Messages = { $"Disable routine succeeded" } }
                };
            }
            catch (Exception exc)
            {
                Logging.Error($"Disable routine failed", exc);

                return new DisableRoutineReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Disable routine failed: {exc.Message}" } }
                };
            }
        }

        public override async Task<UpdateRoutineReply> UpdateRoutine(UpdateRoutineRequest request, ServerCallContext context)
        {
            try
            {
                if (request == null || request.Routine == null)
                {
                    Logging.Error($"Update routine failed, invalid request");
                    return new UpdateRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Update routine failed, invalid request" } }
                    };
                }

                string routineId = request.Routine.Routineid;
                if (!_routines.ContainsKey(routineId))
                {
                    Logging.Error($"Update routine failed, routine with id {routineId} does not exist");
                    return new UpdateRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Update routine failed, routine with id {routineId} does not exist" } }
                    };
                }

                RoutineValidation.Report report = ValidateRoutine(request.Routine);

                if (!report.CanSave)
                {
                    Logging.Warn($"Update routine refused for {routineId}: {string.Join(" ", report.Errors)}");

                    return new UpdateRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { report.Errors } },
                        Warnings = { report.Warnings }
                    };
                }

                // ⚠️ THE GROUP IS CARRIED FORWARD HERE TOO, because this verb is the manager's OWN door and a
                // caller can come through it without ever meeting RoutineWriter. A client built before the field
                // existed sends an empty `group` — and storing that payload verbatim would un-file a routine
                // nobody decided to move, which is the exact loss the spec path's carry-forward exists to stop.
                // Moving a routine out of its group is SetRoutineGroup, not the absence of a value.
                RoutineWriter.CarryGroupForward(_routines[routineId], request.Routine);

                _routines[routineId] = request.Routine;

                if (!SaveRoutines())
                {
                    Logging.Error($"Update routine failed, failed to save routines");

                    return new UpdateRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Update routine failed, failed to save routines" } }
                    };
                }

                return new UpdateRoutineReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = true, Messages = { $"Update routine succeeded" } },
                    Warnings = { report.Warnings }
                };
            }
            catch (Exception exc)
            {
                Logging.Error($"Update routine failed", exc);
                return new UpdateRoutineReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Update routine failed: {exc.Message}" } }
                };
            }
        }

        /// <summary>
        /// The rules, with everything the manager can resolve. One place, so the console, the HTTP trigger and
        /// a script all get the same answer — a rule enforced in one client is not a rule.
        /// </summary>
        private RoutineValidation.Report ValidateRoutine(EPR.Routine routine) =>
            RoutineValidation.Validate(routine, ClassRegistry.GetAllInstances<IRoutineTaskHandler>(), BuildValues());

        /// <summary>
        /// Compile a SPEC, and optionally save it as a draft.
        ///
        /// Why this verb exists: the console is not going to hold a second copy of the spec language. The
        /// `routine-authoring` skill drives the same `RoutineCompiler` over HTTP, and the page drives it here,
        /// so "the same intent from both clients yields identical JSON" is a property of the code rather than
        /// something to keep true by hand.
        ///
        /// ⚠️ A save is ALWAYS a draft. Enable is a separate, owner-only act — see RoutineWriter, which is the
        /// only code that writes a routine from a spec, and which this verb calls rather than re-implementing.
        /// </summary>
        public override Task<CompileRoutineReply> CompileRoutine(CompileRoutineRequest request,
                                                                 ServerCallContext context)
        {
            CompileRoutineReply reply = new CompileRoutineReply();
            string author = string.IsNullOrWhiteSpace(request.Author) ? "console" : request.Author.Trim();

            IList<IRoutineTaskHandler> handlers = ClassRegistry.GetAllInstances<IRoutineTaskHandler>();

            RoutineValidation.Values values = new RoutineValidation.Values { Sets = Sets(), Rosters = Rosters() };

            RoutineCompiler.Result compiled = RoutineCompiler.Compile(request.Spec, handlers, values, author);

            reply.Timing = compiled.Timing;
            reply.Warnings.AddRange(compiled.Warnings);

            if (compiled.CanSave)
            {
                RoutineValidation.Report report = RoutineValidation.Validate(compiled.Routine, handlers, values);

                reply.Errors.AddRange(report.Errors);
                reply.Warnings.AddRange(report.Warnings);

                reply.Routine = compiled.Routine;
            }
            else
            {
                reply.Errors.AddRange(compiled.Errors);
            }

            if (request.Save && reply.Errors.Count == 0)
            {
                // The writer recompiles — deliberately, so the HTTP surface and this verb cannot drift — and
                // it is the only place that decides draft/enabled, carries the run history and calls the
                // manager's own Create/Update.
                RoutineWriter.Reply saved = RoutineWriter.Save(this, request.Spec, false, author, true);

                reply.Saved = saved.Status == 200 || saved.Status == 201;

                if (reply.Saved)
                {
                    reply.Created = saved.Body.TryGetValue("created", out object created) && created is bool isCreated && isCreated;

                    string id = saved.Body.TryGetValue("id", out object savedId) ? savedId as string : null;

                    EPR.Routine stored = string.IsNullOrWhiteSpace(id) ? null : RoutineWriter.Fetch(this, id);

                    if (stored != null)
                        reply.Routine = stored;
                }
                else
                {
                    reply.Errors.Add(saved.Body.TryGetValue("error", out object error)
                        ? error as string
                        : "the manager refused to save it");

                    if (saved.Body.TryGetValue("errors", out object errors) && errors is IEnumerable<string> list)
                        reply.Errors.AddRange(list);
                }
            }

            reply.Status = new Fe.Proto.Clients.Status
            {
                Success = reply.Errors.Count == 0,
                Messages = { reply.Errors.Count == 0
                    ? (request.Save ? "Compiled and saved as a draft." : "Compiled; nothing was written.")
                    : "The spec cannot work as written." }
            };

            return Task.FromResult(reply);
        }

        /// <summary>
        /// The sets and rosters the manager can see — for the HTTP catalogue, so an authoring client is told
        /// exactly what the validator will accept rather than maintaining its own copy of the estate.
        /// </summary>
        public IDictionary<string, IList<string>> Rosters() => BuildValues().Rosters;

        /// <summary>
        /// The permitted values for every Choice parameter, by set name.
        /// </summary>
        public IDictionary<string, IList<string>> Sets() => RoutineValues.All();

        /// <summary>
        /// The sets and rosters the manager can see.
        ///
        /// ⚠️ A roster it CANNOT resolve is left absent, and absence is a warning rather than a refusal: the
        /// manager failing to see part of the estate is not the operator's mistake, and it must not become a
        /// routine that cannot be saved. `agents` is the one that matters most — it is the check Roger asked
        /// for — and it is also the one most likely to be missing, because it needs the engine.
        /// </summary>
        private RoutineValidation.Values BuildValues()
        {
            RoutineValidation.Values values = new RoutineValidation.Values();

            values.Sets = RoutineValues.All();

            // Names only — an address is a credential for a channel.
            values.Rosters["notifyTargets"] = NotifyTargets.Names();

            // By NAME, because that is what `Route To` resolves its default against.
            List<string> routines = new List<string>();

            foreach (EPR.Routine routine in _routines.Values)
            {
                if (!string.IsNullOrWhiteSpace(routine.Routinename))
                    routines.Add(routine.Routinename);
            }

            values.Rosters["routines"] = routines;

            IList<string> agents = TryListAgents();

            if (agents != null)
                values.Rosters["agents"] = agents;

            return values;
        }

        /// <summary>
        /// The engine's agents, or NULL when it cannot be reached.
        ///
        /// ⚠️ Null rather than an empty list: "the engine did not answer" and "there are no agents" are
        /// different facts, and only the second should refuse a value.
        /// </summary>
        private static IList<string> TryListAgents()
        {
            string url = EngineUrl();

            try
            {
                using (GrpcChannel channel = GrpcChannel.ForAddress(url))
                {
                    esengine.esengineClient client = new esengine.esengineClient(channel);

                    AgentListReply reply = client.GetAgentList(new AgentListRequest()
                    {
                        Clientid = new Fe.Proto.Clients.ClientId() { Id = "RoutineManager" },
                        Timestamp = Proto.Utilities.Now()
                    });

                    if (reply == null || reply.Status == null || !reply.Status.Success)
                        return null;

                    return reply.Agentids.ToList();
                }
            }
            catch (Exception exc)
            {
                Logging.Warn($"Could not list the engine's agents from {url}, so agent ids go unverified: {exc.Message}");

                return null;
            }
        }

        /// <summary>
        /// Where the engine is, from the same config the AgentRun handler reads — so the two cannot come to
        /// disagree about which engine the routines talk to.
        /// </summary>
        private static string EngineUrl()
        {
            const string fallback = "http://127.0.0.1:9797";

            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                if (fs == null)
                    return fallback;

                string path = Path.Combine(fs.LocalAppData, "AgentRunHandlerConfig.cfg");

                if (!Files.TryReadFile(path, out string content, false))
                    return fallback;

                Configuration config = Configuration.Parser.ParseJson(content);

                foreach (ConfigPair pair in config.Pairs)
                {
                    if (string.Equals(pair.Key, "EngineURL", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(pair.Value))
                    {
                        return pair.Value.Trim();
                    }
                }
            }
            catch (Exception)
            {
                // The fallback is the engine on this host, which is the normal case.
            }

            return fallback;
        }

        /// <summary>
        /// The wire name of a parameter kind — lowercase, because a client reads it to choose a control
        /// rather than a person reading it for meaning.
        /// </summary>
        private static string KindName(TaskParameterKind kind)
        {
            switch (kind)
            {
                case TaskParameterKind.Choice: return "choice";
                case TaskParameterKind.Reference: return "reference";
                case TaskParameterKind.Keys: return "keys";
                case TaskParameterKind.Number: return "number";
                case TaskParameterKind.Duration: return "duration";
                case TaskParameterKind.DateTime: return "datetime";
                case TaskParameterKind.Toggle: return "toggle";
                default: return "text";
            }
        }

        IList<TaskHandlerInfo> _cachedInfo = new List<TaskHandlerInfo>();
        public override async Task<TaskHandlerInfoReply> GetTaskHandlers(TaskHandlerInfoRequest request, ServerCallContext context)
        {
            try
            {
                if (_cachedInfo.Count == 0)
                {
                    IList<IRoutineTaskHandler> handlers = ClassRegistry.GetAllInstances<IRoutineTaskHandler>();

                    foreach (IRoutineTaskHandler handler in handlers)
                    {
                        Logging.Info($"Found task handler: {handler.TaskCommandId}");

                        // Info for this task handler
                        TaskHandlerInfo handlerInfo = new TaskHandlerInfo()
                        {
                            Name = nameof(handler),
                            Id = handler.TaskCommandId,
                            Availablemethods = { handler.AvailableCliArgs },
                        };

                        // Every parameter, with what it expects. This is the source of truth, and the three
                        // name lists below it are DERIVED from it so a client that only knows names keeps
                        // working — one declaration, two renderings.
                        //
                        // ⚠️ A bare name was never enough: it could not say whether a value is free text or
                        // one of four permitted words, so the console drew a text box for everything and a
                        // typo (`AgentId=frontdesk`) saved cleanly and failed at 07:00 the next morning.
                        foreach (var kvp in handler.ParametersForCliArg)
                        {
                            // Arglist is a message field, so it is null until assigned — the old code built
                            // the list and then dereferenced a null Arglist, throwing and killing the reply.
                            CLICommandArgsList mandatoryargs = new CLICommandArgsList() { Cliarg = kvp.Key, Arglist = new ArgList() };
                            CLICommandArgsList optional = new CLICommandArgsList() { Cliarg = kvp.Key, Arglist = new ArgList() };
                            CLICommandArgsList output = new CLICommandArgsList() { Cliarg = kvp.Key, Arglist = new ArgList() };

                            foreach (TaskParameter parameter in kvp.Value)
                            {
                                if (parameter == null || string.IsNullOrWhiteSpace(parameter.Name))
                                    continue;

                                handlerInfo.Parameters.Add(new TaskParameterInfo()
                                {
                                    Name = parameter.Name,
                                    Method = kvp.Key,
                                    Direction = parameter.Direction == TaskParameterDirection.Out ? "out" : "in",
                                    Required = parameter.Required,
                                    Kind = KindName(parameter.Kind),
                                    Source = parameter.Source ?? string.Empty,
                                    Description = parameter.Description ?? string.Empty,
                                    Example = parameter.Example ?? string.Empty
                                });

                                if (parameter.Direction == TaskParameterDirection.Out)
                                    output.Arglist.Args.Add(parameter.Name);
                                else if (parameter.Required)
                                    mandatoryargs.Arglist.Args.Add(parameter.Name);
                                else
                                    optional.Arglist.Args.Add(parameter.Name);
                            }

                            // Only the lists that carry something, so a client rendering these still sees the
                            // shape it saw before (a method with no outputs has no outputs row).
                            if (mandatoryargs.Arglist.Args.Count > 0) handlerInfo.Argsforclicommand.Add(mandatoryargs);
                            if (optional.Arglist.Args.Count > 0) handlerInfo.Optionalargsforclicommand.Add(optional);
                            if (output.Arglist.Args.Count > 0) handlerInfo.Outputsforclicommand.Add(output);
                        }

                        // Cache the info for next time
                        _cachedInfo.Add(handlerInfo);
                    }
                }

                return new TaskHandlerInfoReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = true, Messages = { $"Get task handlers succeeded" } },
                    Taskhandlers = { _cachedInfo }
                };
            }
            catch (Exception exc)
            {
                Logging.Error($"Get task handlers failed", exc);
                return new TaskHandlerInfoReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Get task handlers failed: {exc.Message}" } },
                    Taskhandlers = { }
                };
            }
        }

        /// <summary>
        /// The permitted values for every Choice parameter, by set name.
        ///
        /// Read live from RoutineValues.cfg on every call rather than cached at startup: the point of putting
        /// the sets in a file is that the owner can change them and see the change, and a cache would turn
        /// "no redeploy" into "no redeploy, plus a restart you were not told about".
        /// </summary>
        public override Task<ParameterOptionsReply> GetTaskParameterOptions(ParameterOptionsRequest request, ServerCallContext context)
        {
            try
            {
                ParameterOptionsReply reply = new ParameterOptionsReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = true, Messages = { "Parameter options succeeded" } }
                };

                foreach (KeyValuePair<string, IList<string>> set in RoutineValues.All())
                {
                    ParameterOptionSet optionSet = new ParameterOptionSet() { Name = set.Key };

                    foreach (string value in set.Value)
                        optionSet.Values.Add(value);

                    reply.Sets.Add(optionSet);
                }

                // The roster the console cannot resolve for itself: it does not read NotifyConfig.cfg, and
                // making it read a second service's file would put the transport knowledge in two places. To
                // the editor a named set of options is a named set of options — where it came from is not its
                // business.
                ParameterOptionSet targets = new ParameterOptionSet() { Name = "notifyTargets" };

                foreach (string name in NotifyTargets.Names())
                    targets.Values.Add(name);

                reply.Sets.Add(targets);

                return Task.FromResult(reply);
            }
            catch (Exception exc)
            {
                Logging.Error("Get task parameter options failed", exc);

                return Task.FromResult(new ParameterOptionsReply()
                {
                    Status = new Fe.Proto.Clients.Status()
                    {
                        Success = false,
                        Messages = { $"Get task parameter options failed: {exc.Message}" }
                    }
                });
            }
        }
        #endregion

        #region Routine groups

        /// <summary>
        /// The group names this manager knows, from its own RoutineGroups.cfg.
        ///
        /// ⚠️ THE MANAGER ANSWERS THIS, not each console. A console that kept its own list would offer a name
        /// the manager has never seen, and the two drift the first time a routine is filed from the other
        /// side — the same rule GetTaskParameterOptions already follows for parameter choices.
        /// </summary>
        public override Task<GetRoutineGroupsReply> GetRoutineGroups(GetRoutineGroupsRequest request,
                                                                     ServerCallContext context)
        {
            try
            {
                GetRoutineGroupsReply reply = new GetRoutineGroupsReply();

                reply.Status = new Fe.Proto.Clients.Status()
                {
                    Success = true,
                    Messages = { $"Get routine groups succeeded" }
                };

                foreach (string name in RoutineGroups.All())
                    reply.Groups.Add(name);

                return Task.FromResult(reply);
            }
            catch (Exception exc)
            {
                Logging.Error("Get routine groups failed", exc);

                return Task.FromResult(new GetRoutineGroupsReply()
                {
                    Status = new Fe.Proto.Clients.Status()
                    {
                        Success = false,
                        Messages = { $"Get routine groups failed: {exc.Message}" }
                    }
                });
            }
        }

        /// <summary>
        /// File one routine under a group, or take it out of its group when <paramref name="group"/> is empty.
        ///
        /// ⚠️ THIS IS THE ONLY WAY TO REMOVE ONE. The spec language has no "no group" spelling — an absent
        /// "group" key means "keep what it had" — so taking a routine out of a group has to be a verb rather
        /// than a value a caller can leave out by accident.
        ///
        /// ⚠️ It writes the routine's FILING and nothing else. The tasks, the schedule and the run history are
        /// left exactly as they were: this is a decision about how routines are filed, not an edit of what a
        /// routine does, and making a caller re-send a definition to move it would be a second set of rules.
        ///
        /// ⚠️ A name the manager has not seen is filed and then offered from now on, the same as a save does
        /// it. Refusing it would mean a group could only be created by hand, on the manager's own box.
        /// </summary>
        public override Task<SetRoutineGroupReply> SetRoutineGroup(SetRoutineGroupRequest request,
                                                                  ServerCallContext context)
        {
            try
            {
                if (request == null || string.IsNullOrEmpty(request.Routineid))
                {
                    Logging.Error($"Set routine group failed, invalid request");

                    return Task.FromResult(new SetRoutineGroupReply()
                    {
                        Status = new Fe.Proto.Clients.Status()
                        {
                            Success = false,
                            Messages = { $"Set routine group failed, invalid request" }
                        }
                    });
                }

                string routineId = request.Routineid;

                if (!_routines.ContainsKey(routineId))
                {
                    Logging.Error($"Set routine group failed, routine with id {routineId} does not exist");

                    return Task.FromResult(new SetRoutineGroupReply()
                    {
                        Status = new Fe.Proto.Clients.Status()
                        {
                            Success = false,
                            Messages = { $"Set routine group failed, routine with id {routineId} does not exist" }
                        }
                    });
                }

                if (request.Group != null && request.Group.Trim().Length > RoutineCompiler.MAX_GROUP_LENGTH)
                {
                    Logging.Warn($"Set routine group refused for {routineId}: the group name is too long");

                    return Task.FromResult(new SetRoutineGroupReply()
                    {
                        Status = new Fe.Proto.Clients.Status()
                        {
                            Success = false,
                            Messages = { $"Set routine group failed, a group name is at most "
                                        + $"{RoutineCompiler.MAX_GROUP_LENGTH} characters long" }
                        }
                    });
                }

                string group = (request.Group ?? string.Empty).Trim();

                if (group.Length > 0 && !RoutineGroups.IsKnown(group))
                {
                    if (!RoutineGroups.Add(group))
                    {
                        // ⚠️ THE FILING STILL GOES AHEAD. The routine's own `group` is what every list reads,
                        // so refusing the move because a config file would not take the name would leave the
                        // caller with nothing to act on. The warning says what did not stick.
                        Logging.Warn($"Routine group [{group}] could not be added to {RoutineGroups.FILE_NAME}; "
                                     + $"routine [{routineId}] is filed under it anyway");
                    }
                }

                EPR.Routine routine = _routines[routineId];

                // The filing this routine is LEAVING, read before the assignment below overwrites it.
                string previous = routine.Group ?? string.Empty;

                routine.Group = group;

                if (!SaveRoutines())
                {
                    Logging.Error($"Set routine group succeeded in memory but failed to save for routine {routineId}");

                    return Task.FromResult(new SetRoutineGroupReply()
                    {
                        Status = new Fe.Proto.Clients.Status()
                        {
                            Success = false,
                            Messages = { $"Set routine group failed, failed to save routines" }
                        },
                        Routine = routine
                    });
                }

                // ⚠️ TAKING THE LAST ROUTINE OUT RETIRES THE NAME. A group is offered because something is
                // filed in it, so an empty filing that empties one has to stop offering it — otherwise the
                // consoles keep suggesting a group with nothing in it. Only an emptied name is touched, and a
                // name another routine still uses is left alone; a routine the manager is NOT storing any more
                // (it has just been deleted) is not a member, and the dictionary it came out of is the truth.
                if (group.Length == 0 && !string.IsNullOrWhiteSpace(previous))
                {
                    List<string> members = _routines.Values.Where(r => r != null)
                        .Select(r => r.Group).ToList();

                    if (RoutineGroups.RetireIfEmpty(previous, members))
                        Logging.Info($"Routine group [{previous.Trim()}] retired — routine [{routineId}] was "
                                     + "its last member");
                }

                Logging.Info($"Routine [{routineId}] " + (group.Length > 0
                    ? $"filed under group [{group}]"
                    : "taken out of its group"));

                SetRoutineGroupReply reply = new SetRoutineGroupReply();

                reply.Status = new Fe.Proto.Clients.Status()
                {
                    Success = true,
                    Messages = { $"Set routine group succeeded" }
                };

                reply.Routine = routine;

                return Task.FromResult(reply);
            }
            catch (Exception exc)
            {
                Logging.Error("Set routine group failed", exc);

                return Task.FromResult(new SetRoutineGroupReply()
                {
                    Status = new Fe.Proto.Clients.Status()
                    {
                        Success = false,
                        Messages = { $"Set routine group failed: {exc.Message}" }
                    }
                });
            }
        }
        #endregion
    }
}
