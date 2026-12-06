using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace ES.Web.Central.Harness
{
    /// <summary>
    /// The routine manager's own service log, for one run.
    ///
    /// ⚠️ WHY THIS EXISTS WHEN THE RUN ALREADY HAS MESSAGES. The run record is what the run LOOP chose to write
    /// down; the journal is what the process did — including the steps it started but never finished recording,
    /// and a restart in the middle of a run, which leaves the record saying "running" for ever with no reason
    /// at all. On the 2026-11-30 failure the record ended at step 5 while the log showed step 6 starting, and
    /// neither one contained the sentence that explained it; the two together did.
    ///
    /// ⚠️ IT IS BEST EFFORT, AND SAYS SO. journald keeps a bounded history, so an older run has no lines left.
    /// "the log no longer has this run" is a real answer and must never be dressed up as "the run logged
    /// nothing" — that would send someone hunting for a bug that is a log rotation.
    /// </summary>
    public static class ServiceLog
    {
        /// <summary>The unit that owns the routine manager on the box the console runs on.</summary>
        public const string RoutineUnit = "esroutine";

        /// <summary>How many journal lines to read back before filtering. Enough for a day of runs, cheap to read.</summary>
        const int Window = 6000;

        public sealed record LogResult(bool Read, List<string> Lines, string Note);

        public static bool IsLoopback(string endpoint)
        {
            if (string.IsNullOrWhiteSpace(endpoint))
                return false;

            string host = endpoint.Split(':')[0].Trim().Trim('[', ']').ToLowerInvariant();

            return host is "127.0.0.1" or "localhost" or "::1" or "0.0.0.0";
        }

        /// <summary>
        /// Lines from <paramref name="unit"/> that mention this run id, oldest first, with the journald prefix
        /// (timestamp, host, process) removed — what is left is the service's own sentence.
        ///
        /// ⚠️ THE RUN ID IS NEVER PUT IN A SHELL. It is checked as a GUID and then used as an in-process filter
        /// over a fixed command, because a page that interpolates a request value into journalctl is a page that
        /// can be asked to read any unit on the box.
        /// </summary>
        public static async Task<LogResult> ForRunAsync(string runId, string unit = RoutineUnit)
        {
            if (!Guid.TryParse(runId, out _))
                return new LogResult(false, new List<string>(), "that run id is not a run id");

            if (!string.Equals(unit, RoutineUnit, StringComparison.Ordinal))
                return new LogResult(false, new List<string>(), $"reading [{unit}] is not allowed");

            try
            {
                ProcessStartInfo start = new ProcessStartInfo("journalctl")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };

                start.ArgumentList.Add("-u");
                start.ArgumentList.Add(unit);
                start.ArgumentList.Add("-n");
                start.ArgumentList.Add(Window.ToString());
                start.ArgumentList.Add("--no-pager");
                start.ArgumentList.Add("--output=short-iso");

                using Process process = Process.Start(start);

                if (process == null)
                    return new LogResult(false, new List<string>(), "journalctl could not be started on this box");

                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();

                using System.Threading.CancellationTokenSource cancel = new(TimeSpan.FromSeconds(20));

                try
                {
                    await process.WaitForExitAsync(cancel.Token);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch { }

                    return new LogResult(false, new List<string>(), "the journal did not answer within 20 seconds");
                }

                string output = await stdout;
                string errors = (await stderr).Trim();

                List<string> lines = output
                    .Split('\n')
                    .Where(line => line.Contains(runId, StringComparison.OrdinalIgnoreCase))
                    .Select(Strip)
                    .ToList();

                if (lines.Count > 0)
                    return new LogResult(true, lines, null);

                return new LogResult(false, new List<string>(),
                                    errors.Length > 0
                                        ? $"the journal could not be read: {errors}"
                                        : $"the service log no longer reaches back to this run — journald keeps a "
                                          + $"bounded history, and the last {Window} lines hold no mention of it. "
                                          + "The run's own messages above are the record it kept.");
            }
            catch (Exception exc)
            {
                return new LogResult(false, new List<string>(), "the service log could not be read: " + exc.Message);
            }
        }

        /// <summary>"2026-11-30T04:30:00-0600 the engine host ES.Routine.Manager.Linux[1478]: " → "ES.Routine.Manager.Linux | INFO | ..."</summary>
        static string Strip(string line)
        {
            int colon = line.IndexOf("]: ", StringComparison.Ordinal);

            return colon >= 0 ? line[(colon + 3)..].Trim() : line.Trim();
        }
    }
}
