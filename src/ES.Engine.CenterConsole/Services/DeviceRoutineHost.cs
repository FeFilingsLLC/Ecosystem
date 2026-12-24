using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Central.Ui;
using ES.Proto.Routine;
using Fe.Proto.Clients;
using Fe.Proto.Config;
using Fe.Proto.TimeKeeping;
using Grpc.Net.Client;

namespace ES.Engine.CenterConsole.Services
{
    /// <summary>
    /// The phone's answer to <see cref="IRoutineHost"/>: the routine manager over mTLS.
    ///
    /// ⚠️ The channel comes from <see cref="DeviceCentralHost.ChannelTo"/>, which presents the profile's
    /// certificate and refuses a server that does not chain to the profile's CA. Nothing here builds trust.
    /// </summary>
    public sealed class DeviceRoutineHost : IRoutineHost
    {
        private readonly DeviceCentralHost _host;

        public DeviceRoutineHost(DeviceCentralHost host) => _host = host;

        private esroutine.esroutineClient Client(out string error)
        {
            GrpcChannel channel = _host.ChannelTo(ServiceKind.Routine, out error);

            return channel == null ? null : new esroutine.esroutineClient(channel);
        }

        private static ClientId NewClient() => new() { Id = "centerconsole-maui" };

        private static TimeStamp Now() => new() { Unixtime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() };

        public async Task<List<RoutineRow>> ListAsync()
        {
            esroutine.esroutineClient client = Client(out string error);

            if (client == null) throw new InvalidOperationException(error);

            RoutineIdListReply ids = await client.GetRoutineIdsAsync(
                new RoutineIdListRequest { Clientid = NewClient(), Timestamp = Now() });

            var rows = new List<RoutineRow>();

            foreach (string id in ids.Routineids)
            {
                GetRoutineReply reply = await client.GetRoutineAsync(
                    new GetRoutineRequest { Clientid = NewClient(), Routineid = id, Timestamp = Now() });

                if (reply?.Routine?.Routineid != null)
                    rows.Add(ToRow(reply.Routine));
            }

            return rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public async Task<RoutineRow> GetAsync(string id)
        {
            esroutine.esroutineClient client = Client(out string error);

            if (client == null) throw new InvalidOperationException(error);

            GetRoutineReply reply = await client.GetRoutineAsync(
                new GetRoutineRequest { Clientid = NewClient(), Routineid = id, Timestamp = Now() });

            return reply?.Routine?.Routineid == null ? null : ToRow(reply.Routine);
        }

        public async Task<List<RoutineTaskRow>> TasksAsync(string id)
        {
            esroutine.esroutineClient client = Client(out string error);

            if (client == null) throw new InvalidOperationException(error);

            GetRoutineReply reply = await client.GetRoutineAsync(
                new GetRoutineRequest { Clientid = NewClient(), Routineid = id, Timestamp = Now() });

            return reply?.Routine?.Tasks == null
                ? new List<RoutineTaskRow>()
                : reply.Routine.Tasks.Select(t => new RoutineTaskRow(t.Taskid, t.Command)).ToList();
        }

        public async Task<List<RoutineRunRow>> RunsAsync(int limit = 50)
        {
            esroutine.esroutineClient client = Client(out string error);

            if (client == null) throw new InvalidOperationException(error);

            RunListReply reply = await client.GetRunListAsync(
                new RunListRequest { Clientid = NewClient(), Timestamp = Now(), Limit = limit });

            return reply?.Runs == null ? new List<RoutineRunRow>() : reply.Runs.Select(ToRun).ToList();
        }

        public async Task<List<RoutineGroupRow>> GroupsAsync()
        {
            esroutine.esroutineClient client = Client(out string error);

            if (client == null)
                throw new InvalidOperationException(error);

            GroupListReply reply = await Task.Run(() => client.ListGroups(
                new GroupListRequest { Clientid = NewClient(), Timestamp = Now() }));

            Require(reply?.Status, "reading the routine groups");

            return reply.Groups
                .Select(g => new RoutineGroupRow(g.Groupname, g.Routineids.ToList()))
                .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public async Task SetGroupsAsync(string id, List<string> groups, bool remove)
        {
            esroutine.esroutineClient client = Client(out string error);

            if (client == null)
                throw new InvalidOperationException(error);

            var request = new GroupMembershipRequest { Clientid = NewClient(), Timestamp = Now(), Routineid = id };

            foreach (string name in groups ?? new List<string>())
            {
                if (!string.IsNullOrWhiteSpace(name))
                    request.Groups.Add(name.Trim());
            }

            GroupMembershipReply reply = remove
                ? await Task.Run(() => client.RemoveFromGroup(request))
                : await Task.Run(() => client.AddToGroup(request));

            Require(reply?.Status, remove ? $"removing {id} from its groups" : $"filing {id} under a group");
        }

        public async Task<List<string>> HandlersAsync()
        {
            esroutine.esroutineClient client = Client(out string error);

            if (client == null) throw new InvalidOperationException(error);

            TaskHandlerInfoReply reply = await client.GetTaskHandlersAsync(
                new TaskHandlerInfoRequest { Clientid = NewClient(), Timestamp = Now() });

            return reply?.Taskhandlers?.Select(h => h.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList()
                   ?? new List<string>();
        }

        public async Task TriggerAsync(string id)
        {
            esroutine.esroutineClient client = Client(out string error);

            if (client == null) throw new InvalidOperationException(error);

            TriggerRoutineReply reply = await client.TriggerRoutineAsync(new TriggerRoutineRequest
            {
                Clientid = NewClient(),
                Timestamp = Now(),
                Routineid = id,
                Payload = new Configuration()
            });

            Require(reply?.Status, $"trigger {id}");
        }

        public async Task WakeAsync(string runId)
        {
            esroutine.esroutineClient client = Client(out string error);

            if (client == null) throw new InvalidOperationException(error);

            WakeRunReply reply = await client.WakeRunAsync(
                new WakeRunRequest { Clientid = NewClient(), Timestamp = Now(), Runid = runId });

            Require(reply?.Status, $"wake {runId}");
        }

        public async Task CancelAsync(string runId)
        {
            esroutine.esroutineClient client = Client(out string error);

            if (client == null) throw new InvalidOperationException(error);

            CancelRunReply reply = await client.CancelRunAsync(
                new CancelRunRequest { Clientid = NewClient(), Timestamp = Now(), Runid = runId });

            Require(reply?.Status, $"cancel {runId}");
        }

        public async Task SetEnabledAsync(string id, bool enabled)
        {
            esroutine.esroutineClient client = Client(out string error);

            if (client == null) throw new InvalidOperationException(error);

            if (enabled)
            {
                EnableRoutineReply reply = await client.EnableRoutineAsync(
                    new EnableRoutineRequest { Clientid = NewClient(), Routineid = id, Timestamp = Now() });

                Require(reply?.Status, $"enable {id}");
            }
            else
            {
                DisableRoutineReply reply = await client.DisableRoutineAsync(
                    new DisableRoutineRequest { Clientid = NewClient(), Routineid = id, Timestamp = Now() });

                Require(reply?.Status, $"disable {id}");
            }
        }

        public async Task<RoutineDraft> DraftAsync(string id)
        {
            esroutine.esroutineClient client = Client(out string error);

            if (client == null) throw new InvalidOperationException(error);

            GetRoutineReply reply = await client.GetRoutineAsync(
                new GetRoutineRequest { Clientid = NewClient(), Routineid = id, Timestamp = Now() });

            ES.Proto.Routine.Routine routine = reply?.Routine;

            return routine?.Routineid == null ? null : ToDraft(routine);
        }

        public async Task<SpecResult> CompileAsync(string spec, bool save)
        {
            esroutine.esroutineClient client = Client(out string error);

            if (client == null) throw new InvalidOperationException(error);

            CompileRoutineReply reply = await client.CompileRoutineAsync(new CompileRoutineRequest
            {
                Clientid = NewClient(),
                Timestamp = Now(),
                Spec = spec ?? string.Empty,
                Author = "console",
                Save = save
            });

            if (reply == null)
                throw new InvalidOperationException("compile the spec: the manager returned nothing");

            List<string> steps = reply.Routine?.Tasks?
                .Select(t => t.Command + "  (" + string.Join(", ", t.Parameters?.Pairs?.Select(p => p.Key) ?? Enumerable.Empty<string>()) + ")")
                .ToList() ?? new List<string>();

            return new SpecResult(reply.Errors.Count == 0, reply.Saved, reply.Created,
                                  reply.Routine?.Routineid ?? string.Empty, reply.Timing,
                                  reply.Errors.ToList(), reply.Warnings.ToList(), steps);
        }

        public async Task SaveAsync(RoutineDraft draft)
        {
            // ⚠️ THE GROUPING IS WRITTEN BY THE MANAGER'S OWN VERBS, NOT BY THE DEFINITION. An update that
            // mentions no groups keeps the ones the routine has — which is right for a spec, but would mean a
            // person who cleared the Groups box had it silently restored. So a difference between what the
            // routine is in and what the box says is sent as AddToGroup/RemoveFromGroup before the save.
            // ⚠️ A NEW ROUTINE HAS NOTHING TO DIFF AGAINST, AND THE VERBS WOULD FAIL. The editor gives a new
            // draft an id it invented, so GetAsync finds no such routine and `before` comes back empty; every
            // name in the box would then be sent as AddToGroup for an id that does not exist yet, which the
            // manager refuses — and with it the whole create. Instead write the definition first: its Groups
            // already travel with the routine, and the manager files them on create.
            if (draft.IsNew || string.IsNullOrWhiteSpace(draft.Id))
            {
                await CreateAsync(draft);

                return;
            }

            RoutineRow row = await GetAsync(draft.Id);
            List<string> before = row?.Groups ?? new List<string>();
            List<string> now = draft.Groups ?? new List<string>();

            foreach (string gone in before.Where(b => !now.Any(n => string.Equals(n, b, StringComparison.OrdinalIgnoreCase))))
                await SetGroupsAsync(draft.Id, new List<string> { gone }, true);

            foreach (string added in now.Where(n => !before.Any(b => string.Equals(b, n, StringComparison.OrdinalIgnoreCase))))
                await SetGroupsAsync(draft.Id, new List<string> { added }, false);

            await SaveDefinitionAsync(draft);
        }

        /// <summary>
        /// Write the definition itself, kept apart from <see cref="SaveAsync"/> so the grouping can be moved
        /// first without this part having to know about groups at all.
        /// </summary>
        private async Task CreateAsync(RoutineDraft draft)
        {
            esroutine.esroutineClient client = Client(out string error);

            if (client == null) throw new InvalidOperationException(error);

            ES.Proto.Routine.Routine routine = ToProto(draft);

            // The reply carries the groups too: CreateRoutine files whatever the routine names itself.
            CreateRoutineReply created = await client.CreateRoutineAsync(
                new CreateRoutineRequest { Clientid = NewClient(), Timestamp = Now(), Routine = routine });

            Require(created?.Status, "create the routine");
        }

        /// <summary>Rewrite an existing definition. The grouping is already in place by the time this runs.</summary>
        private async Task SaveDefinitionAsync(RoutineDraft draft)
        {
            esroutine.esroutineClient client = Client(out string error);

            if (client == null) throw new InvalidOperationException(error);

            ES.Proto.Routine.Routine routine = ToProto(draft);

            UpdateRoutineReply updated = await client.UpdateRoutineAsync(
                new UpdateRoutineRequest { Clientid = NewClient(), Timestamp = Now(), Routine = routine });

            Require(updated?.Status, "save the routine");
        }

        public async Task DeleteAsync(string id)
        {
            esroutine.esroutineClient client = Client(out string error);

            if (client == null) throw new InvalidOperationException(error);

            DeleteRoutineReply reply = await client.DeleteRoutineAsync(
                new DeleteRoutineRequest { Clientid = NewClient(), Timestamp = Now(), Routineid = id });

            Require(reply?.Status, $"delete {id}");
        }

        /// <summary>
        /// Every field the manager stores, including the two the editor does not show yet. A routine written back
        /// without them would quietly lose its concurrency cap and its failure notifications.
        /// </summary>
        private static RoutineDraft ToDraft(ES.Proto.Routine.Routine routine) => new()
        {
            Id = routine.Routineid,
            Name = routine.Routinename,
            Description = routine.Description,
            Enabled = routine.Enabled,
            TriggerMode = string.IsNullOrWhiteSpace(routine.Triggermode) ? "schedule" : routine.Triggermode,
            AllowConcurrent = routine.Allowconcurrent,
            MaxConcurrent = routine.Maxconcurrent,
            NotifyOnFail = routine.Notifyonfail,
            Draft = routine.Draft,
            Author = routine.Author ?? string.Empty,
            Groups = routine.Groups?.ToList() ?? new List<string>(),
            Cron = routine.Schedule?.Cron ?? string.Empty,
            Repeats = routine.Schedule?.Repeats ?? true,
            LastRunTime = routine.Schedule?.Lastruntime ?? string.Empty,
            NextRunTime = routine.Schedule?.Nextruntime ?? string.Empty,
            LastRunSuccess = routine.Lastrunsuccess,
            LastRunMessages = routine.Lastrunmessages?.ToList() ?? new List<string>(),
            Tasks = routine.Tasks?.Select(t => new RoutineTaskDraft
            {
                TaskId = t.Taskid,
                Command = t.Command,
                Parameters = t.Parameters?.Pairs?.Select(p => new RoutineParameter { Key = p.Key, Value = p.Value }).ToList()
                             ?? new List<RoutineParameter>()
            }).ToList() ?? new List<RoutineTaskDraft>()
        };

        private static ES.Proto.Routine.Routine ToProto(RoutineDraft draft)
        {
            var routine = new ES.Proto.Routine.Routine
            {
                Routineid = draft.Id ?? string.Empty,
                Routinename = draft.Name ?? string.Empty,
                Description = draft.Description ?? string.Empty,
                Enabled = draft.Enabled,
                Triggermode = draft.TriggerMode ?? "schedule",
                Allowconcurrent = draft.AllowConcurrent,
                Maxconcurrent = draft.MaxConcurrent,
                Notifyonfail = draft.NotifyOnFail ?? string.Empty,

                // ⚠️ Carried. The manager replaces the whole definition on update, so a phone save that dropped
                // these would promote an agent's draft to live and forget who wrote it.
                Draft = draft.Draft,
                Author = draft.Author ?? string.Empty,

                // ⚠️ The grouping travels with the draft, because a save writes the whole routine. The
                // manager only takes a grouping from a caller that NAMES one, so a caller that knows nothing
                // of groups cannot unfile a routine by omitting it.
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

        private static void Require(Status status, string what)
        {
            if (status == null)
                throw new InvalidOperationException($"{what}: the manager returned nothing");

            if (!status.Success)
                throw new InvalidOperationException($"{what}: " + string.Join("; ", status.Messages));
        }

        private static RoutineRow ToRow(ES.Proto.Routine.Routine routine) => new(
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
