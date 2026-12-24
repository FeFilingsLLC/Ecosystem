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

            // ⚠️ A group the manager has not seen is a WARNING, not a refusal: the first routine filed into a
            // new group is how that group comes into being, so the name is filed here and the consoles offer
            // it from now on. A name the manager already knows needs no note at all.
            if (!string.IsNullOrWhiteSpace(routine.Group) && !RoutineGroups.IsKnown(routine.Group))
            {
                routine.Group = routine.Group.Trim();

                if (RoutineGroups.Add(routine.Group))
                    warnings.Add($"Group [{routine.Group}] was not one of the manager's — this routine is its "
                                 + "first member, so it is filed and will be offered from now on.");
                else
                    warnings.Add($"Group [{routine.Group}] is filed on the routine but could NOT be added to "
                                 + $"{RoutineGroups.FILE_NAME}, so the consoles will not offer it until the "
                                 + "owner adds it by hand.");
            }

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
        /// `group` joins that list: see the note inside.
        ///
        /// Internal so the tests can pin it: a rule only one side of the assembly can reach is a rule nobody
        /// pins, and this one is the reason a spec save cannot un-file a routine.
        /// </summary>
        internal static void CarryForward(EPR.Routine existing, EPR.Routine incoming)
        {
            // ⚠️ THE STATE IS THE OWNER'S, NOT THE CALLER'S. An update is an edit of the DEFINITION; it must not
            // also unschedule a live routine or re-open a draft. Only /enable and /disable move that flag — so a
            // save by the owner key leaves a live routine live, and a save of a draft leaves it a draft. (The
            // first version forced draft=true, which meant editing a running routine silently stopped it.)
            incoming.Enabled = existing.Enabled;
            incoming.Draft = existing.Draft;

            CarryGroupForward(existing, incoming);

            // The AUTHOR is who wrote it first. An edit by someone else is a log line, not a rewrite of the
            // record of origin — and a caller with no header would otherwise be recorded as "authoring-key".
            incoming.Author = existing.Author;
            incoming.Lastrunsuccess = existing.Lastrunsuccess;
            incoming.Lastrunmessages.Clear();
            incoming.Lastrunmessages.AddRange(existing.Lastrunmessages);

            if (incoming.Schedule == null)
                incoming.Schedule = new EPR.Schedule();

            incoming.Schedule.Lastruntime = existing.Schedule?.Lastruntime ?? string.Empty;
            incoming.Schedule.Nextruntime = existing.Schedule?.Nextruntime ?? string.Empty;
        }

        /// <summary>
        /// ⚠️ THE GROUP SURVIVES A WRITE THAT DID NOT MENTION IT — the whole rule, in one place.
        ///
        /// A group is a filing label the CALLER did not choose to send: a spec with no "group" key, or a client
        /// built before the field existed, both arrive with an empty one. Overwriting the stored routine with
        /// that would quietly un-file a routine nobody decided to move — the same mistake `notifyOnFail`,
        /// `maxConcurrent` and `draft` already made on this estate.
        ///
        /// Taking a routine OUT of its group is therefore a decision, not an omission: `SetRoutineGroup` with
        /// an empty name is the only thing that does it. An unconditional overwrite here would be the one way a
        /// routine could lose its filing without anyone deciding to.
        ///
        /// ⚠️ Applied by EVERY write path that replaces a stored routine, not only this one: the manager's own
        /// gRPC `UpdateRoutine` stores a caller's payload directly and calls this too. A rule that only covers
        /// the spec path is a rule a client can go around.
        ///
        /// Internal so the tests can pin it, for the same reason `CarryForward` is.
        /// </summary>
        internal static void CarryGroupForward(EPR.Routine existing, EPR.Routine incoming)
        {
            if (existing == null || incoming == null)
                return;

            if (string.IsNullOrWhiteSpace(incoming.Group))
                incoming.Group = existing.Group ?? string.Empty;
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

            // ⚠️ RETIRE THE GROUP WHEN THIS WAS ITS LAST ROUTINE. A group is offered because something is filed
            // in it, so a delete that empties one has to say so or `GET /groups` keeps offering a group with
            // nothing in it forever. Only an emptied name is touched (see RoutineGroups.RetireIfEmpty), and a
            // name another routine still uses is left exactly as it was.
            bool retired = RetireGroupIfEmptied(routines, existing);

            Dictionary<string, object> body = new Dictionary<string, object>
            {
                { "ok", true }, { "deleted", id }, { "wasDraft", existing.Draft }
            };

            if (retired)
                body["groupRetired"] = existing.Group.Trim();

            return new Reply { Status = 200, Body = body };
        }

        #endregion

        #region Helpers

        /// <summary>
        /// Retire the group the deleted routine was filed in, when nothing else is filed in it any more.
        ///
        /// ⚠️ The deleted routine is already gone, so the member list read here is the estate AFTER the delete
        /// — which is exactly the question the rule needs answered.
        ///
        /// ⚠️ A failure here NEVER fails the delete. The routine is gone and the caller is told so; the group
        /// list being one name too long is a warning in the reply and a line in the log, not a reason to claim
        /// the routine still exists.
        /// </summary>
        static bool RetireGroupIfEmptied(ESRoutineImpl routines, EPR.Routine deleted)
        {
            string group = (deleted?.Group ?? string.Empty).Trim();

            if (group.Length == 0)
                return false;

            try
            {
                // The manager's own id list, then each surviving routine's filing — no second list of what
                // exists, so the answer is the one a console would get from the same surface.
                EPR.RoutineIdListReply listing = routines.GetRoutineIds(
                    new EPR.RoutineIdListRequest { Clientid = Client(), Timestamp = Stamp() }, null)
                    .GetAwaiter().GetResult();

                if (listing?.Status == null || !listing.Status.Success)
                {
                    Logging.Warn($"Could not list routines after deleting [{deleted.Routineid}]: the group "
                                 + $"[{group}] may be offered although nothing is filed in it");

                    return false;
                }

                List<string> members = new List<string>();

                foreach (string id in listing.Routineids)
                {
                    EPR.Routine survivor = Fetch(routines, id);

                    if (survivor != null)
                        members.Add(survivor.Group);
                }

                return RoutineGroups.RetireIfEmpty(group, members);
            }
            catch (Exception exc)
            {
                Logging.Warn($"Retiring the empty group [{group}] failed; the delete itself is done", exc);

                return false;
            }
        }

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

                // A dry run shows the group too: it is part of what would be stored, and a caller filing
                // several routines into one group wants to see it before anything is written.
                { "group", routine.Group ?? string.Empty },
                { "tasks", tasks }
            };
        }

        #endregion
    }
}
