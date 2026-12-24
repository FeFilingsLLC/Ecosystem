using System;
using System.Collections.Generic;
using System.Linq;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Proto.Config;
using ES.Routine.Interfaces;
using EPR = ES.Proto.Routine;

namespace ES.Routine.Manager
{
    /// <summary>
    /// The write side of the HTTP surface: compile a spec, refuse what cannot work, save a DRAFT.
    ///
    /// ⚠️ Everything here goes through the manager's own public RPC methods rather than around them, so the
    /// validation, the scheduling and the file write a console triggers are the same ones an agent triggers.
    /// A second path into `routines.dat` would be a second set of rules.
    /// </summary>
    public static class RoutineWriter
    {
        public sealed class Reply
        {
            public int Status { get; set; } = 200;
            public IDictionary<string, object> Body { get; set; }
        }

        static Reply Fail(int status, string error, IEnumerable<string> errors = null, IEnumerable<string> warnings = null)
        {
            Reply reply = new Reply
            {
                Status = status,
                Body = new Dictionary<string, object> { { "ok", false }, { "error", error } }
            };

            if (errors != null)
                reply.Body["errors"] = errors.ToList();

            if (warnings != null)
                reply.Body["warnings"] = warnings.ToList();

            return reply;
        }


        #region Identity

        /// <summary>The client every write from this process names; RPC replies echo it in their status.</summary>
        public static Fe.Proto.Clients.ClientId Client() => new Fe.Proto.Clients.ClientId() { Id = "http" };

        /// <summary>
        /// ⚠️ `Unixtime` holds .NET TICKS in this estate (see ES.Proto.Utilities), not Unix seconds.
        /// </summary>
        public static Fe.Proto.TimeKeeping.TimeStamp Stamp() => ES.Proto.Utilities.Now();

        #endregion

        #region Save

        public static Reply Save(ESRoutineImpl routines, string json, bool dryRun, string author, bool mayTouchLive)
        {
            IList<IRoutineTaskHandler> handlers = ClassRegistry.GetAllInstances<IRoutineTaskHandler>();

            RoutineValidation.Values values = new RoutineValidation.Values
            {
                Sets = routines.Sets(),
                Rosters = routines.Rosters()
            };

            RoutineCompiler.Result compiled = RoutineCompiler.Compile(json, handlers, values, author);

            List<string> errors = new List<string>(compiled.Errors);

            List<string> warnings = new List<string>(compiled.Warnings);

            // The compiler only knows what a spec can say; the validator knows the estate.
            if (compiled.CanSave)
            {
                RoutineValidation.Report report = RoutineValidation.Validate(compiled.Routine, handlers, values);

                errors.AddRange(report.Errors);
                warnings.AddRange(report.Warnings);
            }

            if (errors.Count > 0)
                return Fail(422, "The routine was not saved; the spec cannot work as written.", errors, warnings);

            EPR.Routine routine = compiled.Routine;
            routine.Draft = true;
            routine.Enabled = false;

            if (dryRun)
            {
                return new Reply
                {
                    Status = 200,
                    Body = new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "dryRun", true },
                        { "message", "Compiled and validated; nothing was written." },
                        { "timing", compiled.Timing },
                        { "warnings", warnings },
                        { "routine", RoutineJsonRoutine(routine) }
                    }
                };
            }

            EPR.Routine existing = Fetch(routines, routine.Routineid);

            // ⚠️ The rule the owner set: an authoring key may only touch DRAFTS. Decided by state, never by the
            // author name in the body — a caller can write any name it likes into a header.
            if (existing != null && !mayTouchLive && !existing.Draft)
            {
                return Fail(403, $"Routine [{routine.Routineid}] is live. Only the owner key may change a live "
                                 + "routine — an agent may draft, and the owner enables.");
            }

            if (existing != null)
                CarryForward(existing, routine);

            if (existing == null)
            {
                EPR.CreateRoutineReply created = routines.CreateRoutine(
                    new EPR.CreateRoutineRequest
                    {
                        Clientid = Client(), Timestamp = Stamp(), Routine = routine
                    }, null).GetAwaiter().GetResult();

                if (created?.Status == null || !created.Status.Success)
                {
                    return Fail(422, "The manager refused the routine.",
                                Messages(created.Status), warnings);
                }

                Logging.Info($"Routine [{routine.Routineid}] created as a draft by [{author}]");

                return new Reply
                {
                    Status = 201,
                    Body = new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "created", true },
                        { "id", routine.Routineid },
                        { "draft", true },
                        { "timing", compiled.Timing },
                        { "warnings", warnings },
                        { "message", "Saved as a DRAFT and not scheduled. The owner enables it — POST "
                                     + $"/routines/{routine.Routineid}/enable with the owner key." }
                    }
                };
            }

            EPR.UpdateRoutineReply updated = routines.UpdateRoutine(
                new EPR.UpdateRoutineRequest
                {
                    Clientid = Client(), Timestamp = Stamp(), Routine = routine
                }, null).GetAwaiter().GetResult();

            if (updated?.Status == null || !updated.Status.Success)
            {
                return Fail(422, "The manager refused the update.",
                            Messages(updated.Status), warnings);
            }

            // ⚠️ Report what was STORED, not what the caller intended. An owner editing a live routine keeps it
            // live, so a hardcoded "still a draft" message was a lie the next reader would act on.
            EPR.Routine stored = Fetch(routines, routine.Routineid);

            bool live = stored?.Enabled ?? false;
            bool isDraft = stored?.Draft ?? true;

            Logging.Info($"Routine [{routine.Routineid}] updated by [{author}] — "
                         + $"{(isDraft ? "draft" : live ? "live" : "disabled")}");

            return new Reply
            {
                Status = 200,
                Body = new Dictionary<string, object>
                {
                    { "ok", true },
                    { "created", false },
                    { "id", routine.Routineid },
                    { "draft", isDraft },
                    { "enabled", live },
                    { "nextRun", stored?.Schedule?.Nextruntime ?? string.Empty },
                    { "timing", compiled.Timing },
                    { "warnings", warnings },
                    { "message", isDraft
                        ? "Draft updated. Still not scheduled until the owner enables it."
                        : live
                            ? "Updated. It is live, so it stays on its schedule."
                            : "Updated. It is disabled, so it stays off until someone enables it." }
                }
            };
        }

        /// <summary>
        /// Keep what the routine has ALREADY DONE when a spec rewrites it.
        ///
        /// ⚠️ This is the mutable-DTO rule the estate keeps paying for: an update that rebuilds the object from
        /// the spec would silently blank `lastruntime`, `nextruntime`, `lastrunsuccess` and `lastrunmessages` —
        /// the record of the routine's own history — and the next save would show a routine that had never run.
        /// </summary>
        static void CarryForward(EPR.Routine existing, EPR.Routine incoming)
        {
            // ⚠️ THE STATE IS THE OWNER'S, NOT THE CALLER'S. An update is an edit of the DEFINITION; it must not
            // also unschedule a live routine or re-open a draft. Only /enable and /disable move that flag — so a
            // save by the owner key leaves a live routine live, and a save of a draft leaves it a draft. (The
            // first version forced draft=true, which meant editing a running routine silently stopped it.)
            incoming.Enabled = existing.Enabled;
            incoming.Draft = existing.Draft;

            // The AUTHOR is who wrote it first. An edit by someone else is a log line, not a rewrite of the
            // record of origin — and a caller with no header would otherwise be recorded as "authoring-key".
            incoming.Author = existing.Author;

            // ⚠️ THE GROUPING SURVIVES A SAVE THAT DOES NOT MENTION IT. A spec cannot say "no groups" — it
            // either names some or says nothing — so a save with nothing named keeps the ones the routine is
            // already in rather than silently unfiled it. A caller that means to ungroup says so with
            // RemoveFromGroup, which is the verb for it.
            if (RoutineGroups.Names(incoming).Count == 0)
            {
                incoming.Groups.Clear();
                incoming.Groups.AddRange(RoutineGroups.NamesOf(existing));
            }

            incoming.Lastrunsuccess = existing.Lastrunsuccess;
            incoming.Lastrunmessages.Clear();
            incoming.Lastrunmessages.AddRange(existing.Lastrunmessages);

            if (incoming.Schedule == null)
                incoming.Schedule = new EPR.Schedule();

            incoming.Schedule.Lastruntime = existing.Schedule?.Lastruntime ?? string.Empty;
            incoming.Schedule.Nextruntime = existing.Schedule?.Nextruntime ?? string.Empty;
        }

        /// <summary>
        /// Move a routine between groups — the HTTP answer to the manager's AddToGroup/RemoveFromGroup.
        ///
        /// ⚠️ Its own verb, NOT part of a save. A save replaces the definition and carries the grouping
        /// forward; grouping is a separate act so that an edit cannot unfile a routine by accident, and so a
        /// caller that moves one is logged as moving one.
        /// </summary>
        public static Reply SetGroup(ESRoutineImpl routines, string id, IEnumerable<string> groups, bool remove, bool mayTouchLive)
        {
            if (string.IsNullOrWhiteSpace(id))
                return Fail(400, "There is no routine id to group.");

            EPR.Routine existing = Fetch(routines, id);

            if (existing == null)
                return Fail(404, $"There is no routine [{id}].");

            if (!existing.Draft && !mayTouchLive)
                return Fail(403, $"Routine [{id}] is live. Only the owner key may change a live routine's groups.");

            List<string> requested = (groups ?? Enumerable.Empty<string>())
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(RoutineGroups.Normalise)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (requested.Count == 0)
                return Fail(400, "No usable group names were given.");

            // ⚠️ The grouping is a filing decision about a routine the caller can already see, so either key
            // that can write a routine may do it: an agent filing its own draft under a name is not the
            // privilege escalation that enabling a routine is.
            //
            // One call per group name — the manager files a routine under one name at a time — so a caller
            // asking for two is told which one took rather than getting one answer for a pair it cannot see
            // into.
            
            List<string> failed = new List<string>();

            foreach (string name in requested)
            {
                EPR.GroupMembershipRequest request = new EPR.GroupMembershipRequest
                {
                    Clientid = Client(),
                    Timestamp = Stamp(),
                    Routineid = id
                };

                request.Groups.Add(RoutineGroups.Normalise(name));

                EPR.GroupMembershipReply reply = remove
                    ? routines.RemoveFromGroup(request, null).GetAwaiter().GetResult()
                    : routines.AddToGroup(request, null).GetAwaiter().GetResult();

                if (reply?.Status == null || !reply.Status.Success)
                    failed.Add($"{RoutineGroups.Normalise(name)}: {string.Join("; ", Messages(reply?.Status))}");
            }

            if (failed.Count > 0)
                return Fail(422, remove ? "The manager refused to remove it." : "The manager refused to file it.",
                            failed);

            EPR.Routine after = Fetch(routines, id);

            return new Reply
            {
                Status = 200,
                Body = new Dictionary<string, object>
                {
                    { "ok", true },
                    { "id", id },
                    { "groups", RoutineGroups.NamesOf(after).ToList() },
                    { "message", remove
                        ? "Removed from the group(s) asked for."
                        : "Filed under the group(s) asked for." }
                }
            };
        }
        #endregion

        /// <summary>
        /// The manager's own refusal messages; a bare fallback when it gave none. Called only where the status
        /// object is known to exist (every caller has just checked it), so no null dance is needed here.
        /// </summary>
        static IList<string> Messages(Fe.Proto.Clients.Status status)
        {
            if (status?.Messages != null && status.Messages.Count > 0)
                return status.Messages.ToList();

            return new List<string> { "The manager returned no reason" };
        }

        #region Enable / delete

        public static Reply SetEnabled(ESRoutineImpl routines, string id, bool enable)
        {
            EPR.Routine existing = Fetch(routines, id);

            if (existing == null)
                return Fail(404, $"There is no routine [{id}].");

            if (enable)
            {
                EPR.EnableRoutineReply reply = routines.EnableRoutine(
                    new EPR.EnableRoutineRequest
                    {
                        Clientid = Client(), Timestamp = Stamp(), Routineid = id
                    }, null).GetAwaiter().GetResult();

                if (reply?.Status == null || !reply.Status.Success)
                    return Fail(422, "The manager refused to enable it.",
                                Messages(reply.Status));
            }
            else
            {
                EPR.DisableRoutineReply reply = routines.DisableRoutine(
                    new EPR.DisableRoutineRequest
                    {
                        Clientid = Client(), Timestamp = Stamp(), Routineid = id
                    }, null).GetAwaiter().GetResult();

                if (reply?.Status == null || !reply.Status.Success)
                    return Fail(422, "The manager refused to disable it.",
                                Messages(reply.Status));
            }

            EPR.Routine after = Fetch(routines, id);

            return new Reply
            {
                Status = 200,
                Body = new Dictionary<string, object>
                {
                    { "ok", true },
                    { "id", id },
                    { "enabled", after?.Enabled ?? enable },
                    { "draft", after?.Draft ?? false },
                    { "nextRun", enable ? after?.Schedule?.Nextruntime ?? string.Empty : string.Empty },
                    { "message", enable
                        ? "Enabled. It will run on its schedule from now on."
                        : "Disabled. Nothing is scheduled for it until it is enabled again." }
                }
            };
        }

        public static Reply Delete(ESRoutineImpl routines, string id, bool mayTouchLive)
        {
            EPR.Routine existing = Fetch(routines, id);

            if (existing == null)
                return Fail(404, $"There is no routine [{id}].");

            if (!existing.Draft && !mayTouchLive)
                return Fail(403, $"Routine [{id}] is live. Only the owner key may delete a live routine.");

            EPR.DeleteRoutineReply reply = routines.DeleteRoutine(
                new EPR.DeleteRoutineRequest
                {
                    Clientid = Client(), Timestamp = Stamp(), Routineid = id
                }, null).GetAwaiter().GetResult();

            if (reply?.Status == null || !reply.Status.Success)
                return Fail(422, "The manager refused to delete it.",
                            Messages(reply.Status));

            Logging.Info($"Routine [{id}] deleted (was draft: {existing.Draft})");

            return new Reply
            {
                Status = 200,
                Body = new Dictionary<string, object>
                {
                    { "ok", true }, { "deleted", id }, { "wasDraft", existing.Draft }
                }
            };
        }

        #endregion

        #region Helpers

        internal static EPR.Routine Fetch(ESRoutineImpl routines, string id)
        {
            EPR.GetRoutineReply reply = routines.GetRoutine(
                new EPR.GetRoutineRequest { Clientid = Client(), Timestamp = Stamp(), Routineid = id },
                null).GetAwaiter().GetResult();

            return reply?.Status != null && reply.Status.Success ? reply.Routine : null;
        }

        /// <summary>The compiled routine as JSON, for a dry run to show exactly what would be stored.</summary>
        static IDictionary<string, object> RoutineJsonRoutine(EPR.Routine routine)
        {
            List<object> tasks = new List<object>();

            foreach (EPR.RoutineTask task in routine.Tasks)
            {
                ConfigPair[] pairs = task.Parameters?.Pairs.ToArray() ?? new ConfigPair[0];

                tasks.Add(new Dictionary<string, object>
                {
                    { "taskid", task.Taskid },
                    { "command", task.Command },
                    { "parameters", pairs.ToDictionary(p => p.Key, p => p.Value ?? string.Empty) }
                });
            }

            return new Dictionary<string, object>
            {
                { "id", routine.Routineid },
                { "name", routine.Routinename },
                { "description", routine.Description },
                { "enabled", routine.Enabled },
                { "draft", routine.Draft },
                { "triggerMode", string.IsNullOrWhiteSpace(routine.Triggermode) ? "schedule" : routine.Triggermode },
                { "cron", routine.Schedule?.Cron ?? string.Empty },
                { "notifyOnFail", routine.Notifyonfail },
                { "author", routine.Author },
                { "groups", RoutineGroups.NamesOf(routine).ToList() },
                { "tasks", tasks }
            };
        }

        #endregion
    }
}
