using System;
using System.Collections.Generic;
using System.Linq;
using Fe.Proto.Config;
using Fe.Proto.TimeKeeping;
using EPR = ES.Proto.Routine;

namespace ES.Routine.Manager
{
    /// <summary>
    /// The read side of the HTTP surface: what the manager knows, as JSON.
    ///
    /// Everything here is a projection of an RPC the manager already serves — the catalogue is `GetTaskHandlers`
    /// plus `GetTaskParameterOptions` plus the rosters the validator uses, and nothing is invented here. That is
    /// deliberate: an agent authoring a routine must be told exactly what the validator will accept, and the
    /// only way to guarantee that is to project the same objects rather than maintain a second description.
    /// </summary>
    internal static class RoutineJson
    {
        #region Catalogue

        public static IDictionary<string, object> Catalogue(ESRoutineImpl routines)
        {
            List<object> commands = new List<object>();

            EPR.TaskHandlerInfoReply handlers = routines.GetTaskHandlers(
                new EPR.TaskHandlerInfoRequest { Clientid = Client(), Timestamp = Stamp() }, null)
                .GetAwaiter().GetResult();

            foreach (EPR.TaskHandlerInfo handler in handlers.Taskhandlers)
            {
                commands.Add(new Dictionary<string, object>
                {
                    { "command", handler.Id },
                    { "name", handler.Name },
                    { "description", handler.Description },
                    // A stored `command` string is "<handler id> <method>" — split on the first space.
                    { "methods", handler.Availablemethods.ToList() },
                    { "parameters", handler.Parameters.Select(Parameter).ToList() }
                });
            }

            Dictionary<string, object> sets = new Dictionary<string, object>();

            EPR.ParameterOptionsReply options = routines.GetTaskParameterOptions(
                new EPR.ParameterOptionsRequest { Clientid = Client(), Timestamp = Stamp() }, null)
                .GetAwaiter().GetResult();

            foreach (EPR.ParameterOptionSet set in options.Sets)
                sets[set.Name] = set.Values.ToList();

            Dictionary<string, object> rosters = new Dictionary<string, object>();

            foreach (KeyValuePair<string, IList<string>> roster in routines.Rosters())
                rosters[roster.Key] = roster.Value.ToList();

            return new Dictionary<string, object>
            {
                { "commands", commands },
                { "sets", sets },
                { "rosters", rosters },
                { "schedule", new Dictionary<string, object>
                    {
                        { "dialect", "5-field cron" },
                        { "timezone", "the manager's local time (America/Chicago)" },
                        { "example", "30 4 * * * — every day at 04:30 local" },
                        { "trigger", "schedule | triggered | both — how this routine starts" }
                    }
                },
                { "howto", "POST /routines?dryRun=1 with a spec to see the compiled routine and the validator's "
                           + "report; POST /routines to save it as a DRAFT. Only the owner key can enable." }
            };
        }

        static object Parameter(EPR.TaskParameterInfo parameter) => new Dictionary<string, object>
        {
            { "name", parameter.Name },
            { "method", parameter.Method },
            { "direction", parameter.Direction },
            { "required", parameter.Required },
            { "kind", parameter.Kind },
            { "source", parameter.Source },
            { "description", parameter.Description },
            { "example", parameter.Example }
        };

        #endregion

        #region Routines

        /// <summary>
        /// The group names the manager knows, so a caller can group or filter its own list before it fetches
        /// anything. Projected from the manager's own verb rather than read off the config file: the list a
        /// console offers and the list the manager accepts have to be the same list.
        /// </summary>
        public static IDictionary<string, object> Groups(ESRoutineImpl routines)
        {
            List<object> groups = new List<object>();

            EPR.GetRoutineGroupsReply reply = routines.GetRoutineGroups(
                new EPR.GetRoutineGroupsRequest { Clientid = Client(), Timestamp = Stamp() }, null)
                .GetAwaiter().GetResult();

            // ⚠️ An unreadable answer is REPORTED, not shown as an empty list: "no groups" and "the manager
            // would not answer" are different things, and a caller has to be able to tell them apart.
            string error = null;

            if (reply?.Status == null || !reply.Status.Success)
            {
                error = reply?.Status == null
                    ? "The manager returned nothing"
                    : string.Join("; ", reply.Status.Messages);
            }
            else
            {
                foreach (string name in reply.Groups)
                    groups.Add(name);
            }

            Dictionary<string, object> body = new Dictionary<string, object>
            {
                { "groups", groups },
                { "count", groups.Count },
                { "howto", "Every routine has at most one group, named by Routine.group. File one with "
                           + "POST /routines/{id}/group and a body of [group = name]; an empty group takes "
                           + "the routine out of its group. A group named in a spec the manager has not seen "
                           + "is filed and offered from then on." }
            };

            if (error != null)
                body["error"] = error;

            return body;
        }

        public static IDictionary<string, object> RoutineList(ESRoutineImpl routines)
        {
            List<object> list = new List<object>();

            EPR.RoutineIdListReply ids = routines.GetRoutineIds(
                new EPR.RoutineIdListRequest { Clientid = Client(), Timestamp = Stamp() }, null)
                .GetAwaiter().GetResult();

            foreach (string id in ids.Routineids)
            {
                EPR.Routine routine = Fetch(routines, id);

                if (routine != null)
                    list.Add(Summary(routine));
            }

            return new Dictionary<string, object> { { "routines", list }, { "count", list.Count } };
        }

        public static IDictionary<string, object> Routine(ESRoutineImpl routines, string id)
        {
            EPR.Routine routine = Fetch(routines, id);

            // null, so the listener can answer 404: a body saying "there is no routine" under 200 is a lie a
            // client has to parse prose to notice.
            if (routine == null)
                return null;

            Dictionary<string, object> detail = new Dictionary<string, object>(Summary(routine));
            List<object> tasks = new List<object>();

            for (int index = 0; index < routine.Tasks.Count; index++)
            {
                EPR.RoutineTask task = routine.Tasks[index];
                Dictionary<string, string> values = new Dictionary<string, string>();

                if (task.Parameters != null)
                {
                    foreach (ConfigPair pair in task.Parameters.Pairs)
                        values[pair.Key] = pair.Value ?? string.Empty;
                }

                tasks.Add(new Dictionary<string, object>
                {
                    { "step", index + 1 },
                    { "command", task.Command },
                    { "parameters", values }
                });
            }

            detail["tasks"] = tasks;
            detail["lastrunmessages"] = routine.Lastrunmessages.ToList();

            return detail;
        }

        static IDictionary<string, object> Summary(EPR.Routine routine) => new Dictionary<string, object>
        {
            { "id", routine.Routineid },
            { "name", routine.Routinename },
            { "description", routine.Description },
            { "enabled", routine.Enabled },
            { "triggerMode", string.IsNullOrWhiteSpace(routine.Triggermode) ? "schedule" : routine.Triggermode },
            { "cron", routine.Schedule?.Cron ?? string.Empty },
            { "nextRun", routine.Schedule?.Nextruntime ?? string.Empty },
            { "lastRun", routine.Schedule?.Lastruntime ?? string.Empty },
            { "lastRunSuccess", routine.Lastrunsuccess },
            { "notifyOnFail", routine.Notifyonfail },
            { "steps", routine.Tasks.Count },
            { "author", routine.Author },
            { "draft", routine.Draft },

            // Which group it is filed under, empty when it is filed nowhere. So a caller with many routines
            // can group or filter its own list WITHOUT fetching each routine to find out.
            { "group", routine.Group ?? string.Empty }
        };

        static EPR.Routine Fetch(ESRoutineImpl routines, string id)
        {
            EPR.GetRoutineReply reply = routines.GetRoutine(
                new EPR.GetRoutineRequest { Clientid = Client(), Timestamp = Stamp(), Routineid = id }, null)
                .GetAwaiter().GetResult();

            return reply?.Status != null && reply.Status.Success ? reply.Routine : null;
        }

        #endregion

        #region Runs

        public static IDictionary<string, object> Runs(ESRoutineImpl routines, string id, int limit)
        {
            EPR.RunListReply reply = routines.GetRunList(
                new EPR.RunListRequest
                {
                    Clientid = Client(), Timestamp = Stamp(), Routineid = id ?? string.Empty, Limit = limit
                }, null).GetAwaiter().GetResult();

            if (reply?.Status == null || !reply.Status.Success)
            {
                return new Dictionary<string, object>
                {
                    { "error", reply?.Status == null
                        ? "The manager returned nothing"
                        : string.Join("; ", reply.Status.Messages) }
                };
            }

            List<object> runs = new List<object>();

            foreach (EPR.RoutineRun run in reply.Runs)
            {
                runs.Add(new Dictionary<string, object>
                {
                    { "runId", run.Runid },
                    { "routine", run.Routineid },
                    { "state", run.State },
                    { "origin", run.Origin },
                    { "created", Stamp(run.Createdtime) },
                    { "started", Stamp(run.Startedtime) },
                    { "finished", Stamp(run.Finishedtime) },
                    { "stepIndex", run.Stepindex },
                    { "tape", Pairs(run.Tape) },
                    { "messages", run.Messages.ToList() }
                });
            }

            return new Dictionary<string, object>
            {
                { "routine", id },
                { "runs", runs },
                { "count", runs.Count },
                { "runDirectory", reply.Rundirectory ?? string.Empty }
            };
        }

        public static Dictionary<string, string> Pairs(Configuration configuration)
        {
            Dictionary<string, string> values = new Dictionary<string, string>();

            if (configuration != null)
            {
                foreach (ConfigPair pair in configuration.Pairs)
                    values[pair.Key] = pair.Value ?? string.Empty;
            }

            return values;
        }

        #endregion

        #region Helpers

        public static Fe.Proto.Clients.ClientId Client() => new Fe.Proto.Clients.ClientId() { Id = "http" };

        public static TimeStamp Stamp() => ES.Proto.Utilities.Now();

        /// <summary>
        /// A stored timestamp as something readable. ⚠️ `Unixtime` is a lie of a name: the estate writes .NET
        /// TICKS into it (see ES.Proto.Utilities), so it is rendered as UTC, not from Unix epoch seconds.
        /// </summary>
        static string Stamp(TimeStamp stamp)
        {
            if (stamp == null || stamp.Unixtime == 0)
                return string.Empty;

            long ticks = (long)stamp.Unixtime;

            return ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks
                ? stamp.Unixtime.ToString()
                : new DateTime(ticks, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm:ss") + " UTC";
        }

        #endregion
    }
}
