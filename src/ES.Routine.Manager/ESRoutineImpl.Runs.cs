using ES.Proto.Routine;
using EPR = ES.Proto.Routine;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using FPC = Fe.Proto.Clients;
using Fe.Proto.Config;
using Grpc.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ES.Routine.Manager
{
    /// <summary>
    /// Stored runs, and the RPC that starts one.
    ///
    /// Triggering is what makes a routine something other than a cron entry: a
    /// caller hands over the data for THIS run in the payload, so one stored
    /// recipe serves every caller, and the routine itself stays untouched.
    /// </summary>
    public partial class ESRoutineImpl
    {
        #region Constants

        /// <summary>
        /// Environment settings. The manager has no configuration store — GetConfig
        /// returns an empty list and says so — so these are read from the
        /// environment, which is also what a container in AWS will set.
        /// </summary>
        public const string MAX_IN_FLIGHT_KEY = "ROUTINEMAXINFLIGHT";

        public const string RUN_RETENTION_KEY = "ROUTINERUNRETENTION";

        public const string MAX_ROUTE_HOPS_KEY = "ROUTINEMAXROUTEHOPS";

        #endregion

        #region Members

        private static RunStore _runs = null;

        #endregion

        #region Properties

        internal static RunStore Runs => _runs;

        /// <summary>Runs in flight across the manager. ROUTINEMAXINFLIGHT, default 50.</summary>
        internal static int MaxInFlight()
        {
            return ReadSetting(MAX_IN_FLIGHT_KEY, RunStore.DEFAULT_MAX_IN_FLIGHT);
        }

        /// <summary>How deep a chain of routines may route. ROUTINEMAXROUTEHOPS, default 5.</summary>
        internal static int MaxRouteHops()
        {
            return ReadSetting(MAX_ROUTE_HOPS_KEY, RunStore.DEFAULT_MAX_ROUTE_HOPS);
        }

        /// <summary>Finished runs kept. ROUTINERUNRETENTION, default 500.</summary>
        internal static int RunRetention()
        {
            return ReadSetting(RUN_RETENTION_KEY, RunStore.DEFAULT_RETENTION);
        }

        /// <summary>
        /// A positive integer setting from the environment, or the fallback. A
        /// junk value falls back rather than becoming 0, which would mean "no
        /// limit" here — the opposite of what a typo should do.
        /// </summary>
        public static int ReadSetting(string key, int fallback)
        {
            try
            {
                string raw = Environment.GetEnvironmentVariable(key);

                if (!string.IsNullOrWhiteSpace(raw) && int.TryParse(raw.Trim(), out int parsed) && parsed > 0)
                    return parsed;
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to read setting [{key}]", exc);
            }

            return fallback;
        }

        #endregion

        #region Initialization

        private void InitializeRuns()
        {
            try
            {
                _runs = RunStore.CreateDefault();

                int count = _runs.Load();
                int requeued = _runs.Prune(RunRetention());

                Logging.Info($"Runs are stored in [{_runs.Directory}] — {count} loaded"
                             + (requeued > 0 ? $", {requeued} old run(s) pruned" : string.Empty));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to initialize the run store", exc);
            }
        }

        #endregion

        #region RPC

        /// <summary>
        /// Queue a run of a routine, with a payload for this run.
        ///
        /// Nothing is executed here: the run is written down and the scheduler
        /// picks it up, which is what makes the caller's response fast and the
        /// work durable if this process dies a moment later.
        /// </summary>
        public override Task<TriggerRoutineReply> TriggerRoutine(TriggerRoutineRequest request, ServerCallContext context)
        {
            try
            {
                if (_runs == null)
                {
                    return Task.FromResult(new TriggerRoutineReply()
                    {
                        Status = new FPC.Status() { Success = false, Messages = { "Runs are not available on this manager" } }
                    });
                }

                string routineId = request == null ? null : request.Routineid;

                if (string.IsNullOrWhiteSpace(routineId) || !_routines.ContainsKey(routineId))
                {
                    return Task.FromResult(new TriggerRoutineReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"No routine with id [{routineId}]" }
                        }
                    });
                }

                int inFlight = _runs.GlobalInFlightCount();

                if (inFlight >= MaxInFlight())
                {
                    // Refuse rather than queue without limit: a triggerable routine
                    // can be called by anything, and an unbounded queue is a way to
                    // take the manager down from the outside.
                    return Task.FromResult(new TriggerRoutineReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"The manager already has {inFlight} run(s) in flight (limit {MaxInFlight()}). Try again later." }
                        }
                    });
                }

                bool existed = !string.IsNullOrWhiteSpace(request.Dedupekey)
                               && _runs.List(routineId, 500).Any(r => string.Equals(r.Dedupekey, request.Dedupekey, StringComparison.OrdinalIgnoreCase));

                EPR.RoutineRun run = _runs.Create(routineId, request.Payload, RunStore.ORIGIN_TRIGGER, request.Dedupekey, out string error);

                if (run == null)
                {
                    return Task.FromResult(new TriggerRoutineReply()
                    {
                        Status = new FPC.Status() { Success = false, Messages = { $"Could not queue a run: {error}" } }
                    });
                }

                string dedupeNote = existed ? $" (already queued as {run.Runid})" : string.Empty;

                Logging.Info($"Triggered routine [{routineId}] -> run [{run.Runid}]{dedupeNote}");

                return Task.FromResult(new TriggerRoutineReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = true,
                        Messages = { existed ? $"That dedupe key already has a run: {run.Runid}" : $"Queued run {run.Runid}" }
                    },
                    Runid = run.Runid,
                    Duplicate = existed
                });
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to trigger routine [{request?.Routineid}]", exc);

                return Task.FromResult(new TriggerRoutineReply()
                {
                    Status = new FPC.Status() { Success = false, Messages = { $"Failed to trigger: {exc.Message}" } }
                });
            }
        }

        public override Task<RunListReply> GetRunList(RunListRequest request, ServerCallContext context)
        {
            try
            {
                if (_runs == null)
                {
                    return Task.FromResult(new RunListReply()
                    {
                        Status = new FPC.Status() { Success = false, Messages = { "Runs are not available on this manager" } }
                    });
                }

                List<EPR.RoutineRun> runs = _runs.List(request?.Routineid, request == null ? 0 : request.Limit);

                RunListReply reply = new RunListReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = true,
                        Messages = { $"Found {runs.Count} run(s)" }
                    },
                    Rundirectory = _runs.Directory
                };

                reply.Runs.AddRange(runs);

                return Task.FromResult(reply);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to list runs", exc);

                return Task.FromResult(new RunListReply()
                {
                    Status = new FPC.Status() { Success = false, Messages = { $"Failed to list runs: {exc.Message}" } }
                });
            }
        }

        public override Task<RunReply> GetRun(RunRequest request, ServerCallContext context)
        {
            try
            {
                EPR.RoutineRun run = _runs == null ? null : _runs.Get(request == null ? null : request.Runid);

                if (run == null)
                {
                    return Task.FromResult(new RunReply()
                    {
                        Status = new FPC.Status() { Success = false, Messages = { $"No run with id [{request?.Runid}]" } }
                    });
                }

                return Task.FromResult(new RunReply()
                {
                    Status = new FPC.Status() { Success = true },
                    Run = run
                });
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to read run [{request?.Runid}]", exc);

                return Task.FromResult(new RunReply()
                {
                    Status = new FPC.Status() { Success = false, Messages = { $"Failed to read run: {exc.Message}" } }
                });
            }
        }

        /// <summary>
        /// Stop a run. Only a queued or waiting run can be stopped here — stopping
        /// one that is mid-step would leave a task half-done with no way to say so.
        /// </summary>
        public override Task<CancelRunReply> CancelRun(CancelRunRequest request, ServerCallContext context)
        {
            try
            {
                EPR.RoutineRun run = _runs == null ? null : _runs.Get(request == null ? null : request.Runid);

                if (run == null)
                {
                    return Task.FromResult(new CancelRunReply()
                    {
                        Status = new FPC.Status() { Success = false, Messages = { $"No run with id [{request?.Runid}]" } }
                    });
                }

                if (!string.Equals(run.State, RunStore.STATE_QUEUED, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(run.State, RunStore.STATE_WAITING, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new CancelRunReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"Run {run.Runid} is {run.State}; only a queued or waiting run can be cancelled" }
                        }
                    });
                }

                run.State = RunStore.STATE_CANCELLED;
                run.Finishedtime = Proto.Utilities.Now();
                run.Messages.Add("Cancelled by request");

                _runs.Save(run);

                return Task.FromResult(new CancelRunReply()
                {
                    Status = new FPC.Status() { Success = true, Messages = { $"Cancelled run {run.Runid}" } }
                });
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to cancel run [{request?.Runid}]", exc);

                return Task.FromResult(new CancelRunReply()
                {
                    Status = new FPC.Status() { Success = false, Messages = { $"Failed to cancel: {exc.Message}" } }
                });
            }
        }

        /// <summary>
        /// Start a waiting run now instead of at its wake time.
        ///
        /// The operational half of a long wait: the cleaning was confirmed on day two, so
        /// there is no reason to sit until day seven. It is also how a week-long wait is
        /// exercised without living through a week.
        /// </summary>
        public override Task<WakeRunReply> WakeRun(WakeRunRequest request, ServerCallContext context)
        {
            try
            {
                string runId = request == null ? null : request.Runid;

                if (_runs == null || string.IsNullOrWhiteSpace(runId))
                {
                    return Task.FromResult(new WakeRunReply()
                    {
                        Status = new FPC.Status() { Success = false, Messages = { "No run id given" } }
                    });
                }

                EPR.RoutineRun run = _runs.Get(runId);

                if (run == null)
                {
                    return Task.FromResult(new WakeRunReply()
                    {
                        Status = new FPC.Status() { Success = false, Messages = { $"No run with id [{runId}]" } }
                    });
                }

                if (!_runs.Wake(runId))
                {
                    return Task.FromResult(new WakeRunReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"Run {runId} is {run.State}; only a waiting run can be woken" }
                        }
                    });
                }

                Logging.Info($"Run {runId} woken early by request");

                return Task.FromResult(new WakeRunReply()
                {
                    Status = new FPC.Status() { Success = true, Messages = { $"Run {runId} will start on the next pass" } }
                });
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to wake run [{request?.Runid}]", exc);

                return Task.FromResult(new WakeRunReply()
                {
                    Status = new FPC.Status() { Success = false, Messages = { $"Failed to wake: {exc.Message}" } }
                });
            }
        }

        /// <summary>
        /// Forget a finished run's record.
        ///
        /// ⚠️ A run in flight is refused with the reason, never quietly stopped: deleting the record of work that is
        /// still happening leaves the scheduler holding a task it cannot report on. The refusal names the state so
        /// the console can say "cancel it first" rather than "failed".
        /// </summary>
        public override Task<DeleteRunReply> DeleteRun(DeleteRunRequest request, ServerCallContext context)
        {
            try
            {
                string runId = request == null ? null : request.Runid;

                if (_runs == null || string.IsNullOrWhiteSpace(runId))
                {
                    return Task.FromResult(new DeleteRunReply()
                    {
                        Status = new FPC.Status() { Success = false, Messages = { "No run id given" } }
                    });
                }

                EPR.RoutineRun run = _runs.Get(runId);

                DeleteResult result = _runs.Delete(runId);

                // ⚠️ C# 7.3 in this project — no switch expressions. The refusal cases each carry the manager's own
                // reason, because "delete failed" tells the operator nothing they can act on.
                FPC.Status status = new FPC.Status() { Success = false };

                if (result == DeleteResult.Removed)
                {
                    status.Success = true;
                    status.Messages.Add($"Deleted run {runId}");
                }
                else if (result == DeleteResult.InFlight)
                {
                    status.Messages.Add($"Run {runId} is {run?.State}; cancel it first — a run in flight cannot be deleted");
                }
                else if (result == DeleteResult.FileStuck)
                {
                    status.Messages.Add(
                        $"Run {runId} left the list but its file could not be removed; it will reappear when the "
                        + "manager starts. See the service log.");
                }
                else
                {
                    status.Messages.Add($"No run with id [{runId}]");
                }

                if (result == DeleteResult.Removed)
                    Logging.Info($"Run {runId} deleted by request");

                return Task.FromResult(new DeleteRunReply() { Status = status });
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to delete run [{request?.Runid}]", exc);

                return Task.FromResult(new DeleteRunReply()
                {
                    Status = new FPC.Status() { Success = false, Messages = { $"Failed to delete: {exc.Message}" } }
                });
            }
        }

        #endregion
    }
}
