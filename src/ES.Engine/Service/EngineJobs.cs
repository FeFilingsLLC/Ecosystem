using Fe.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace ES.Engine.Service
{
    /// <summary>
    /// The background jobs a run has started, so the run does not have to sit and watch them.
    ///
    /// Why this exists: `run_command` is bounded by the run's own deadline, so a build that takes
    /// longer than the run simply cannot be run at all — the engine kills it, or the run dies waiting.
    /// A background job is started, handed back as a handle, and read later (with `wait`), which is
    /// the same split the serial `wait` step gives a routine (see `products/ecosystem-harness.md`).
    ///
    /// ⚠️ <b>A job OUTLIVES the run that started it</b> — that is the whole point, so this registry is
    /// engine-wide rather than owned by a worker thread. When a job exits its exit code is recorded
    /// and its script file removed: that is the "reaping", and it means a run started later can still
    /// collect a job started by an earlier one.
    ///
    /// ⚠️ <b>Three bounds, because "background" otherwise means "unbounded".</b> Nothing here is the
    /// agent's to choose:
    ///
    ///   * **how many at once** (<c>MAXCONCURRENTJOBS</c>, default 8) — a job holds a process and a
    ///     file, and an agent that starts them in a loop would starve the box;
    ///   * **how long one may live** (<c>BACKGROUNDJOBLIFESECONDS</c>, default 1800) — enforced by the
    ///     same coreutils `timeout` the foreground path uses, so the whole process group dies rather
    ///     than leaving a compiler holding the working directory (exit 124 is that cap);
    ///   * **how much output is kept** — the log is a file, and only a bounded tail is ever handed
    ///     back, so a job that prints for an hour does not arrive in the conversation.
    ///
    /// ⚠️ <b>Known limit, deliberate:</b> the registry is in memory, so a service restart forgets
    /// in-flight jobs while their processes keep running — they become unreachable and are cleaned up
    /// only by the lifetime cap. Written down rather than papered over; a durable registry (a pidfile
    /// per job) is the follow-up if it ever matters.
    ///
    /// The policy — what may run at all, from where, with what environment — stays in
    /// <see cref="EngineTerminal"/>: this class only starts and remembers what that policy already
    /// approved, so there is still ONE place that decides whether a command is allowed.
    /// </summary>
    internal static class EngineJobs
    {
        #region Constants

        /// <summary>Where job logs live. Inside the terminal roots on purpose, so `read_file` can read one.</summary>
        const string JOBS_DIRECTORY_NAME = "esjobs";

        /// <summary>Finished jobs kept for collection before the oldest are dropped, with their logs.</summary>
        const int RETAINED_FINISHED_JOBS = 50;

        /// <summary>Longest tail of a job's output handed back in one answer.</summary>
        const int MAX_TAIL_CHARS = 4000;

        /// <summary>coreutils' own word for "killed at the timeout".</summary>
        const string TIMEOUT_EXIT = "124";

        #endregion

        #region Members

        /// <summary>One background job: what was started, where its output is, and how it ended.</summary>
        internal sealed class Job
        {
            public string Id;
            public int Pid;
            public string Command;
            public string Cwd;
            public string OutputPath;
            public string ScriptPath;
            public DateTime StartedUtc;

            /// <summary>Null while it is still running; the process's exit code once it has.</summary>
            public int? ExitCode;

            public DateTime? FinishedUtc;

            public bool Finished => ExitCode.HasValue;

            public double ElapsedSeconds =>
                ((FinishedUtc ?? DateTime.UtcNow) - StartedUtc).TotalSeconds;
        }

        static readonly Dictionary<string, Job> _jobs =
            new Dictionary<string, Job>(StringComparer.OrdinalIgnoreCase);

        static readonly object _sync = new object();

        #endregion

        #region Settings

        /// <summary>How many jobs may be in flight at once.</summary>
        internal static int MaxJobs()
        {
            int configured = ReadSetting(ESEngineImpl.MAX_CONCURRENT_JOBS, 8);

            return configured <= 0 ? 8 : configured;
        }

        /// <summary>How long one job may run before it is killed, in seconds.</summary>
        internal static int LifetimeSeconds()
        {
            int configured = ReadSetting(ESEngineImpl.BACKGROUND_JOB_LIFETIME, 1800);

            return configured <= 0 ? 1800 : configured;
        }

        private static int ReadSetting(string key, int fallback)
        {
            try
            {
                return ESEngineImpl.ConfigurationValue(key, fallback);
            }
            catch (Exception)
            {
                return fallback;
            }
        }

        /// <summary>The directory job logs are written to. Created on demand.</summary>
        internal static string Directory()
        {
            string path = Path.Combine(Path.GetTempPath(), JOBS_DIRECTORY_NAME);

            try
            {
                if (!System.IO.Directory.Exists(path))
                    System.IO.Directory.CreateDirectory(path);
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to create the background-job directory [{path}]", exc);
            }

            return path;
        }

        #endregion

        #region Starting

        /// <summary>
        /// Take a process the caller has already approved, start it detached, and remember it.
        ///
        /// The caller (<see cref="EngineTerminal"/>) has run every rule, built the start info and
        /// chosen where the output goes (its own script already redirects there); all this does is
        /// bound the count, give the job an id, and start it.
        /// </summary>
        internal static bool Start(ProcessStartInfo start, string scriptPath, string outputPath, string command,
                                   string workingDirectory, out string output, Action<Job> onFinished = null)
        {
            output = string.Empty;

            lock (_sync)
            {
                int running = _jobs.Values.Count(candidate => !candidate.Finished);
                int max = MaxJobs();

                if (running >= max)
                {
                    output = $"Refused: {running} background job(s) are already running, which is this engine's "
                             + $"limit ({max}). Wait for one to finish, or collect one with `wait` "
                             + $"(process <id>) and try again.";

                    return false;
                }

                Job job = new Job()
                {
                    Id = Guid.NewGuid().ToString("N").Substring(0, 12),
                    Command = command,
                    Cwd = workingDirectory,
                    ScriptPath = scriptPath,
                    StartedUtc = DateTime.UtcNow,
                    OutputPath = outputPath
                };

                try
                {
                    Process process = new Process() { StartInfo = start };

                    process.EnableRaisingEvents = true;

                    // Reaping: whoever started it does not have to be watching. The exit code is
                    // recorded here so a run hours later can still be told how the job went, and the
                    // script file goes with it (the log stays — it is the record the caller reads).
                    process.Exited += (sender, args) =>
                    {
                        try
                        {
                            lock (_sync)
                            {
                                job.ExitCode = process.ExitCode;
                                job.FinishedUtc = DateTime.UtcNow;
                            }
                        }
                        catch (Exception exc)
                        {
                            Logging.Warn($"Failed to record the exit of background job [{job.Id}]", exc);
                        }
                        finally
                        {
                            TryDelete(job.ScriptPath);
                            TryDispose(process);
                        }

                        // The caller may have a record to keep even though nobody was watching — the
                        // estate tool's journal is exactly that. A failure in it must not affect the job.
                        try
                        {
                            if (onFinished != null)
                                onFinished(job);
                        }
                        catch (Exception exc)
                        {
                            Logging.Warn($"A background job's completion callback failed [{job.Id}]", exc);
                        }

                        Prune();
                    };

                    process.Start();

                    job.Pid = process.Id;

                    _jobs[job.Id] = job;
                }
                catch (Exception exc)
                {
                    Logging.Error($"Failed to start a background command: {command}", exc);

                    TryDelete(job.ScriptPath);

                    output = $"Could not start the background command: {exc.Message}";

                    return false;
                }

                output = Describe(job);

                return true;
            }
        }

        #endregion

        #region Reading

        /// <summary>One job by id, or null. Recorded under a lock, so a reader sees a whole job.</summary>
        internal static Job Get(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return null;

            lock (_sync)
            {
                Job job;

                return _jobs.TryGetValue(id.Trim(), out job) ? job : null;
            }
        }

        /// <summary>Every job, newest first — for a "what is running" answer.</summary>
        internal static List<Job> All()
        {
            lock (_sync)
                return _jobs.Values.OrderByDescending(job => job.StartedUtc).ToList();
        }

        /// <summary>
        /// What a caller is told about a job: the handle, how it stands, and the tail of its output.
        /// The tail is bounded and redacted like every other result this engine hands back.
        /// </summary>
        internal static string Describe(Job job)
        {
            if (job == null)
                return string.Empty;

            StringBuilder report = new StringBuilder();

            string state = job.Finished
                ? (job.ExitCode.HasValue && job.ExitCode.Value.ToString() == TIMEOUT_EXIT
                    ? $"killed at the {LifetimeSeconds()}s background limit"
                    : $"exited {job.ExitCode}")
                : "running";

            report.AppendLine($"Background job [{job.Id}] — {state} (pid {job.Pid}, {job.ElapsedSeconds:0.0}s).");
            report.AppendLine($"Command: {Summarise(job.Command)}");
            report.AppendLine($"Ran in: {job.Cwd}");
            report.AppendLine($"Output: {job.OutputPath}");
            report.AppendLine();
            report.AppendLine("Collect it with `wait` (process " + job.Id + "); read the output file above any time "
                              + "(it is inside the terminal roots, so `read_file` reaches it).");

            string tail = Tail(job.OutputPath);

            if (!string.IsNullOrWhiteSpace(tail))
            {
                report.AppendLine();
                report.AppendLine(job.Finished ? "Output:" : "Output so far:");
                report.AppendLine(tail);
            }

            return report.ToString().TrimEnd();
        }

        /// <summary>
        /// The last part of a job's log, redacted and bounded. A tail rather than the whole file
        /// because a background job is exactly the thing that prints too much to read.
        /// </summary>
        internal static string Tail(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    return string.Empty;

                string text;

                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (StreamReader reader = new StreamReader(stream))
                {
                    text = reader.ReadToEnd();
                }

                if (text.Length > MAX_TAIL_CHARS)
                    text = "… (earlier output in the file above)\n" + text.Substring(text.Length - MAX_TAIL_CHARS);

                return EngineTerminal.Redact(text).TrimEnd();
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to read the output of a background job [{path}]", exc);

                return string.Empty;
            }
        }

        #endregion

        #region Helpers

        /// <summary>
        /// Drop the oldest FINISHED jobs past the retention count, with their logs. In-flight jobs are
        /// never pruned: an agent waiting on one must not have it vanish underneath it.
        /// </summary>
        private static void Prune()
        {
            try
            {
                List<Job> doomed;

                lock (_sync)
                {
                    List<Job> finished = _jobs.Values.Where(job => job.Finished)
                                                     .OrderByDescending(job => job.FinishedUtc)
                                                     .ToList();

                    if (finished.Count <= RETAINED_FINISHED_JOBS)
                        return;

                    doomed = finished.Skip(RETAINED_FINISHED_JOBS).ToList();

                    foreach (Job job in doomed)
                        _jobs.Remove(job.Id);
                }

                foreach (Job job in doomed)
                {
                    TryDelete(job.OutputPath);
                    TryDelete(job.ScriptPath);
                }
            }
            catch (Exception exc)
            {
                Logging.Warn("Failed to prune finished background jobs", exc);
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to remove a background job's file [{path}]: {exc.Message}");
            }
        }

        private static void TryDispose(Process process)
        {
            try
            {
                process.Dispose();
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to dispose a finished background job: {exc.Message}");
            }
        }

        private static string Summarise(string command)
        {
            string flat = (command ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();

            return flat.Length <= 160 ? flat : flat.Substring(0, 160) + "…";
        }

        #endregion
    }
}
