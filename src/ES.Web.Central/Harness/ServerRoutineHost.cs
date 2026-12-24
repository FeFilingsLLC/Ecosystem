using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Central.Ui;
using ES.Proto.Routine;
using Fe.Proto.Clients;
using Fe.Proto.Config;
using Fe.Proto.TimeKeeping;

namespace ES.Web.Central.Harness
{
    /// <summary>
    /// The web console's answer to <see cref="IRoutineHost"/>: the existing gRPC client, behind the interface.
    ///
    /// The mapping from protobuf to the pages' shapes lives here and nowhere else, so a field added to the
    /// service is added in one place per host.
    /// </summary>
    public sealed class ServerRoutineHost : IRoutineHost
    {
        private readonly HarnessClients _clients;

        public ServerRoutineHost(HarnessClients clients) => _clients = clients;

        private static ClientId NewClient() => new() { Id = "es-web-central" };

        public string Endpoint
        {
            get
            {
                ConsoleService service = _clients.Selected(ServiceKind.Routine);

                return service == null ? string.Empty : $"{service.Host}:{service.Port}";
            }
        }

        private static TimeStamp Now() => new() { Unixtime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() };

        public async Task<List<RoutineRow>> ListAsync()
        {
            RoutineIdListReply ids = await Task.Run(() => _clients.Routines.GetRoutineIds(
                new RoutineIdListRequest { Clientid = NewClient(), Timestamp = Now() }));

            var rows = new List<RoutineRow>();

            foreach (string id in ids.Routineids)
            {
                GetRoutineReply reply = await Task.Run(() => _clients.Routines.GetRoutine(
                    new GetRoutineRequest { Clientid = NewClient(), Routineid = id, Timestamp = Now() }));

                Routine routine = reply?.Routine;

                if (routine?.Routineid != null)
                    rows.Add(ToRow(routine));
            }

            return rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public async Task<RoutineRow> GetAsync(string id)
        {
            GetRoutineReply reply = await Task.Run(() => _clients.Routines.GetRoutine(
                new GetRoutineRequest { Clientid = NewClient(), Routineid = id, Timestamp = Now() }));

            return reply?.Routine?.Routineid == null ? null : ToRow(reply.Routine);
        }

        public async Task<List<RoutineTaskRow>> TasksAsync(string id)
        {
            GetRoutineReply reply = await Task.Run(() => _clients.Routines.GetRoutine(
                new GetRoutineRequest { Clientid = NewClient(), Routineid = id, Timestamp = Now() }));

            Routine routine = reply?.Routine;

            return routine?.Tasks == null
                ? new List<RoutineTaskRow>()
                : routine.Tasks.Select(t => new RoutineTaskRow(t.Taskid, t.Command)).ToList();
        }

        public async Task<List<RoutineRunRow>> RunsAsync(int limit = 50)
        {
            RunListReply reply = await Task.Run(() => _clients.Routines.GetRunList(
                new RunListRequest { Clientid = NewClient(), Timestamp = Now(), Limit = limit }));

            return reply?.Runs == null
                ? new List<RoutineRunRow>()
                : reply.Runs.Select(ToRun).ToList();
        }

        public async Task<RoutineRunDetailRow> GetRunAsync(string runId)
        {
            RunReply reply = await Task.Run(() => _clients.Routines.GetRun(
                new RunRequest { Clientid = NewClient(), Timestamp = Now(), Runid = runId }));

            Require(reply?.Status, $"reading run [{runId}]");

            RoutineRun run = reply.Run
                             ?? throw new InvalidOperationException($"the manager returned no run [{runId}]");

            return new RoutineRunDetailRow(
                run.Runid, run.Routineid, run.State, run.Origin,
                Stamp(run.Createdtime), Stamp(run.Startedtime), Stamp(run.Finishedtime),
                run.Stepindex,
                run.Messages?.ToList() ?? new List<string>(),
                run.Tape?.Pairs?.Select(p => (p.Key ?? string.Empty, p.Value ?? string.Empty)).ToList()
                    ?? new List<(string, string)>());
        }

        public async Task<RoutineRunLogRow> RunLogAsync(string runId)
        {
            // ⚠️ THE JOURNAL ON THIS BOX IS ONLY THE RIGHT LOG IF THE MANAGER RUNS HERE. Showing a local log for
            // a remote manager would be a page full of other boxes' runs presented as this run's evidence.
            if (!ServiceLog.IsLoopback(Endpoint))
                return new RoutineRunLogRow(false, new List<string>(),
                    $"the routine manager is at {Endpoint}, not on this box — its service log can only be read "
                    + "on the machine it runs on. The run's messages above came from the manager itself.");

            ServiceLog.LogResult result = await ServiceLog.ForRunAsync(runId);

            return new RoutineRunLogRow(result.Read, result.Lines, result.Note);
        }

        public async Task DeleteRunAsync(string runId)
        {
            DeleteRunReply reply = await Task.Run(() => _clients.Routines.DeleteRun(
                new DeleteRunRequest { Clientid = NewClient(), Timestamp = Now(), Runid = runId }));

            Require(reply?.Status, null);
        }

        public async Task DeleteRoutineAsync(string id)
        {
            DeleteRoutineReply reply = await Task.Run(() => _clients.Routines.DeleteRoutine(
                new DeleteRoutineRequest { Clientid = NewClient(), Timestamp = Now(), Routineid = id }));

            Require(reply?.Status, null);
        }

        public async Task<List<RoutineGroupRow>> GroupsAsync()
        {
            GroupListReply reply = await Task.Run(() => _clients.Routines.ListGroups(
                new GroupListRequest { Clientid = NewClient(), Timestamp = Now() }));

            Require(reply?.Status, "reading the routine groups");

            return reply.Groups
                .Select(g => new RoutineGroupRow(g.Groupname, g.Routineids.ToList()))
                .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public async Task SetGroupsAsync(string id, List<string> groups, bool remove)
        {
            var request = new GroupMembershipRequest { Clientid = NewClient(), Timestamp = Now(), Routineid = id };

            foreach (string name in groups ?? new List<string>())
            {
                if (!string.IsNullOrWhiteSpace(name))
                    request.Groups.Add(name.Trim());
            }

            GroupMembershipReply reply = remove
                ? await Task.Run(() => _clients.Routines.RemoveFromGroup(request))
                : await Task.Run(() => _clients.Routines.AddToGroup(request));

            Require(reply?.Status, remove ? $"removing {id} from its groups" : $"filing {id} under a group");
        }

        public async Task<List<string>> HandlersAsync()
        {
            TaskHandlerInfoReply reply = await Task.Run(() => _clients.Routines.GetTaskHandlers(
                new TaskHandlerInfoRequest { Clientid = NewClient(), Timestamp = Now() }));

            return reply?.Taskhandlers?.Select(h => h.Name).Where(c => !string.IsNullOrWhiteSpace(c)).ToList()
                   ?? new List<string>();
        }

        public async Task TriggerAsync(string id)
        {
            TriggerRoutineReply reply = await Task.Run(() => _clients.Routines.TriggerRoutine(
                new TriggerRoutineRequest
                {
                    Clientid = NewClient(),
                    Timestamp = Now(),
                    Routineid = id,
                    Payload = new Configuration()
                }));

            Require(reply?.Status, $"trigger {id}");
        }

        public async Task WakeAsync(string runId)
        {
            WakeRunReply reply = await Task.Run(() => _clients.Routines.WakeRun(
                new WakeRunRequest { Clientid = NewClient(), Timestamp = Now(), Runid = runId }));

            Require(reply?.Status, $"wake {runId}");
        }

        public async Task CancelAsync(string runId)
        {
            CancelRunReply reply = await Task.Run(() => _clients.Routines.CancelRun(
                new CancelRunRequest { Clientid = NewClient(), Timestamp = Now(), Runid = runId }));

            Require(reply?.Status, $"cancel {runId}");
        }

        public async Task SetEnabledAsync(string id, bool enabled)
        {
            if (enabled)
            {
                EnableRoutineReply reply = await Task.Run(() => _clients.Routines.EnableRoutine(
                    new EnableRoutineRequest { Clientid = NewClient(), Routineid = id, Timestamp = Now() }));

                Require(reply?.Status, $"enable {id}");
            }
            else
            {
                DisableRoutineReply reply = await Task.Run(() => _clients.Routines.DisableRoutine(
                    new DisableRoutineRequest { Clientid = NewClient(), Routineid = id, Timestamp = Now() }));

                Require(reply?.Status, $"disable {id}");
            }
        }

        public async Task<RoutineDraft> DraftAsync(string id)
        {
            GetRoutineReply reply = await Task.Run(() => _clients.Routines.GetRoutine(
                new GetRoutineRequest { Clientid = NewClient(), Routineid = id, Timestamp = Now() }));

            Routine routine = reply?.Routine;

            return routine?.Routineid == null ? null : ToDraft(routine);
        }

        public async Task<SpecResult> CompileAsync(string spec, bool save)
        {
            CompileRoutineReply reply = await Task.Run(() => _clients.Routines.CompileRoutine(
                new CompileRoutineRequest
                {
                    Clientid = NewClient(),
                    Timestamp = Now(),
                    Spec = spec ?? string.Empty,
                    Author = "console",
                    Save = save
                }));

            if (reply == null)
                throw new InvalidOperationException("compile the spec: the manager returned nothing");

            List<string> steps = reply.Routine?.Tasks?
                .Select(t => t.Command + "  (" + string.Join(", ", t.Parameters?.Pairs?.Select(p => p.Key) ?? Enumerable.Empty<string>()) + ")")
                .ToList() ?? new List<string>();

            return new SpecResult(reply.Errors.Count == 0, reply.Saved, reply.Created, reply.Routine?.Routineid ?? string.Empty,
                                  reply.Timing, reply.Errors.ToList(), reply.Warnings.ToList(), steps);
        }

        public async Task SaveAsync(RoutineDraft draft)
        {
            Routine routine = ToProto(draft);
            List<string> before = await CurrentGroupsAsync(draft.Id);

            // ⚠️ AN EMPTY BOX IS A REMOVAL, AND IT HAS TO BE SENT AS ONE. The manager keeps the grouping an
            // update does not mention, because a spec cannot say "no groups" — so a person who cleared the box
            // would have it silently restored. Only the explicit verb unfiles.
            List<string> now = draft.Groups ?? new List<string>();

            if (draft.IsNew || before.Count == 0)
            {
                await SaveRoutineAsync(draft, routine);

                return;
            }

            foreach (string gone in before.Where(b => !now.Any(n => string.Equals(n, b, StringComparison.OrdinalIgnoreCase))))
                await SetGroupsAsync(draft.Id, new List<string> { gone }, true);

            foreach (string added in now.Where(n => !before.Any(b => string.Equals(b, n, StringComparison.OrdinalIgnoreCase))))
                await SetGroupsAsync(draft.Id, new List<string> { added }, false);

            await SaveRoutineAsync(draft, routine);
        }

        /// <summary>The groups this routine is in right now, or an empty list if it cannot be read.</summary>
        private async Task<List<string>> CurrentGroupsAsync(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return new List<string>();

            RoutineRow row = await GetAsync(id);

            return row?.Groups ?? new List<string>();
        }

        /// <summary>
        /// Write the definition itself. Split out from <see cref="SaveAsync"/> because the grouping is written
        /// FIRST, by the manager's own verbs, and this is the part that carries everything else.
        /// </summary>
        private async Task SaveRoutineAsync(RoutineDraft draft, Routine routine)
        {
            if (draft.IsNew)
            {
                CreateRoutineReply reply = await Task.Run(() => _clients.Routines.CreateRoutine(
                    new CreateRoutineRequest { Clientid = NewClient(), Timestamp = Now(), Routine = routine }));

                Require(reply?.Status, "create the routine");

                return;
            }

            UpdateRoutineReply updated = await Task.Run(() => _clients.Routines.UpdateRoutine(
                new UpdateRoutineRequest { Clientid = NewClient(), Timestamp = Now(), Routine = routine }));

            Require(updated?.Status, "save the routine");
        }

        public async Task DeleteAsync(string id)
        {
            DeleteRoutineReply reply = await Task.Run(() => _clients.Routines.DeleteRoutine(
                new DeleteRoutineRequest { Clientid = NewClient(), Timestamp = Now(), Routineid = id }));

            Require(reply?.Status, $"delete {id}");
        }

        /// <summary>
        /// Every field the manager stores, including the two the editor does not show yet. A routine written back
        /// without them would quietly lose its concurrency cap and its failure notifications.
        /// </summary>
        private static RoutineDraft ToDraft(Routine routine) => new()
        {
            Id = routine.Routineid,
            Name = routine.Routinename,
            Description = routine.Description,
            Enabled = routine.Enabled,
            TriggerMode = string.IsNullOrWhiteSpace(routine.Triggermode) ? "schedule" : routine.Triggermode,
            AllowConcurrent = routine.Allowconcurrent,
            MaxConcurrent = routine.Maxconcurrent,
            NotifyOnFail = routine.Notifyonfail,
            Cron = routine.Schedule?.Cron ?? string.Empty,
            Repeats = routine.Schedule?.Repeats ?? true,
            LastRunTime = routine.Schedule?.Lastruntime ?? string.Empty,
            NextRunTime = routine.Schedule?.Nextruntime ?? string.Empty,
            LastRunSuccess = routine.Lastrunsuccess,
            Draft = routine.Draft,
            Author = routine.Author ?? string.Empty,
            Groups = routine.Groups?.ToList() ?? new List<string>(),
            LastRunMessages = routine.Lastrunmessages?.ToList() ?? new List<string>(),
            Tasks = routine.Tasks?.Select(t => new RoutineTaskDraft
            {
                TaskId = t.Taskid,
                Command = t.Command,
                Parameters = t.Parameters?.Pairs?.Select(p => new RoutineParameter { Key = p.Key, Value = p.Value }).ToList()
                             ?? new List<RoutineParameter>()
            }).ToList() ?? new List<RoutineTaskDraft>()
        };

        private static Routine ToProto(RoutineDraft draft)
        {
            var routine = new Routine
            {
                Routineid = draft.Id ?? string.Empty,
                Routinename = draft.Name ?? string.Empty,
                Description = draft.Description ?? string.Empty,
                Enabled = draft.Enabled,
                Triggermode = draft.TriggerMode ?? "schedule",
                Allowconcurrent = draft.AllowConcurrent,
                Maxconcurrent = draft.MaxConcurrent,
                Notifyonfail = draft.NotifyOnFail ?? string.Empty,

                // ⚠️ Carried, or a console save silently PROMOTES an agent's draft and forgets who wrote it.
                // EnableRoutine is what clears Draft, and nothing else should.
                Draft = draft.Draft,
                Author = draft.Author ?? string.Empty,

                // ⚠️ The grouping travels with the draft for the same reason Draft and Author do: a save
                // writes the whole routine. The manager only takes a grouping from a caller that NAMES one,
                // so an editor that knows nothing of groups cannot unfile a routine by omitting this.
                Groups = { },
                Schedule = new Schedule
                {
                    Cron = draft.Cron ?? string.Empty,
                    Repeats = draft.Repeats,
                    Lastruntime = draft.LastRunTime ?? string.Empty,
                    Nextruntime = draft.NextRunTime ?? string.Empty
                },
                Lastrunsuccess = draft.LastRunSuccess
            };

            routine.Lastrunmessages.AddRange(draft.LastRunMessages ?? new List<string>());

            foreach (string name in draft.Groups ?? new List<string>())
            {
                if (!string.IsNullOrWhiteSpace(name))
                    routine.Groups.Add(name.Trim());
            }

            foreach (RoutineTaskDraft task in draft.Tasks ?? new List<RoutineTaskDraft>())
            {
                var built = new RoutineTask
                {
                    // A step written on the page has no id yet; the manager needs one to report its progress.
                    Taskid = string.IsNullOrWhiteSpace(task.TaskId) ? Guid.NewGuid().ToString("n")[..12] : task.TaskId,
                    Command = task.Command ?? string.Empty,
                    Parameters = new Configuration()
                };

                foreach (RoutineParameter parameter in task.Parameters ?? new List<RoutineParameter>())
                {
                    if (string.IsNullOrWhiteSpace(parameter.Key)) continue;

                    built.Parameters.Pairs.Add(new ConfigPair
                    {
                        Key = parameter.Key.Trim(),
                        Value = parameter.Value ?? string.Empty
                    });
                }

                routine.Tasks.Add(built);
            }

            return routine;
        }

        public async Task<int> FailedCountAsync(int limit = 50)
        {
            List<RoutineRunRow> runs = await RunsAsync(limit);

            return runs.Count(r => string.Equals(r.State, "failed", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// The service's own words when it refuses. A silent no-op here would look like a successful trigger.
        /// </summary>
        /// <summary>
        /// Turn a refusal into an exception. ⚠️ <paramref name="what"/> may be NULL when the page already prefixes its
        /// own context ("Could not delete the routine: …"): the manager's sentence is the whole answer then, and
        /// wrapping it twice produces "deleting routine [x]: Routine [x] has 1 run(s) in flight" — a sentence that
        /// repeats itself and buries the reason the operator has to act on.
        /// </summary>
        private static void Require(Status status, string what)
        {
            string Prefix() => what == null ? string.Empty : what + ": ";

            if (status == null)
                throw new InvalidOperationException(Prefix() + "the manager returned nothing");

            if (!status.Success)
                throw new InvalidOperationException(Prefix() + string.Join("; ", status.Messages));
        }

        private static RoutineRow ToRow(Routine routine) => new(
            routine.Routineid,
            string.IsNullOrWhiteSpace(routine.Routinename) ? routine.Routineid : routine.Routinename,
            routine.Description,
            routine.Enabled,
            string.IsNullOrWhiteSpace(routine.Triggermode) ? "schedule" : routine.Triggermode,
            routine.Lastrunsuccess,
            routine.Lastrunmessages?.ToList() ?? new List<string>(),
            routine.Tasks?.Count ?? 0,
            routine.Schedule?.Cron,
            routine.Schedule?.Nextruntime,
            routine.Draft,
            routine.Author ?? string.Empty,
            routine.Groups?.ToList() ?? new List<string>());

        private static RoutineRunRow ToRun(RoutineRun run) => new(
            run.Runid,
            run.Routineid,
            run.State,
            run.Origin,
            Stamp(run.Createdtime),
            Stamp(run.Startedtime),
            Stamp(run.Finishedtime),
            run.Stepindex,
            run.Messages?.ToList() ?? new List<string>());

        /// <summary>
        /// A service timestamp as local text, or null when it is absent or nonsense.
        ///
        /// ⚠️ THE RANGE CHECK IS NOT PARANOIA. `Unixtime` is a ulong, and a value beyond year 9999 throws
        /// ArgumentOutOfRangeException — which took the whole detail page down with "Could not read the routine"
        /// after a save. A page must render what it can and say what it cannot; one bad field is not a reason to
        /// show nothing.
        /// </summary>
        private static string Stamp(TimeStamp stamp)
        {
            if (stamp == null || stamp.Unixtime == 0 || stamp.Unixtime > 253402300799UL)
                return null;

            return DateTimeOffset.FromUnixTimeSeconds((long)stamp.Unixtime).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        }
    }
}
