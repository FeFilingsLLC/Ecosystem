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

        // The group names routines are filed under — its own file beside routines.dat, and the MANAGER's: a
        // group invented by one console would not be the group another console sees.
        const string GROUP_FILE_NAME = "routine_groups.dat";

        public const int MAX_MESSAGE_LENGTH = 100 * 1024 * 1024; // 100 MB
        #endregion

        #region Members
        Dictionary<string, EPR.Routine> _routines = new Dictionary<string, EPR.Routine>();

        // Routine groups, by name (case-insensitive: "Estate" and "estate" are one group, not two that both
        // show in the list). ⚠️ THE ROUTINES CARRY THE SAME NAMES. The store is the answer; the copy on each
        // routine exists so a console that reads a routine gets its grouping with it instead of a second call
        // per routine. RoutineGroups.Sync keeps the two in step on every read.
        Dictionary<string, EPR.RoutineGroup> _groups = new Dictionary<string, EPR.RoutineGroup>(StringComparer.OrdinalIgnoreCase);
        #endregion

        #region Properties

        #endregion

        #region Constructor
        public ESRoutineImpl()
        {
            if (!OpenRoutines())
                throw new Exception("Failed to open routines");

            // Groups sit beside the routines they file: a store that failed to open must not leave the manager
            // showing every routine ungrouped, which reads as "the grouping was lost".
            OpenGroups();

            // A routine file written before groups existed carries no group names at all; this puts the ones
            // that are there back onto it before anything reads it.
            SyncRoutineGroups();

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
        private void OpenGroups()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                if (fs == null)
                {
                    Logging.Warn($"Open routine groups failed, file system is null");

                    return;
                }

                string groupFilePath = Path.Combine(fs.LocalAppData, GROUP_FILE_NAME);

                if (!Files.TryReadFile(groupFilePath, out string fileContent, false))
                {
                    // No file yet. Every routine written before groups existed is ungrouped, which is right —
                    // nothing here has to invent a group for it.
                    Logging.Info($"No routine groups file at {groupFilePath}, starting with none");

                    return;
                }

                if (string.IsNullOrEmpty(fileContent))
                    return;

                RoutineGroupList groupList = RoutineGroupList.Parser.ParseJson(fileContent);

                foreach (var group in groupList.Groups)
                {
                    string name = RoutineGroups.Normalise(group.Groupname);

                    if (name.Length == 0)
                    {
                        Logging.Warn($"Open routine groups warning, found group with an empty name, skipping");

                        continue;
                    }

                    // ⚠️ A member that no longer exists is dropped on load rather than shown forever. The
                    // manager deletes a routine and its group memberships in one act, so a name here that is
                    // not in _routines means the routine went some other way — and a list showing a group with
                    // a routine nothing can open is a list nobody can trust.
                    List<string> members = group.Routineids
                        .Where(id => _routines.ContainsKey(id))
                        .Distinct(StringComparer.Ordinal)
                        .ToList();

                    if (members.Count == 0)
                        continue;

                    EPR.RoutineGroup stored = new EPR.RoutineGroup();
                    stored.Groupname = name;
                    stored.Routineids.AddRange(members);

                    _groups[name] = stored;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Open routine groups failed", exc);
            }
        }

        private bool SaveGroups()
        {
            try
            {
                RoutineGroupList groupList = new RoutineGroupList();

                foreach (var kvp in _groups)
                    groupList.Groups.Add(kvp.Value);

                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                if (fs == null)
                {
                    Logging.Warn($"Save routine groups failed, file system is null");

                    return false;
                }

                string localAppData = fs.LocalAppData;

                if (string.IsNullOrEmpty(localAppData))
                {
                    Logging.Warn($"Save routine groups failed, local app data path is null or empty");

                    return false;
                }

                string groupFilePath = Path.Combine(localAppData, GROUP_FILE_NAME);

                if (!Files.TrySaveToFile(groupFilePath, groupList.ToString()))
                {
                    Logging.Warn($"Save routine groups failed");

                    return false;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Save routine groups failed", exc);

                return false;
            }

            return true;
        }

        /// <summary>
        /// Put every stored routine's own group list in step with the group store.
        ///
        /// ⚠️ The store is the answer and the routine is a copy of it, kept because a console reads routines and
        /// would otherwise have to make a second call per routine to learn what a routine is filed under. Both
        /// are written together, so they cannot drift for long — but a routine loaded from a file written by an
        /// older build has no group names in it at all, and this is what puts them back on the next read.
        /// </summary>
        private void SyncRoutineGroups()
        {
            foreach (var kvp in _routines)
                RoutineGroups.Sync(kvp.Value, _groups.Values);
        }

        /// <summary>
        /// File a routine under the groups it names, creating any group that does not exist yet. Returns false
        /// when the routine named nothing usable, so the caller knows whether the store was touched.
        ///
        /// ⚠️ A name is refused rather than fixed up. A group the manager silently renamed is a group the
        /// console then cannot find, and "Estate " and "Estate" becoming two groups is worse than a refusal.
        /// </summary>
        private bool FileRoutine(EPR.Routine routine)
        {
            if (routine == null)
                return false;

            // ⚠️ The filing itself is RoutineGroups.File, which the tests drive directly. It is out here and
            // not inlined because routine.Groups is both the input and the output: cleared before it is read,
            // the caller's names vanish and every filing silently drops — which looks exactly like success.
            foreach (string refused in RoutineGroups.NamesOf(routine)
                                              .Where(name => !RoutineGroups.NameIsUsable(name)))
                Logging.Warn($"Routine [{routine.Routineid}] named an unusable group [{refused}] and it was not filed");

            IList<string> filed = RoutineGroups.File(routine, _groups);

            return filed.Count > 0;
        }

        /// <summary>
        /// Forget a routine's memberships, so a deleted routine is not still filed under a group and the group
        /// is not left with a member that cannot be opened.
        /// </summary>
        private void DropRoutineFromGroups(string routineId)
        {
            // Nothing is kept, so this takes the routine out of every group it is in.
            RoutineGroups.UnfileFromGroupsExcept(_groups, routineId, new List<string>());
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

                // ⚠️ A routine may be created ALREADY FILED (the console's editor and a spec both name their
                // groups), so the group store has to learn about it here too: a membership written to the
                // routine alone would be dropped by the next SyncRoutineGroups().
                // ⚠️ EVERYTHING IS SAVED BEFORE THE IN-MEMORY STATE MOVES. A create that reported failure and
                // left the routine in the manager would show a routine that is not on disk — and would then
                // refuse to be created a second time, so the caller could never recover it.
                Dictionary<string, EPR.RoutineGroup> groupsBefore = RoutineGroups.Snapshot(_groups.Values);

                bool filed = FileRoutine(request.Routine);

                if (filed && !SaveGroups())
                {
                    RoutineGroups.Restore(_groups, groupsBefore);

                    return new CreateRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status()
                        {
                            Success = false,
                            Messages = { "Create routine failed, the group names could not be saved" }
                        },
                        Routineid = "",
                        Warnings = { report.Warnings }
                    };
                }

                // The file is the source of truth: add to memory before saving so SaveRoutines() actually writes
                // the new routine, and undo the add if the write fails.
                _routines.Add(routineId, request.Routine);

                if (!SaveRoutines())
                {
                    _routines.Remove(routineId);

                    // The group file is already written; take the routine back out of the groups it was filed
                    // under so the two files do not disagree, and leave the routine itself uncreated.
                    if (filed)
                    {
                        RoutineGroups.Restore(_groups, groupsBefore);

                        if (!SaveGroups())
                            Logging.Error($"Create routine failed to roll back the group names for [{routineId}]");
                    }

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

                // ⚠️ A deleted routine must not still be filed under a group: the group would then name a
                // routine that cannot be opened, and a group of one whose member went would sit there empty.
                Dictionary<string, EPR.RoutineGroup> groupsBefore = RoutineGroups.Snapshot(_groups.Values);

                DropRoutineFromGroups(routineId);

                // ⚠️ If the group file will not take the change, the delete is refused rather than carried out
                // on one half of the record: a routine gone from routines.dat but still filed under a group is
                // exactly the group naming a routine that cannot be opened.
                if (!SaveGroups())
                {
                    RoutineGroups.Restore(_groups, groupsBefore);

                    Logging.Error($"Delete routine [{routineId}] refused, the group names could not be saved");

                    return new DeleteRoutineReply()
                    {
                        Status = new Fe.Proto.Clients.Status()
                        {
                            Success = false,
                            Messages = { $"Delete routine failed, the group names could not be saved" }
                        }
                    };
                }

                EPR.Routine removed = _routines[routineId];
                _routines.Remove(routineId);

                bool hadLastRun = _lastRunTimes.ContainsKey(routineId);
                DateTime lastRun = hadLastRun ? _lastRunTimes[routineId] : default;

                if (hadLastRun)
                    _lastRunTimes.Remove(routineId);

                if (!SaveRoutines())
                {
                    // Put the definition and its group membership back together so a failed delete leaves one
                    // coherent record instead of a live routine whose groups vanished.
                    _routines[routineId] = removed;

                    if (hadLastRun)
                        _lastRunTimes[routineId] = lastRun;

                    RoutineGroups.Restore(_groups, groupsBefore);

                    if (!SaveGroups())
                        Logging.Error($"Delete routine [{routineId}] failed to restore the group names");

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

                EPR.Routine routine = _routines[routineId];

                // The store is the answer for the grouping, so say what it says rather than what the stored
                // message happens to carry (see RoutineGroups.Sync).
                RoutineGroups.Sync(routine, _groups.Values);

                return new GetRoutineReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = true, Messages = { $"Get routine succeeded" } },
                    Routine = routine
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

                // ⚠️ THE GROUPING IS THE MANAGER'S, NOT THE CALLER'S. An update edits the DEFINITION; moving a
                // routine between groups is AddToGroup/RemoveFromGroup. A console that has never heard of
                // groups sends the routine it read, which is the right thing — but a caller that rebuilds the
                // routine from a spec and names no groups would unfile it on every save, so an update that
                // brings no names keeps the ones the routine already has.
                EPR.Routine previous = _routines[routineId];
                List<string> previousGroups = previous.Groups.ToList();
                Dictionary<string, EPR.RoutineGroup> groupsBefore = null;
                bool groupsChanged = false;

                if (RoutineGroups.Names(request.Routine).Count == 0)
                {
                    request.Routine.Groups.Clear();
                    request.Routine.Groups.AddRange(RoutineGroups.NamesOf(previous));
                }
                else
                {
                    // The caller named groups, so it means to file it THERE: the store follows the routine.
                    //
                    // ⚠️ Filing is not only an ADD. The memberships the previous names gave this routine have
                    // to go as well, or the next read — which trusts the store — puts the routine back in both
                    // the old and the new group, which is not what anyone asked for.
                    IList<string> named = RoutineGroups.NamesOf(request.Routine);

                    // A save that fails must not leave a filing that exists in memory and not on disk.
                    groupsBefore = RoutineGroups.Snapshot(_groups.Values);

                    FileRoutine(request.Routine);

                    RoutineGroups.UnfileFromGroupsExcept(_groups, routineId, named);

                    if (!SaveGroups())
                    {
                        RoutineGroups.Restore(_groups, groupsBefore);

                        return new UpdateRoutineReply()
                        {
                            Status = new Fe.Proto.Clients.Status()
                            {
                                Success = false,
                                Messages = { "Update routine failed, the group names could not be saved" }
                            },
                            Warnings = { report.Warnings }
                        };
                    }

                    SyncRoutineGroups();
                    groupsChanged = true;
                }

                _routines[routineId] = request.Routine;

                if (!SaveRoutines())
                {
                    _routines[routineId] = previous;

                    if (groupsChanged && groupsBefore != null)
                    {
                        RoutineGroups.Restore(_groups, groupsBefore);
                        previous.Groups.Clear();
                        previous.Groups.AddRange(previousGroups);

                        if (!SaveGroups())
                            Logging.Error($"Update routine [{routineId}] failed to restore the group names");
                    }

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

        #region Routine groups

        /// <summary>
        /// The groups that exist, each with the routines filed under it.
        ///
        /// ⚠️ A group with no members is never returned. The manager drops a group when its last routine is
        /// removed from it, so an empty group would mean the store and the routines disagree — and a console
        /// showing an empty group it cannot put anything in is a console that looks broken.
        /// </summary>
        public override Task<GroupListReply> ListGroups(GroupListRequest request, ServerCallContext context)
        {
            try
            {
                GroupListReply reply = new GroupListReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = true, Messages = { "List groups succeeded" } }
                };

                foreach (KeyValuePair<string, EPR.RoutineGroup> pair in _groups.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                {
                    // Only members that still exist: a routine deleted by another path must not be listed here.
                    List<string> members = pair.Value.Routineids.Where(id => _routines.ContainsKey(id)).ToList();

                    if (members.Count == 0)
                        continue;

                    EPR.RoutineGroup group = new EPR.RoutineGroup { Groupname = pair.Key };
                    group.Routineids.AddRange(members);

                    reply.Groups.Add(group);
                }

                return Task.FromResult(reply);
            }
            catch (Exception exc)
            {
                Logging.Error($"List routine groups failed", exc);

                return Task.FromResult(new GroupListReply()
                {
                    Status = new Fe.Proto.Clients.Status()
                    {
                        Success = false,
                        Messages = { $"List routine groups failed: {exc.Message}" }
                    }
                });
            }
        }

        public override Task<GroupMembershipReply> AddToGroup(GroupMembershipRequest request, ServerCallContext context)
        {
            return ChangeGroup(request, context, false);
        }

        public override Task<GroupMembershipReply> RemoveFromGroup(GroupMembershipRequest request, ServerCallContext context)
        {
            return ChangeGroup(request, context, true);
        }

        /// <summary>
        /// File a routine under a group, or take it out again. One routine per call: the manager stores one
        /// membership at a time, so a caller that moved two routines is told about each of them rather than
        /// getting one answer for a batch it cannot see into.
        ///
        /// ⚠️ WHY THE MANAGER DECIDES THE NAME, NOT THE CALLER. A group invented by one console would be a
        /// group the other console has never heard of, and the same routine would then appear filed two ways.
        /// So the names live here and the consoles draw them.
        /// </summary>
        private Task<GroupMembershipReply> ChangeGroup(GroupMembershipRequest request, ServerCallContext context,
                                                       bool remove)
        {
            string verb = remove ? "Remove routine from group" : "Add routine to group";

            try
            {
                if (request == null || string.IsNullOrWhiteSpace(request.Routineid))
                {
                    Logging.Error($"{verb} failed, no routine id was given");

                    return Task.FromResult(new GroupMembershipReply()
                    {
                        Status = new Fe.Proto.Clients.Status()
                        {
                            Success = false,
                            Messages = { $"{verb} failed, no routine id was given" }
                        }
                    });
                }

                string routineId = request.Routineid.Trim();

                // ⚠️ Filing a routine that does not exist is refused, not ignored. A membership pointing at
                // nothing is a group the console shows with a routine nobody can open.
                if (!_routines.ContainsKey(routineId))
                {
                    Logging.Error($"{verb} failed, routine [{routineId}] does not exist");

                    return Task.FromResult(new GroupMembershipReply()
                    {
                        Status = new Fe.Proto.Clients.Status()
                        {
                            Success = false,
                            Messages =
                            {
                                $"{verb} failed, there is no routine [{routineId}] — GET /routines lists what exists."
                            }
                        }
                    });
                }

                EPR.Routine routine = _routines[routineId];
                Dictionary<string, EPR.RoutineGroup> groupsBefore = RoutineGroups.Snapshot(_groups.Values);
                List<string> routineGroupsBefore = routine.Groups.ToList();

                if (remove)
                {
                    // Removing is idempotent on the name: a caller that retries must not be told it failed.
                    List<string> gone = request.Groups
                        .Where(name => RoutineGroups.NameIsUsable(name))
                        .Select(RoutineGroups.Normalise)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (gone.Count == 0)
                    {
                        return Task.FromResult(new GroupMembershipReply()
                        {
                            Status = new Fe.Proto.Clients.Status()
                            {
                                Success = false,
                                Messages = { $"{verb} failed, no usable group name was given" }
                            },
                            Routine = routine
                        });
                    }

                    foreach (string name in gone)
                    {
                        if (_groups.TryGetValue(name, out EPR.RoutineGroup group))
                            group.Routineids.Remove(routineId);

                        // The last member gone: the group goes with it, so there is no empty group to explain.
                        if (_groups.TryGetValue(name, out EPR.RoutineGroup still) && still.Routineids.Count == 0)
                            _groups.Remove(name);
                    }

                    for (int i = routine.Groups.Count - 1; i >= 0; i--)
                        if (gone.Contains(routine.Groups[i], StringComparer.OrdinalIgnoreCase))
                            routine.Groups.RemoveAt(i);

                    if (!SaveGroups())
                    {
                        RoutineGroups.Restore(_groups, groupsBefore);
                        routine.Groups.Clear();
                        routine.Groups.AddRange(routineGroupsBefore);

                        return Task.FromResult(GroupFailed(verb, "the group names could not be saved", routine));
                    }

                    SyncRoutineGroups();

                    Logging.Info($"Routine [{routineId}] removed from group(s): {string.Join(", ", gone)}");

                    return Task.FromResult(new GroupMembershipReply()
                    {
                        Status = new Fe.Proto.Clients.Status()
                        {
                            Success = true,
                            Messages = { $"Removed from {string.Join(", ", gone)}" }
                        },
                        Routine = _routines[routineId]
                    });
                }

                // Adding. Every usable name the caller gave, in order; the first one is refused if none is.
                List<string> names = request.Groups
                    .Where(name => RoutineGroups.NameIsUsable(name))
                    .Select(RoutineGroups.Normalise)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (names.Count == 0)
                {
                    Logging.Error($"{verb} failed, no usable group name was given");

                    return Task.FromResult(new GroupMembershipReply()
                    {
                        Status = new Fe.Proto.Clients.Status()
                        {
                            Success = false,
                            Messages =
                            {
                                $"{verb} failed, no usable group name was given: a name needs at least one"
                                + $" character and at most {RoutineGroups.MAX_NAME_LENGTH}."
                            }
                        },
                        Routine = routine
                    });
                }

                foreach (string name in names)
                {
                    EPR.RoutineGroup group = _groups.TryGetValue(name, out EPR.RoutineGroup found)
                        ? found
                        : new EPR.RoutineGroup { Groupname = name };

                    if (!group.Routineids.Contains(routineId, StringComparer.Ordinal))
                        group.Routineids.Add(routineId);

                    _groups[name] = group;

                    if (!routine.Groups.Contains(name, StringComparer.OrdinalIgnoreCase))
                        routine.Groups.Add(name);
                }

                if (!SaveGroups())
                {
                    RoutineGroups.Restore(_groups, groupsBefore);
                    routine.Groups.Clear();
                    routine.Groups.AddRange(routineGroupsBefore);

                    return Task.FromResult(GroupFailed(verb, "the group names could not be saved", routine));
                }

                SyncRoutineGroups();

                Logging.Info($"Routine [{routineId}] filed under group(s): {string.Join(", ", names)}");

                return Task.FromResult(new GroupMembershipReply()
                {
                    Status = new Fe.Proto.Clients.Status()
                    {
                        Success = true,
                        Messages = { $"Filed under {string.Join(", ", names)}" }
                    },
                    Routine = _routines[routineId]
                });
            }
            catch (Exception exc)
            {
                Logging.Error($"{verb} failed", exc);

                return Task.FromResult(new GroupMembershipReply()
                {
                    Status = new Fe.Proto.Clients.Status()
                    {
                        Success = false,
                        Messages = { $"{verb} failed: {exc.Message}" }
                    }
                });
            }
        }

        static GroupMembershipReply GroupFailed(string verb, string reason, EPR.Routine routine)
        {
            return new GroupMembershipReply()
            {
                Status = new Fe.Proto.Clients.Status()
                {
                    Success = false,
                    Messages = { $"{verb} failed, {reason}" }
                },
                Routine = routine
            };
        }

        #endregion

        #endregion
    }
}
