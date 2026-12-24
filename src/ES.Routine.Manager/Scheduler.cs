using ES.Routine.Interfaces;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using EPR = ES.Proto.Routine;

namespace ES.Routine.Manager
{
    public partial class ESRoutineImpl
    {
        #region Members
        BackgroundWorker _routineExecutor = new BackgroundWorker();

        /// <summary>
        /// How many runs the fan-out join looks at in one sweep. ⚠️ A ceiling on a LISTING, not a limit on the
        /// estate: the store prunes its own runs, and the sweep only cares about the parked ones.
        /// </summary>
        const int JOIN_SWEEP_LIMIT = 500;
        Dictionary<string, DateTime> _lastRunTimes = new Dictionary<string, DateTime>();

        object _concurrencyLock = new object();
        #endregion

        #region Properties

        #endregion

        #region Methods
        private bool InitializeScheduler()
        {
            try
            {
                _routineExecutor.DoWork += RoutineExecutor_DoWork;
                _routineExecutor.RunWorkerAsync();

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Initialize scheduler failed", exc);

                return false;
            }
        }
        private Dictionary<string, BackgroundWorker> _routineWorkers = new Dictionary<string, BackgroundWorker>();
        private void RoutineExecutor_DoWork(object sender, DoWorkEventArgs e)
        {
            Logging.Info("Starting routine scheduler loop");
            while (true)
            {
                try
                {
                    foreach (var routine in _routines.Values)
                    {
                        // Not an enabled routine, skip it
                        if (!routine.Enabled)
                            continue;

                        // Get next run time for this routine, if we don't have one already calculate it
                        bool hasNextRunTime = false;
                        lock (_concurrencyLock)
                        {
                            // Triggered-only routines may have no schedule object at all; reading
                            // Nextruntime through a null schedule aborts the scheduler pass before
                            // any later routine (such as the scheduled intake) is considered.
                            if (routine.Schedule == null)
                                routine.Schedule = new EPR.Schedule();

                            hasNextRunTime = !string.IsNullOrEmpty(routine.Schedule.Nextruntime);
                        }

                        // Attempt to find next run time
                        DateTime nextRunTime = DateTime.MinValue;
                        if (!hasNextRunTime && !FindNextRunTime(routine, out nextRunTime))
                        {
                            Logging.Warn($"Unable to find next run time for routine {routine.Routineid}. Skipping execution.");

                            continue;
                        }

                        // Retrieve next run time from cache
                        lock (_concurrencyLock)
                            nextRunTime = DateTime.Parse(routine.Schedule.Nextruntime);

                        // Check if it's time to run the routine
                        if (DateTime.Now >= nextRunTime)
                        {
                            if (!RunsOnSchedule(routine))
                            {
                                // A routine that is only triggered must never fire on
                                // its own, however its schedule was left.
                                lock (_concurrencyLock)
                                {
                                    _lastRunTimes[routine.Routineid] = DateTime.Now;
                                    routine.Schedule.Nextruntime = string.Empty;
                                }

                                continue;
                            }

                            // Queue a run rather than executing here. The run is
                            // written down before it starts, so it survives this
                            // process dying, and a cron fire and a trigger then take
                            // exactly the same path to execution.
                            if (RoutineAllowsAnotherRun(routine))
                            {
                                // Not a null-conditional call: an out parameter cannot
                                // be assigned by a call that did not happen.
                                EPR.RoutineRun queued = null;
                                string queueError = null;

                                if (_runs == null)
                                    queueError = "the run store is not available";
                                else
                                    queued = _runs.Create(routine.Routineid, null, RunStore.ORIGIN_SCHEDULE, null, out queueError);

                                if (queued == null)
                                    Logging.Error($"Could not queue a scheduled run of routine {routine.Routineid}: {queueError}");
                                else
                                    Logging.Info($"Queued scheduled run {queued.Runid} of routine {routine.Routineid}");
                            }
                            else
                                Logging.Info($"Routine {routine.Routineid} is already at its concurrency limit; skipping this scheduled run");

                            // Update last run time and remove next run time to force recalculation on the next loop
                            lock (_concurrencyLock)
                            {
                                _lastRunTimes[routine.Routineid] = DateTime.Now;
                                routine.Schedule.Nextruntime = string.Empty;
                            }
                        }

                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error executing routines: {ex.Message}");
                }

                // Resolve any fan-out whose children have all finished. A SWEEP rather than a
                // signal on completion: runs execute on their own workers, so a parent may not even have
                // parked before its fastest child finishes — and after a restart nothing remembers who
                // finished when. Reading the persisted runs answers the only question that matters:
                // are they all done?
                SweepJoins();

                // Start any runs that are due (a trigger, or a cron fire queued
                // above). This is the single place a run begins.
                TryDriveRuns();

                // Sleep for a short interval before checking again
                System.Threading.Thread.Sleep(1000);
            }
        }

        /// <summary>
        /// Execute one RUN of a routine, resuming at the step it stopped on.
        ///
        /// The run carries its own tape. That is what lets a triggered run work on
        /// its own payload while the stored routine stays untouched: two runs of one
        /// routine cannot see or overwrite each other's values.
        /// </summary>
        private bool ExecuteRun(EPR.Routine routine, EPR.RoutineRun run)
        {
            try
            {
                // Load all routine task handlers from
                //  class registry
                var handlers = ClassRegistry.GetAllInstances<IRoutineTaskHandler>();

                // The tape: this run's values, started from its payload by the
                // store and added to by each task below.
                Configuration tape = run.Tape ?? new Configuration();
                RunTape.Put(tape, "RunId", run.Runid);

                run.State = RunStore.STATE_RUNNING;
                run.Startedtime = run.Startedtime ?? Proto.Utilities.Now();

                SaveRun(run);

                for (int index = run.Stepindex; index < routine.Tasks.Count; index++)
                {
                    EPR.RoutineTask task = routine.Tasks[index];

                    Logging.Info($"Run {run.Runid}: step {index + 1}/{routine.Tasks.Count} |{task.Command}| for routine {routine.Routineid}");

                    // Put this step's parameters onto the tape. Later steps see it, which is how one step
                    // consumes what an earlier one wrote — and ⚠️ it REPLACES rather than appends, so a name
                    // two steps share keeps one value and the newest wins. Appending made the tape a log of
                    // every name every step had ever used, with "what does this name mean here" depending on
                    // whether the handler read the first match or the last (see RunTape).
                    RunTape.PutAll(tape, task.Parameters.Pairs);

                    string commandId = task.Command.Split(' ').FirstOrDefault();
                    // TaskCommandIds.Matches, not .Equals: a step written before a rename still has to find its handler.
                    var handler = handlers.FirstOrDefault(h => TaskCommandIds.Matches(h.TaskCommandId, commandId));

                    if (handler == null)
                    {
                        return FailRun(routine, run, $"No handler found for task |{task.Command}|");
                    }

                    // What the handler had said about itself BEFORE this step ran. A step
                    // that fails may leave its own reason on the tape, and only its own
                    // counts: without this, a message from an earlier successful step
                    // ("Harness operation complete") gets appended to a later failure and
                    // tells the operator the opposite of what happened.
                    string reasonBefore = TapeValue(tape, RUN_MESSAGE_PARAM);

                    if (!handler.ExecuteTask(task.Command, tape))
                    {
                        string reasonAfter = TapeValue(tape, RUN_MESSAGE_PARAM);

                        return FailRun(routine, run, $"Task |{task.Command}| failed",
                                       string.Equals(reasonBefore, reasonAfter, StringComparison.Ordinal)
                                           ? null
                                           : reasonAfter);
                    }

                    // A step may decide the REST OF THE RUN is not worth doing — nothing changed, so there is
                    // nothing to do. ⚠️ It is not a failure and it is not a pause: `false` means the routine was
                    // wrong or the work failed, IRoutinePause means come back later, and this means there is
                    // nothing to do, which is an answer. The run ends here, with its own state and its own line
                    // in the history — a routine that quietly did nothing for a week must not look like one
                    // that is working.
                    if (handler is IRoutineSkip skip
                        && skip.TryGetSkip(task.Command, tape, out string skipNote))
                    {
                        return SkipRun(routine, run, index, skipNote);
                    }

                    // A step may ask for OTHER RUNS and then wait for them: the same work once per
                    // item. ⚠️ Unlike a dispatch, the parent STAYS ALIVE — something after this step reads
                    // what the children produced, which is how a routine ends up with one digest instead of N
                    // runs nobody aggregates. The runner starts them here; the handler parks the run below;
                    // SweepJoins writes their results back and wakes it.
                    if (handler is IRoutineFanOut fanOut
                        && fanOut.TryGetChildren(task.Command, tape, out IList<RoutineDispatchRequest> children)
                        && children.Count > 0)
                    {
                        if (!StartChildren(routine, run, children))
                            return false;   // StartChildren has already failed the run, with the reason
                    }

                    // Saved after every step, so a run that dies part-way is readable
                    // and knows which step it reached.
                    run.Stepindex = index + 1;
                    run.Messages.Add($"Step {index + 1} of {routine.Tasks.Count} ({task.Command}) completed");

                    SaveRun(run);

                    // A step may hand the work to another routine instead of doing it. The
                    // decision has been made and what follows belongs to the routine that
                    // was started, so this run ends here — one rule, no flag.
                    if (handler is IRoutineDispatch router
                        && router.TryGetDispatches(task.Command, tape, out IList<RoutineDispatchRequest> dispatches)
                        && dispatches.Count > 0)
                    {
                        return DispatchRun(routine, run, dispatches);
                    }

                    // A step need not finish its work in one pass. One that does not
                    // implements IRoutinePause and names the moment the run should start
                    // again; the run parks in `waiting` and the scheduler starts it when
                    // that moment passes. Everything it has gathered is on the tape, and
                    // the step cursor is already past this step, so resuming is the same
                    // loop continuing rather than a special case.
                    if (handler is IRoutinePause pause
                        && pause.TryGetResumeAt(task.Command, tape, DateTime.UtcNow, out DateTime resumeAt, out string pauseNote))
                    {
                        run.State = RunStore.STATE_WAITING;

                        // Through the shared helper: it is the one place that knows the
                        // Unixtime field carries ticks, and the store compares in the same unit.
                        run.Wakeat = Proto.Utilities.At(resumeAt);
                        run.Messages.Add(pauseNote);

                        SaveRun(run);

                        Logging.Info($"Run {run.Runid} is waiting until {resumeAt:yyyy-MM-dd HH:mm:ss} UTC ({pauseNote})");

                        // Deliberately not RecordRun: the routine's last-run summary is about
                        // finished work, and this run has not finished.
                        return true;
                    }
                }

                run.State = RunStore.STATE_DONE;
                run.Finishedtime = Proto.Utilities.Now();

                // A finished run has no wake time. Leaving one set says "this will start
                // again then", which is not true of a run that is over.
                run.Wakeat = null;

                run.Messages.Add($"Completed {routine.Tasks.Count} task(s)");

                SaveRun(run);

                RecordRun(routine, true, $"Run {run.Runid} completed {routine.Tasks.Count} task(s)");

                return true;
            }
            catch (Exception ex)
            {
                Logging.Error($"Error executing run {run.Runid} of routine {routine.Routineid}: {ex.Message}");

                return FailRun(routine, run, ex.Message);
            }
        }

        /// <summary>
        /// End a run because a step decided there was nothing to do.
        ///
        /// ⚠️ `skipped`, not `done`, and not `failed`. The state has to carry the distinction: this run did what
        /// it needed to do, and what it needed to do was nothing. Its history says so in words as well, because
        /// the owner reads the messages when the state surprises them.
        /// </summary>
        private bool SkipRun(EPR.Routine routine, EPR.RoutineRun run, int index, string note)
        {
            run.State = RunStore.STATE_SKIPPED;
            run.Finishedtime = Proto.Utilities.Now();
            run.Stepindex = index + 1;

            // A finished run has no wake time. Leaving one set says "this will start again then", which is not
            // true of a run that is over.
            run.Wakeat = null;

            run.Messages.Add(string.IsNullOrWhiteSpace(note) ? "Skipped the rest of the run" : note);

            int remaining = routine.Tasks.Count - (index + 1);

            if (remaining > 0)
                run.Messages.Add($"Skipped {remaining} remaining task(s)");

            SaveRun(run);

            // A skip is a SUCCESS for the routine's own summary — the routine did the right thing — while the
            // run's state keeps the "nothing to do" part visible.
            RecordRun(routine, true, $"Run {run.Runid} skipped after step {index + 1} of {routine.Tasks.Count}");

            Logging.Info($"Run {run.Runid} skipped after step {index + 1}/{routine.Tasks.Count}: {note}");

            return true;
        }

        /// <summary>
        /// Start one run per item, and record their ids on the parent's tape.
        ///
        /// ⚠️ The child's values are what the step named PLUS two links the runner adds: which run asked for it,
        /// and which item it is. That is a deliberate exception to "the values that travel stay exactly the ones
        /// the step named" (see DispatchRun) — the join has to read the link, and the alternative is a new field
        /// on every run record for two strings. It is useful to the child too: a per-item notification can say
        /// which item it is about.
        ///
        /// Everything asked for is started, or NOTHING is: a list with one unnameable routine starts no runs, so
        /// a half-started fan-out — which the join would then wait on for ever — cannot happen.
        /// </summary>
        private bool StartChildren(EPR.Routine routine, EPR.RoutineRun parent, IList<RoutineDispatchRequest> requests)
        {
            List<KeyValuePair<EPR.Routine, RoutineDispatchRequest>> resolved = new List<KeyValuePair<EPR.Routine, RoutineDispatchRequest>>();
            List<string> unknown = new List<string>();

            foreach (RoutineDispatchRequest request in requests)
            {
                EPR.Routine target = FindRoutine(request.Routine);

                if (target == null)
                    unknown.Add(request.Routine);
                else
                    resolved.Add(new KeyValuePair<EPR.Routine, RoutineDispatchRequest>(target, request));
            }

            if (unknown.Count > 0)
            {
                string known = string.Join(", ", _routines.Values.Select(r => r.Routinename).Take(8));

                FailRun(routine, parent, $"Nothing to repeat over for [{string.Join(", ", unknown)}]"
                                         + (string.IsNullOrWhiteSpace(known) ? string.Empty : $". Routines that exist: {known}"));

                return false;
            }

            // ⚠️ A routine cannot repeat ITSELF while holding its own concurrency slot: this run waits for the
            // children, and with one slot they can never start. Refused with the reason rather than deadlocked —
            // a fan-out that never finishes is worse than one that never starts.
            foreach (KeyValuePair<EPR.Routine, RoutineDispatchRequest> pair in resolved)
            {
                if (string.Equals(pair.Key.Routineid, routine.Routineid, StringComparison.OrdinalIgnoreCase)
                    && pair.Key.Maxconcurrent <= 1)
                {
                    FailRun(routine, parent, $"[{pair.Key.Routinename}] cannot repeat itself: this run holds its own "
                                             + $"concurrency slot while it waits for the child runs, and its "
                                             + $"{nameof(EPR.Routine.Maxconcurrent)} is {pair.Key.Maxconcurrent}. Use "
                                             + "a different routine for the item, or raise that routine's limit.");

                    return false;
                }
            }

            // The ceiling a route chain already uses: a fan-out inside a fan-out inside a fan-out is how a routine
            // becomes a tree nobody planned, and the ceiling is what stops that unattended.
            int hops = parent.Hops + 1;

            if (hops > MaxRouteHops())
            {
                FailRun(routine, parent, $"This run is already {parent.Hops} hop(s) from the run that started it, "
                                         + $"which reaches the {MaxRouteHops()} ceiling ({MAX_ROUTE_HOPS_KEY}). "
                                         + "Use Route for a chain of different routines, or ForEach for a list — "
                                         + "not both, nested.");

                return false;
            }

            string carry = TapeValue(parent.Tape, FanOutTape.CARRY_PARAM);

            if (string.IsNullOrWhiteSpace(carry))
                carry = FanOutTape.DEFAULT_CARRY;

            List<string> ids = new List<string>();
            List<string> started = new List<string>();

            foreach (KeyValuePair<EPR.Routine, RoutineDispatchRequest> pair in resolved)
            {
                Configuration payload = pair.Value.Payload ?? new Configuration();

                string item = RunTape.Get(payload, carry);

                RunTape.Put(payload, FanOutTape.PARENT_RUN_KEY, parent.Runid);
                RunTape.Put(payload, FanOutTape.PARENT_ITEM_KEY, item);

                EPR.RoutineRun child = _runs.Create(pair.Key.Routineid, payload, RunStore.ORIGIN_FANOUT, null,
                                                    out string error, hops);

                if (child == null)
                {
                    FailRun(routine, parent, $"Could not start [{pair.Key.Routinename}] for item [{item}]: {error}");

                    return false;
                }

                child.Messages.Add($"Started by routine [{routine.Routinename}] run [{parent.Runid}] for "
                                   + $"{(string.IsNullOrWhiteSpace(pair.Value.Reason) ? $"item [{item}]" : pair.Value.Reason)}");

                SaveRun(child);

                ids.Add(child.Runid);
                started.Add($"{pair.Key.Routinename} [{child.Runid}]");

                Logging.Info($"Run {parent.Runid} started child run {child.Runid} of [{pair.Key.Routinename}] for item [{item}]");
            }

            RunTape.Put(parent.Tape, FanOutTape.RUN_IDS_KEY, string.Join(",", ids));
            parent.Messages.Add($"Started {ids.Count} child run(s): {string.Join(", ", started)}");

            SaveRun(parent);

            return true;
        }

        /// <summary>
        /// Wake (or fail) every parked run whose children have all finished.
        ///
        /// ⚠️ A poll, not a signal. Runs execute on their own workers, so a parent may not even have parked
        /// before its fastest child finishes; and after a restart nothing remembers who finished when. Reading
        /// the persisted runs answers the only question that matters — are they all done? — and the sweep is
        /// safe to repeat, which is what makes it survive both.
        /// </summary>
        private void SweepJoins()
        {
            if (_runs == null)
                return;

            List<EPR.RoutineRun> runs;

            try
            {
                // A ceiling on a listing, not a limit on the estate: the store prunes its runs.
                runs = _runs.List(null, JOIN_SWEEP_LIMIT);
            }
            catch (Exception exc)
            {
                Logging.Error("Could not list runs to resolve a fan-out", exc);

                return;
            }

            foreach (EPR.RoutineRun parent in runs)
            {
                if (!string.Equals(parent.State, RunStore.STATE_WAITING, StringComparison.OrdinalIgnoreCase))
                    continue;

                string ids = RunTape.Get(parent.Tape, FanOutTape.RUN_IDS_KEY);

                if (string.IsNullOrWhiteSpace(ids))
                    continue;

                try
                {
                    ResolveJoin(parent, ids);
                }
                catch (Exception exc)
                {
                    // ⚠️ One bad parent must not stop the sweep for every other parked run.
                    Logging.Error($"Could not resolve the child runs of run {parent.Runid}", exc);
                }
            }
        }

        /// <summary>
        /// Write the children's results onto the parent's tape and let it go on — or fail it, when the step said
        /// a child that did not finish cleanly should stop the routine.
        ///
        /// ⚠️ The block is BUILT from the children every time, never appended to, so sweeping twice cannot
        /// produce two copies of anything.
        /// </summary>
        private void ResolveJoin(EPR.RoutineRun parent, string ids)
        {
            List<string> childIds = new List<string>();

            foreach (string part in ids.Split(','))
            {
                string id = part.Trim();

                if (id.Length > 0)
                    childIds.Add(id);
            }

            if (childIds.Count == 0)
                return;

            List<EPR.RoutineRun> children = new List<EPR.RoutineRun>();

            foreach (string childId in childIds)
            {
                EPR.RoutineRun child = _runs.Get(childId);

                if (child == null)
                {
                    // ⚠️ A child the store no longer has counts as FINISHED and is reported as MISSING: waiting
                    // for a run that is gone is waiting for ever, and the parent could never make progress. It is
                    // named in the results, so it is not a silent hole either.
                    children.Add(null);

                    continue;
                }

                if (RunStore.IsInFlight(child))
                    return;   // still going — nothing to decide yet

                children.Add(child);
            }

            string resultKey = TapeValue(parent.Tape, FanOutTape.RESULT_KEY_PARAM);

            if (string.IsNullOrWhiteSpace(resultKey))
                resultKey = FanOutTape.DEFAULT_RESULT_KEY;

            // The runs become plain outcomes first, so the rules about what the block says live in FanOutJoin
            // where they can be exercised without standing up a run store.
            List<ChildOutcome> outcomes = new List<ChildOutcome>();

            for (int index = 0; index < children.Count; index++)
            {
                EPR.RoutineRun child = children[index];

                if (child == null)
                {
                    outcomes.Add(new ChildOutcome() { Missing = true });

                    continue;
                }

                outcomes.Add(new ChildOutcome()
                {
                    Item = TapeValue(child.Tape, FanOutTape.PARENT_ITEM_KEY),
                    State = child.State,
                    Result = TapeValue(child.Tape, resultKey),
                    Reason = TapeValue(child.Tape, RUN_MESSAGE_PARAM),
                    Fallback = LastMessage(child)
                });
            }

            RunTape.Put(parent.Tape, FanOutTape.RESULTS_KEY, FanOutJoin.Build(outcomes, out int failed));
            RunTape.Put(parent.Tape, FanOutTape.FAILED_COUNT_KEY, FanOutJoin.Count(failed));

            string summary = FanOutJoin.Summary(outcomes, failed);

            parent.Messages.Add(summary);

            // Stop, if the step asked for it. ⚠️ Checked HERE because the step itself has already finished: the
            // run was parked, and the join is the only thing that knows how the children turned out.
            string onFailure = TapeValue(parent.Tape, FanOutTape.ONFAILURE_PARAM);

            if (FanOutJoin.ShouldStop(onFailure, failed))
            {
                EPR.Routine routine = null;

                lock (_concurrencyLock)
                    _routines.TryGetValue(parent.Routineid, out routine);

                if (routine != null)
                    FailRun(routine, parent, $"child run(s) did not finish cleanly: {summary}");

                return;
            }

            // ⚠️ QUEUED rather than Wake: a woken run stays `waiting` until the scheduler's next pass reaches it,
            // and this sweep runs every second — so it would add its summary again and again. A queued run is not
            // swept, so the join happens exactly once.
            parent.State = RunStore.STATE_QUEUED;
            parent.Wakeat = null;

            SaveRun(parent);

            Logging.Info($"Run {parent.Runid} can go on: {summary}");
        }

        /// <summary>The last thing said on a run's history — the fallback when a failed child left no reason of
        /// its own on the tape.</summary>
        private static string LastMessage(EPR.RoutineRun run)
        {
            if (run.Messages == null || run.Messages.Count == 0)
                return "no reason recorded";

            return FanOutJoin.OneLine(run.Messages[run.Messages.Count - 1]);
        }

        /// <summary>
        /// Start the routines a step asked for, and finish this run.
        ///
        /// The targets are resolved before anything starts: a route list with one
        /// mis-typed name should start nothing rather than half a chain, and the failure
        /// names what it could not find and what does exist, because "no such routine" on
        /// its own tells an operator nothing they can act on.
        /// </summary>
        private bool DispatchRun(EPR.Routine routine, EPR.RoutineRun run, IList<RoutineDispatchRequest> dispatches)
        {
            List<KeyValuePair<EPR.Routine, RoutineDispatchRequest>> resolved = new List<KeyValuePair<EPR.Routine, RoutineDispatchRequest>>();
            List<string> unknown = new List<string>();

            foreach (RoutineDispatchRequest dispatch in dispatches)
            {
                EPR.Routine target = FindRoutine(dispatch.Routine);

                if (target == null)
                    unknown.Add(dispatch.Routine);
                else
                    resolved.Add(new KeyValuePair<EPR.Routine, RoutineDispatchRequest>(target, dispatch));
            }

            if (unknown.Count > 0)
            {
                string known = string.Join(", ", _routines.Values.Select(r => r.Routinename).Take(8));

                return FailRun(routine, run, $"Nothing to route to for [{string.Join(", ", unknown)}]"
                                             + (string.IsNullOrWhiteSpace(known) ? string.Empty : $". Routines that exist: {known}"));
            }

            int hops = run.Hops + 1;

            if (hops > MaxRouteHops())
            {
                return FailRun(routine, run, $"This run has already been routed {run.Hops} time(s), which reaches the "
                                             + $"{MaxRouteHops()} hop ceiling ({MAX_ROUTE_HOPS_KEY}). A route that leads "
                                             + "back to the routine it came from is the usual cause, and the run stops "
                                             + "here precisely so the loop does not run unattended.");
            }

            List<string> started = new List<string>();

            foreach (KeyValuePair<EPR.Routine, RoutineDispatchRequest> pair in resolved)
            {
                EPR.RoutineRun next = _runs.Create(pair.Key.Routineid, pair.Value.Payload, RunStore.ORIGIN_ROUTE, null, out string error, hops);

                if (next == null)
                    return FailRun(routine, run, $"Could not start [{pair.Key.Routinename}]: {error}");

                // Where it came from lives on the run, not in the payload: the values that
                // travel stay exactly the ones the step named.
                next.Messages.Add($"Routed from routine [{routine.Routinename}] run [{run.Runid}]");

                SaveRun(next);

                started.Add($"{pair.Key.Routinename} [{next.Runid}]");

                Logging.Info($"Run {run.Runid} routed to [{pair.Key.Routinename}] as run [{next.Runid}] — {pair.Value.Reason}");
            }

            run.State = RunStore.STATE_DONE;
            run.Finishedtime = Proto.Utilities.Now();
            run.Wakeat = null;
            run.Messages.Add($"Routed to {string.Join(", ", started)}");

            SaveRun(run);

            RecordRun(routine, true, $"Run {run.Runid} routed to {string.Join(", ", started)}");

            return true;
        }

        /// <summary>A routine by name first, then by id — both case-insensitive, because a
        /// value an operator types is a name and a value a program writes is usually an id.</summary>
        private EPR.Routine FindRoutine(string nameOrId)
        {
            if (string.IsNullOrWhiteSpace(nameOrId))
                return null;

            string wanted = nameOrId.Trim();

            lock (_concurrencyLock)
            {
                EPR.Routine byId;

                if (_routines.TryGetValue(wanted, out byId))
                    return byId;

                return _routines.Values.FirstOrDefault(
                    r => string.Equals(r.Routinename, wanted, StringComparison.OrdinalIgnoreCase));
            }
        }

        /// <summary>
        /// Record a failed run and stop it. The tape is left as it stood, so what the
        /// run had assembled before it broke is still there to look at.
        /// </summary>
        private bool FailRun(EPR.Routine routine, EPR.RoutineRun run, string reason, string handlerReason = null)
        {
            // A task handler can return only true or false, so a handler that knows why it
            // failed leaves the reason on the tape under "RunMessage" — a convention, not a
            // reference: handlers are loaded from the class registry and this project does
            // not (and should not) know their types. The caller passes it in, having
            // checked that the failing step is the one that wrote it.
            if (!string.IsNullOrWhiteSpace(handlerReason) && !reason.Contains(handlerReason))
                reason = $"{reason} — {handlerReason.Trim()}";

            run.State = RunStore.STATE_FAILED;
            run.Finishedtime = Proto.Utilities.Now();
            run.Messages.Add($"Failed: {reason}");

            SaveRun(run);

            Logging.Warn($"Run {run.Runid} of routine {routine.Routineid} failed at step {run.Stepindex}: {reason}");

            RecordRun(routine, false, $"Run {run.Runid} failed: {reason}");

            // ⚠️ Told LAST, after the failure is recorded and about to be returned. The verdict is a fact the
            // runner already holds; whether a message reaches a person is a separate fact that depends on a
            // mailbox, a webhook and a network. Telling someone can never change the outcome of the run it
            // describes — see TellSomeoneItFailed, which swallows everything for the same reason.
            TellSomeoneItFailed(routine, run, reason);

            return false;
        }

        /// <summary>
        /// Tell the person a routine names for failures (<c>Routine.notifyonfail</c>), through the Notify handler
        /// — found by COMMAND ID in the class registry, exactly the way a step finds its handler, so this project
        /// still names no handler type and references none.
        ///
        /// ⚠️ Why the RUNNER tells them. A step that STOPS a run already reaches a person itself (a Guard does),
        /// because it is the last step that runs. A step that merely FAILS has no such chance: whatever follows
        /// it never runs, so before this the only trace was the runs list — the shape of a routine that has
        /// quietly stopped working. The runner is the one place every failure passes through, so the telling is
        /// done once, here, for every handler there is.
        ///
        /// ⚠️ Everything is swallowed and only logged. Not reaching a person must never change the verdict — an
        /// exception here would not just lose the message, it would abandon the run's own bookkeeping.
        /// </summary>
        private void TellSomeoneItFailed(EPR.Routine routine, EPR.RoutineRun run, string reason)
        {
            try
            {
                if (routine == null || !RunFailureNotice.ShouldSend(routine.Notifyonfail))
                    return;

                var notify = ClassRegistry.GetAllInstances<IRoutineTaskHandler>()
                    .FirstOrDefault(h => string.Equals(h.TaskCommandId, RoutineNotify.COMMAND_ID,
                                                       StringComparison.OrdinalIgnoreCase));

                if (notify == null)
                {
                    Logging.Warn($"Routine [{routine.Routinename}] names NotifyOnFail [{routine.Notifyonfail}] "
                                 + "but no Notify handler is registered — nothing was sent");

                    return;
                }

                Configuration tape = new Configuration();

                RunTape.Put(tape, RoutineNotify.TARGET_PARAM, routine.Notifyonfail);
                RunTape.Put(tape, RoutineNotify.MESSAGE_PARAM, RunFailureNotice.Compose(routine, run, reason));

                if (!notify.ExecuteTask($"{RoutineNotify.COMMAND_ID} {RoutineNotify.SEND_ARG}", tape))
                    Logging.Warn($"Routine [{routine.Routinename}] could not tell [{routine.Notifyonfail}] "
                                 + $"that run {run?.Runid} failed");
            }
            catch (Exception ex)
            {
                Logging.Warn($"Routine [{routine?.Routinename}] could not tell [{routine?.Notifyonfail}] "
                             + $"about run {run?.Runid}: {ex.Message}");
            }
        }

        /// <summary>The value of a tape key, or an empty string. Handlers write here.</summary>
        private static string TapeValue(Configuration tape, string key) => RunTape.Get(tape, key);

        private void SaveRun(EPR.RoutineRun run)
        {
            _runs?.Save(run);
        }

        /// <summary>
        /// True when a routine may still start another run.
        ///
        /// The default is one at a time, which is the behaviour this always had. A
        /// routine that expects concurrent callers — a queue of client messages, say
        /// — sets AllowConcurrent and a Multiplicity limit instead.
        /// </summary>
        private bool RoutineAllowsAnotherRun(EPR.Routine routine)
        {
            if (_runs == null)
                return false;

            int active = _runs.ActiveCount(routine.Routineid);

            if (!RoutineRunPolicy.AllowsAnotherRun(active, routine.Maxconcurrent, routine.Allowconcurrent))
                return false;

            return _runs.GlobalActiveCount() < MaxInFlight();
        }

        /// <summary>
        /// "schedule" (the original behaviour), "triggered" (never fires itself) or
        /// "both". An empty mode means schedule, so routines written before this
        /// field existed keep running on their cron.
        /// </summary>
        private static bool RunsOnSchedule(EPR.Routine routine)
        {
            return !string.Equals(routine.Triggermode, "triggered", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Start every queued run that is due and allowed to start. Returns as soon
        /// as it has handed the work to a background worker, so the loop keeps
        /// polling while runs proceed.
        /// </summary>
        private void TryDriveRuns()
        {
            if (_runs == null)
                return;

            try
            {
                foreach (EPR.RoutineRun run in _runs.Due(8))
                {
                    EPR.Routine routine;

                    if (!_routines.TryGetValue(run.Routineid, out routine))
                    {
                        // The recipe is gone. Say so on the run rather than leaving
                        // it queued forever with nothing to explain it.
                        run.State = RunStore.STATE_FAILED;
                        run.Finishedtime = Proto.Utilities.Now();
                        run.Messages.Add($"Routine [{run.Routineid}] no longer exists");

                        SaveRun(run);

                        continue;
                    }

                    lock (_concurrencyLock)
                    {
                        if (_activeRuns.Contains(run.Runid))
                            continue;

                        if (!RoutineAllowsAnotherRun(routine))
                            continue;

                        _activeRuns.Add(run.Runid);
                    }

                    BackgroundWorker worker = new BackgroundWorker();
                    worker.WorkerSupportsCancellation = true;
                    worker.DoWork += (s, args) =>
                    {
                        try
                        {
                            ExecuteRun(routine, run);
                        }
                        finally
                        {
                            lock (_concurrencyLock)
                                _activeRuns.Remove(run.Runid);
                        }
                    };

                    worker.RunWorkerAsync();

                    Logging.Info($"Started run {run.Runid} of routine {run.Routineid} ({run.Origin})");
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Error while starting due runs: {exc.Message}");
            }
        }

        /// <summary>Run ids currently executing in this process.</summary>
        /// <summary>Where a task handler leaves the reason for its own failure.</summary>
        private const string RUN_MESSAGE_PARAM = "RunMessage";

        private readonly HashSet<string> _activeRuns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Record the outcome of a run and persist it, so Lastrunsuccess /
        /// Lastrunmessages survive a restart.
        /// </summary>
        private void RecordRun(EPR.Routine routine, bool success, string message)
        {
            try
            {
                lock (_concurrencyLock)
                {
                    // Triggered-only routines can have no schedule; record the run without
                    // throwing away the outcome just because there is nowhere to put lastruntime.
                    if (routine.Schedule == null)
                        routine.Schedule = new EPR.Schedule();

                    routine.Schedule.Lastruntime = DateTime.Now.ToString("O");
                    routine.Lastrunsuccess = success;
                    routine.Lastrunmessages.Clear();
                    routine.Lastrunmessages.Add(message);
                }

                SaveRoutines();
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to record run state for routine {routine.Routineid}", exc);
            }
        }

        private void SafeRemoveRoutine(string routineId)
        {
            lock(_concurrencyLock)
            {
                if (_lastRunTimes.ContainsKey(routineId))
                    _lastRunTimes.Remove(routineId);

                if (_routineWorkers.ContainsKey(routineId))
                {
                    _routineWorkers[routineId].CancelAsync();
                    _routineWorkers[routineId].Dispose();
                    _routineWorkers.Remove(routineId);
                }
            }
        }

        private bool FindNextRunTime(EPR.Routine routine, out DateTime nextRunTime)
        {
            nextRunTime = DateTime.MinValue;

            if (!RunsOnSchedule(routine))
            {
                // A triggered-only routine has no next run, and saying it does is a
                // lie the operator will plan around. Leave it empty: the scheduler
                // would skip it anyway.
                lock (_concurrencyLock)
                {
                    if (routine.Schedule == null)
                        routine.Schedule = new EPR.Schedule();

                    routine.Schedule.Nextruntime = string.Empty;
                }

                return false;
            }

            Logging.Info($"Calculating next run time for routine {routine.Routineid} with schedule {routine.Schedule.Cron}");
            NCrontab.CrontabSchedule schedule = NCrontab.CrontabSchedule.TryParse(routine.Schedule.Cron);

            if (schedule == null)
            {
                Logging.Warn($"Unable to process schedule for routine {routine.Routineid} | {routine.Schedule.Cron}: Invalid cron expression");

                return false;
            }

            DateTime lastTime;
            DateTime yesterdayAt8AM = DateTime.Today.AddDays(-1).AddHours(8);
            lock (_concurrencyLock)
                lastTime = _lastRunTimes.ContainsKey(routine.Routineid) ? _lastRunTimes[routine.Routineid] : yesterdayAt8AM;

            nextRunTime = schedule.GetNextOccurrence(lastTime);

            // Prevent immediate Run
            while (nextRunTime < DateTime.Now)
                nextRunTime = schedule.GetNextOccurrence(nextRunTime);

            lock (_concurrencyLock)
                routine.Schedule.Nextruntime = nextRunTime.ToString("O");

            return true;
        }

        #endregion
    }
}
