using EPR = ES.Proto.Routine;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.IO;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ES.Routine.Manager
{
    /// <summary>
    /// Stored runs: one execution of a routine.
    ///
    /// A Routine is the recipe; a RoutineRun is a run of it. They are separate
    /// because a triggered run carries its OWN payload — a client's message, say —
    /// and writing that into the stored routine would mean two callers racing over
    /// one set of parameters, with the second overwriting the first.
    ///
    /// This also makes a run durable. Before it, a run's progress lived in a
    /// background worker and nothing more: a restart lost it, and nothing could be
    /// started that outlasted the process.
    ///
    /// Runs live as one JSON file each under runs/, beside routines.dat.
    /// </summary>
    /// <summary>What became of a request to forget a run.</summary>
    public enum DeleteResult
    {
        Removed,
        NotFound,
        InFlight,

        /// <summary>Out of the list, but its file survived — it comes back on the next start.</summary>
        FileStuck
    }

    internal class RunStore
    {
        #region Constants

        public const string DIRECTORY_NAME = "runs";

        public const string STATE_QUEUED = "queued";
        public const string STATE_RUNNING = "running";
        public const string STATE_WAITING = "waiting";
        public const string STATE_DONE = "done";
        public const string STATE_FAILED = "failed";
        public const string STATE_CANCELLED = "cancelled";

        /// <summary>
        /// A run that ended early because a step decided there was nothing to do — see IRoutineSkip.
        ///
        /// ⚠️ Its own state rather than `done` on purpose: the runs list is what the owner reads, and a routine
        /// that has quietly done nothing for a week has to be distinguishable at a glance from one that is
        /// working. `done` would make the two identical.
        /// </summary>
        public const string STATE_SKIPPED = "skipped";

        public const string ORIGIN_SCHEDULE = "schedule";
        public const string ORIGIN_TRIGGER = "trigger";
        public const string ORIGIN_ROUTE = "route";

        /// <summary>
        /// A run started to do one item of another run's list (see IRoutineFanOut). ⚠️ Its own origin rather
        /// than `route`: a route hands the work on and ENDS the run that decided, while these are started by a
        /// run that then WAITS for them — and the runs list should be able to tell those apart.
        /// </summary>
        public const string ORIGIN_FANOUT = "fanout";

        /// <summary>
        /// How deep a chain of routines routing to routines may go. Not a feature limit —
        /// a route that leads back to its own routine would start runs for ever, and a
        /// loop nobody hears about is worse than a run that says it stopped.
        /// </summary>
        public const int DEFAULT_MAX_ROUTE_HOPS = 5;

        /// <summary>
        /// Finished runs kept before the oldest are removed. In-flight runs are
        /// never pruned. Overridable with ROUTINERUNRETENTION.
        /// </summary>
        public const int DEFAULT_RETENTION = 500;

        /// <summary>
        /// Runs in flight across the whole manager. A triggerable routine can be
        /// called by anything, so this is the backstop that stops a misbehaving
        /// caller from queueing work without limit.
        /// </summary>
        public const int DEFAULT_MAX_IN_FLIGHT = 50;

        /// <summary>
        /// Run ids are generated here, but they reach the API and become file
        /// names, so they are checked before either happens.
        /// </summary>
        private static readonly Regex VALID_ID =
            new Regex(@"^[A-Za-z0-9\-]{1,64}$", RegexOptions.Compiled);

        #endregion

        #region Members

        private readonly object _sync = new object();
        private readonly Dictionary<string, EPR.RoutineRun> _runs =
            new Dictionary<string, EPR.RoutineRun>(StringComparer.OrdinalIgnoreCase);
        private readonly string _directory;

        #endregion

        #region Properties

        public string Directory => _directory;

        #endregion

        #region Constructor

        public RunStore(string directory)
        {
            _directory = directory;

            try
            {
                if (!System.IO.Directory.Exists(_directory))
                    System.IO.Directory.CreateDirectory(_directory);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to create the run directory [{_directory}]", exc);
            }
        }

        public static RunStore CreateDefault()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                return new RunStore(Path.Combine(fs.LocalAppData, DIRECTORY_NAME));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to resolve the local app data folder for runs", exc);

                return new RunStore(Path.Combine(Path.GetTempPath(), DIRECTORY_NAME));
            }
        }

        #endregion

        #region Load

        /// <summary>
        /// Read the stored runs. A run still marked running belongs to a process
        /// that is gone, so it is put back in the queue rather than left looking
        /// alive forever — the same reasoning as interrupted sessions, except that
        /// a run can simply be started again.
        /// </summary>
        public int Load()
        {
            lock (_sync)
            {
                _runs.Clear();
                int requeued = 0;

                try
                {
                    foreach (string file in RunFiles())
                    {
                        try
                        {
                            string json = File.ReadAllText(file);

                            if (string.IsNullOrWhiteSpace(json))
                                continue;

                            EPR.RoutineRun run = EPR.RoutineRun.Parser.ParseJson(json);

                            if (run == null || string.IsNullOrWhiteSpace(run.Runid))
                                continue;

                            if (string.Equals(run.State, STATE_RUNNING, StringComparison.OrdinalIgnoreCase))
                            {
                                run.State = STATE_QUEUED;
                                run.Startedtime = null;
                                run.Messages.Add("Interrupted by a restart; queued again");

                                Save(run);
                                requeued++;
                            }

                            _runs[run.Runid] = run;
                        }
                        catch (Exception exc)
                        {
                            Logging.Warn($"Skipping unreadable run file [{file}]", exc);
                        }
                    }
                }
                catch (Exception exc)
                {
                    Logging.Error("Failed to load runs", exc);
                }

                if (requeued > 0)
                    Logging.Info($"Re-queued {requeued} run(s) that were interrupted by a restart");

                return _runs.Count;
            }
        }

        #endregion

        #region Creating

        /// <summary>
        /// Queue a run. A duplicate key returns the run already carrying it, so a
        /// caller that retries — and a web server will — cannot start a second one.
        /// </summary>
        public EPR.RoutineRun Create(string routineId, Configuration payload, string origin, string dedupeKey, out string error, int hops = 0)
        {
            error = null;

            if (string.IsNullOrWhiteSpace(routineId))
            {
                error = "A routine id is required";

                return null;
            }

            lock (_sync)
            {
                if (!string.IsNullOrWhiteSpace(dedupeKey))
                {
                    EPR.RoutineRun existing = _runs.Values.FirstOrDefault(
                        r => string.Equals(r.Dedupekey, dedupeKey, StringComparison.OrdinalIgnoreCase));

                    if (existing != null)
                        return existing;
                }

                EPR.RoutineRun run = new EPR.RoutineRun()
                {
                    Runid = Guid.NewGuid().ToString(),
                    Routineid = routineId,
                    State = STATE_QUEUED,
                    Origin = origin ?? ORIGIN_TRIGGER,
                    Createdtime = Proto.Utilities.Now(),
                    Dedupekey = dedupeKey ?? string.Empty,
                    Hops = hops,
                    Payload = payload == null ? new Configuration() : payload.Clone(),

                    // The tape starts as the payload: a triggered run's data has to be
                    // readable by its first step, and steps then add to it.
                    Tape = payload == null ? new Configuration() : payload.Clone()
                };

                run.Messages.Add($"Queued ({run.Origin})");

                _runs[run.Runid] = run;
                Save(run);

                return run;
            }
        }

        #endregion

        #region Queries

        public EPR.RoutineRun Get(string runId)
        {
            if (string.IsNullOrWhiteSpace(runId) || !VALID_ID.IsMatch(runId))
                return null;

            lock (_sync)
                return _runs.TryGetValue(runId, out EPR.RoutineRun run) ? run : null;
        }

        public List<EPR.RoutineRun> List(string routineId, int limit)
        {
            lock (_sync)
            {
                IEnumerable<EPR.RoutineRun> runs = _runs.Values;

                if (!string.IsNullOrWhiteSpace(routineId))
                    runs = runs.Where(r => string.Equals(r.Routineid, routineId, StringComparison.OrdinalIgnoreCase));

                return runs
                    .OrderByDescending(r => r.Createdtime == null ? 0UL : r.Createdtime.Unixtime)
                    .Take(limit <= 0 ? 100 : limit)
                    .ToList();
            }
        }

        /// <summary>
        /// Bring a waiting run forward to now, so the next pass of the scheduler starts it
        /// rather than the clock deciding. False when the run is not waiting — a run that
        /// is already going, or finished, has nothing to bring forward.
        /// </summary>
        public bool Wake(string runId)
        {
            EPR.RoutineRun run = Get(runId);

            if (run == null || !string.Equals(run.State, STATE_WAITING, StringComparison.OrdinalIgnoreCase))
                return false;

            run.Wakeat = Proto.Utilities.Now();
            run.Messages.Add("Woken early by request");

            Save(run);

            return true;
        }

        public static bool IsInFlight(EPR.RoutineRun run)
        {
            return run != null
                   && (string.Equals(run.State, STATE_QUEUED, StringComparison.OrdinalIgnoreCase)
                       || string.Equals(run.State, STATE_RUNNING, StringComparison.OrdinalIgnoreCase)
                       || string.Equals(run.State, STATE_WAITING, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Runs of one routine that are queued, running or waiting.</summary>
        public int InFlightCount(string routineId)
        {
            lock (_sync)
            {
                return _runs.Values.Count(r => IsInFlight(r)
                                               && string.Equals(r.Routineid, routineId, StringComparison.OrdinalIgnoreCase));
            }
        }

        /// <summary>
        /// Runs of one routine that are actually RUNNING. Queued runs are not
        /// counted: five triggers arriving at once with a limit of two should run
        /// two and queue three, not refuse the lot.
        /// </summary>
        public int RunningCount(string routineId)
        {
            lock (_sync)
            {
                return _runs.Values.Count(r => string.Equals(r.State, STATE_RUNNING, StringComparison.OrdinalIgnoreCase)
                                               && string.Equals(r.Routineid, routineId, StringComparison.OrdinalIgnoreCase));
            }
        }

        /// <summary>
        /// Runs of one routine that occupy its slot: running or parked waiting on a child.
        ///
        /// ⚠️ WAITING is in-flight. A fan-out parent that has started a child is still doing the
        /// routine's work; counting only STATE_RUNNING made the next cron tick see an idle routine
        /// and launch a second parent, which then launched its own child. That is how issue #71 got
        /// two implementers working in one checkout.
        /// </summary>
        public int ActiveCount(string routineId)
        {
            lock (_sync)
            {
                return _runs.Values.Count(r => IsActive(r)
                                               && string.Equals(r.Routineid, routineId, StringComparison.OrdinalIgnoreCase));
            }
        }

        /// <summary>Runs occupying a slot across every routine: running or waiting on a child.</summary>
        public int GlobalActiveCount()
        {
            lock (_sync)
                return _runs.Values.Count(IsActive);
        }

        public static bool IsActive(EPR.RoutineRun run)
        {
            return run != null
                   && (string.Equals(run.State, STATE_RUNNING, StringComparison.OrdinalIgnoreCase)
                       || string.Equals(run.State, STATE_WAITING, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Runs running right now, across every routine.</summary>
        public int GlobalRunningCount()
        {
            lock (_sync)
                return _runs.Values.Count(r => string.Equals(r.State, STATE_RUNNING, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Runs in flight across every routine.</summary>
        public int GlobalInFlightCount()
        {
            lock (_sync)
                return _runs.Values.Count(IsInFlight);
        }

        /// <summary>
        /// Runs that are ready to start: queued, or waiting on a wake time that has
        /// passed. Returned oldest first, so a queue is a queue.
        /// </summary>
        public List<EPR.RoutineRun> Due(int max)
        {
            // In the SAME unit the value is written in. TimeStamp.Unixtime carries .NET
            // ticks in this estate whatever the field's name suggests (it is what
            // Proto.Utilities.Now writes, and what the console reads) — comparing a
            // seconds value against ticks never matches, so a parked run would never
            // wake.
            ulong now = Proto.Utilities.Now().Unixtime;

            lock (_sync)
            {
                return _runs.Values
                    .Where(r => string.Equals(r.State, STATE_QUEUED, StringComparison.OrdinalIgnoreCase)
                                || (string.Equals(r.State, STATE_WAITING, StringComparison.OrdinalIgnoreCase)
                                    && r.Wakeat != null
                                    && r.Wakeat.Unixtime <= now))
                    .OrderBy(r => r.Createdtime == null ? 0UL : r.Createdtime.Unixtime)
                    .Take(max <= 0 ? 8 : max)
                    .ToList();
            }
        }

        #endregion

        #region Changing

        public void Save(EPR.RoutineRun run)
        {
            if (run == null || string.IsNullOrWhiteSpace(run.Runid))
                return;

            try
            {
                lock (_sync)
                    _runs[run.Runid] = run;

                Files.TrySaveToFile(PathFor(run.Runid), run.ToString());
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to save run [{run.Runid}]", exc);
            }
        }

        /// <summary>
        /// Forget one run: its record and its file.
        ///
        /// ⚠️ A RUN IN FLIGHT IS REFUSED, not stopped. Deleting the record of a run that is still queued or
        /// running leaves the scheduler holding a task it can no longer report on, and the runs list silent
        /// about work that is still happening. Cancel it first — that is a different verb.
        /// </summary>
        public DeleteResult Delete(string runId)
        {
            if (string.IsNullOrWhiteSpace(runId))
                return DeleteResult.NotFound;

            lock (_sync)
            {
                if (!_runs.TryGetValue(runId, out EPR.RoutineRun run))
                    return DeleteResult.NotFound;

                if (IsInFlight(run))
                    return DeleteResult.InFlight;

                _runs.Remove(runId);
            }

            try
            {
                string file = PathFor(runId);

                if (File.Exists(file))
                    File.Delete(file);
            }
            catch (Exception exc)
            {
                // ⚠️ The in-memory entry is gone, so the list will not show it — but a leftover file is read back
                // on the next Load and the run returns from the dead. Say so rather than pretend it went.
                Logging.Error($"Deleted run [{runId}] from memory but its file could not be removed", exc);

                return DeleteResult.FileStuck;
            }

            return DeleteResult.Removed;
        }

        /// <summary>
        /// Remove the oldest FINISHED runs past the limit. A run still queued or
        /// running is never removed — that would be deleting work in progress.
        /// </summary>
        public int Prune(int retention)
        {
            if (retention <= 0)
                return 0;

            int removed = 0;

            try
            {
                List<EPR.RoutineRun> finished;

                lock (_sync)
                {
                    finished = _runs.Values
                        .Where(r => !IsInFlight(r))
                        .OrderByDescending(r => r.Finishedtime == null ? 0UL : r.Finishedtime.Unixtime)
                        .ToList();
                }

                if (finished.Count <= retention)
                    return 0;

                foreach (EPR.RoutineRun run in finished.Skip(retention))
                {
                    lock (_sync)
                        _runs.Remove(run.Runid);

                    try
                    {
                        string file = PathFor(run.Runid);

                        if (File.Exists(file))
                            File.Delete(file);

                        removed++;
                    }
                    catch (Exception exc)
                    {
                        Logging.Warn($"Failed to remove run file for [{run.Runid}]", exc);
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to prune runs", exc);
            }

            return removed;
        }

        #endregion

        #region Helpers

        private string PathFor(string runId) => Path.Combine(_directory, runId + ".json");

        private IEnumerable<string> RunFiles()
        {
            if (!System.IO.Directory.Exists(_directory))
                return new string[0];

            return System.IO.Directory.GetFiles(_directory, "*.json");
        }

        #endregion
    }
}