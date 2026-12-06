using Fe.Core;
using Fe.Proto.Config;
using ES.Proto.Engine;
using System;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace ES.Engine.Service
{
    /// <summary>
    /// The `wait` tool: let the clock pass, or wait for a run this engine started to finish, and
    /// come back with its report.
    ///
    /// Why this exists: a dispatch returns immediately (see <see cref="EngineDispatch"/>), so the
    /// caller is handed a thread id and NOT an answer. Without a way to wait on that id the split
    /// would be a downgrade — a caller could start work it cannot read. A spawn and the wait that
    /// collects it are one delivery, which is why they are two tools in one change.
    ///
    /// ⚠️ <b>Waiting is free — and free is not unlimited.</b> The engine credits the time a call
    /// spends here back onto the run's deadline and does not count the turn against the step
    /// ceiling, because a caller that waits is idle, not working: charging it for a child's wall
    /// clock is exactly the cost this replaced. What keeps that from meaning "a run may go
    /// forever" is the separate hard wall-clock cap on the run, checked in the loop — not here.
    ///
    /// The rules, all of them in code (<see cref="RefuseWait"/>, pure so it can be pinned):
    ///
    ///   * **one target.** `seconds` waits on the clock; `thread` waits on a run. Both together is
    ///     refused, because they are different questions;
    ///   * **`seconds` is bounded** — 1 to <see cref="MAX_WAIT_SECONDS"/>, so a wait cannot become
    ///     the way a run outlives every ceiling;
    ///   * **`peek` needs a thread** — it reads a run's state without blocking, so there has to be
    ///     something to read;
    ///   * **a thread id must be well-formed** (<see cref="SessionStore.IsValidId"/>) before it is
    ///     ever used to build a path.
    ///
    /// ⚠️ A run that is still going when the wait ends is NOT a failure, and the run is NOT stopped:
    /// the caller is told it is still running and decides whether to wait again. Reporting it as
    /// failed would be a lie the caller acts on, and stopping it would destroy work that was nearly
    /// done. A child that finished and FAILED is likewise a result to read, not a broken tool.
    /// </summary>
    internal static class EngineWait
    {
        #region Constants

        public const string WAIT_TOOL = "wait";

        const string SECONDS_PARAM = "seconds";
        const string THREAD_PARAM = "thread";
        const string PROCESS_PARAM = "process";
        const string PEEK_PARAM = "peek";

        /// <summary>
        /// Longest one wait may block for a thread, or the longest a clock wait may ask for. The run's
        /// hard wall-clock cap sits above this; this is the per-call bound, so a single call cannot
        /// hang a step for an afternoon.
        /// </summary>
        public const int MAX_WAIT_SECONDS = 600;

        /// <summary>How often a thread wait looks at the session. A session is a file, so keep it cheap.</summary>
        const int POLL_MILLISECONDS = 1000;

        /// <summary>Longest child report handed back. The session is the full record.</summary>
        const int MAX_REPORT_CHARS = 4000;

        #endregion

        #region Entry

        /// <summary>
        /// Wait, or read a thread, and report. Never blocks past <see cref="MAX_WAIT_SECONDS"/>, and
        /// stops at once when the run is cancelled.
        /// </summary>
        internal static bool Run(Configuration inputs, CancellationToken token, out string output)
        {
            output = string.Empty;

            string secondsText = GetInput(inputs, SECONDS_PARAM);
            string thread = GetInput(inputs, THREAD_PARAM);
            string process = GetInput(inputs, PROCESS_PARAM);
            bool peek = IsTrue(GetInput(inputs, PEEK_PARAM));

            int seconds;
            string refusal = RefuseWait(secondsText, thread, process, peek, out seconds);

            if (refusal != null)
            {
                Logging.Warn($"Refused a wait: {refusal}");

                output = $"Refused: {refusal}";

                return false;
            }

            if (!string.IsNullOrWhiteSpace(thread))
                return WaitForThread(thread.Trim(), peek, token, out output);

            if (!string.IsNullOrWhiteSpace(process))
                return WaitForJob(process.Trim(), token, out output);

            return WaitOnClock(seconds, token, out output);
        }

        #endregion

        #region Rules

        /// <summary>
        /// Why this wait must not happen, or null. Pure: no engine, no clock, no thread — the rules
        /// that must hold are testable on their own, and a rule that only holds when a live thread
        /// happens to exist is not pinned at all.
        /// </summary>
        internal static string RefuseWait(string secondsText, string thread, string process, bool peek, out int seconds)
        {
            seconds = 0;

            bool hasSeconds = !string.IsNullOrWhiteSpace(secondsText);
            bool hasThread = !string.IsNullOrWhiteSpace(thread);
            bool hasProcess = !string.IsNullOrWhiteSpace(process);

            int targets = (hasSeconds ? 1 : 0) + (hasThread ? 1 : 0) + (hasProcess ? 1 : 0);

            if (targets == 0)
                return $"{WAIT_TOOL} needs a target: '{SECONDS_PARAM}' to let the clock pass, '{THREAD_PARAM}' (an "
                       + $"id a dispatch returned) to wait for that run, or '{PROCESS_PARAM}' (a job id from a "
                       + "background command)";

            if (targets > 1)
                return $"give exactly ONE of '{SECONDS_PARAM}', '{THREAD_PARAM}' or '{PROCESS_PARAM}' — waiting on "
                       + "the clock, on a run and on a background job are three different questions";

            if (peek && !hasThread)
                return $"'{PEEK_PARAM}' reads a run's latest state, so it needs '{THREAD_PARAM}' to read";

            if (hasSeconds)
            {
                if (!int.TryParse(secondsText.Trim(), out seconds) || seconds <= 0)
                    return $"'{SECONDS_PARAM}' must be a whole number of seconds, 1 to {MAX_WAIT_SECONDS}";

                if (seconds > MAX_WAIT_SECONDS)
                    return $"{seconds}s is longer than the {MAX_WAIT_SECONDS}s ceiling for one wait. Wait in "
                           + "stages, or start long work as a dispatched run and wait on its thread";
            }

            if (hasThread && !SessionStore.IsValidId(thread.Trim()))
                return $"[{thread.Trim()}] is not a thread id. Use the id a dispatch returned, or one from "
                       + "the sessions list";

            if (hasProcess && !IsValidJobId(process.Trim()))
                return $"[{process.Trim()}] is not a background job id. Use the id `run_command` returned with "
                       + "`background: true`";

            return null;
        }

        /// <summary>
        /// A job id is hex and short, and it is used as a key only — validated anyway, because a
        /// loose identifier on a request that reaches a process registry is the kind of thing that
        /// grows into a path or a shell argument later.
        /// </summary>
        internal static bool IsValidJobId(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 32)
                return false;

            foreach (char c in id)
            {
                if (!Uri.IsHexDigit(c))
                    return false;
            }

            return true;
        }

        #endregion

        #region Clock

        /// <summary>
        /// Let the clock pass, interruptibly. Nothing is polled and nothing is read: this is the
        /// plain "give it a moment" wait, and its whole job is to not be a busy loop.
        /// </summary>
        private static bool WaitOnClock(int seconds, CancellationToken token, out string output)
        {
            output = string.Empty;

            Stopwatch clock = Stopwatch.StartNew();

            if (token.WaitHandle.WaitOne(TimeSpan.FromSeconds(seconds)))
            {
                output = $"Waited {clock.Elapsed.TotalSeconds:0.0}s of {seconds}s, then this run was cancelled.";

                return false;
            }

            output = $"Waited {seconds}s. This was the clock, not a run: there is nothing to report.";

            return true;
        }

        #endregion

        #region A run

        /// <summary>
        /// Wait for a dispatched run to finish, or (with <c>peek</c>) look at it now without blocking.
        ///
        /// The session IS the record and it is written after every event, so reading it mid-run gives
        /// the live state — no second copy of the engine's state, and nothing to keep in memory here.
        /// </summary>
        private static bool WaitForThread(string threadId, bool peek, CancellationToken token, out string output)
        {
            output = string.Empty;

            SessionStore sessions = ESEngineImpl.Sessions;

            if (sessions == null)
            {
                output = "Sessions are not available on this engine, so a thread cannot be read.";

                return false;
            }

            Stopwatch clock = Stopwatch.StartNew();

            while (true)
            {
                Session session = sessions.Get(threadId);

                if (session == null)
                {
                    output = $"No run with thread id [{threadId}]. Use the id a dispatch returned, or one from "
                             + "the sessions list.";

                    return false;
                }

                bool running = string.Equals(session.State, SessionStore.STATE_RUNNING,
                                             StringComparison.OrdinalIgnoreCase);

                // A finished run, or a peek at a live one, is an answer — report it and be done.
                if (!running || peek)
                {
                    output = Describe(threadId, session, running, peek, clock.Elapsed.TotalSeconds);

                    // Neither shape is a failure: a run still going is not done yet, and a run that
                    // finished in any state is a RESULT. Only an unknown thread fails, above.
                    return true;
                }

                if (clock.Elapsed.TotalSeconds >= MAX_WAIT_SECONDS)
                {
                    output = $"Run [{threadId}] is still going after {MAX_WAIT_SECONDS}s and has NOT been "
                             + "stopped. Wait again to collect it, or read the session for its record so far.";

                    return true;
                }

                if (token.WaitHandle.WaitOne(POLL_MILLISECONDS))
                {
                    output = $"Waiting on [{threadId}] ended after {clock.Elapsed.TotalSeconds:0.0}s because this "
                             + "run was cancelled. The waited-for run was NOT stopped; it is still its own session.";

                    return false;
                }
            }
        }

        /// <summary>
        /// Wait for a background job to exit, then report how it went and the tail of its output.
        ///
        /// ⚠️ A job is NOT stopped when the wait ends, for the same reason a run is not: whether to
        /// kill nearly-finished work is the caller's decision, not a side effect of watching it. A
        /// job still going at the ceiling is reported as running, and its output file is readable
        /// meanwhile — the wait is a convenience, not the only way to see the work.
        /// </summary>
        private static bool WaitForJob(string jobId, CancellationToken token, out string output)
        {
            output = string.Empty;

            Stopwatch clock = Stopwatch.StartNew();

            while (true)
            {
                EngineJobs.Job job = EngineJobs.Get(jobId);

                if (job == null)
                {
                    output = $"No background job with id [{jobId}]. Use the id `run_command` returned with "
                             + "`background: true`, or start one first.";

                    return false;
                }

                if (job.Finished)
                {
                    output = EngineJobs.Describe(job);

                    return true;
                }

                if (clock.Elapsed.TotalSeconds >= MAX_WAIT_SECONDS)
                {
                    output = $"Background job [{jobId}] is still running after {MAX_WAIT_SECONDS}s and has NOT been "
                             + "stopped. Wait again to collect it, or read its output file (named in the handle).";

                    return true;
                }

                if (token.WaitHandle.WaitOne(POLL_MILLISECONDS))
                {
                    output = $"Waiting on job [{jobId}] ended after {clock.Elapsed.TotalSeconds:0.0}s because this run "
                             + "was cancelled. The job was NOT stopped; read its output file when you want it.";

                    return false;
                }
            }
        }

        /// <summary>
        /// What a caller is told about a thread. The child's own words, labelled as a claim — the
        /// caller is the one who has to check the artefact.
        /// </summary>
        private static string Describe(string threadId, Session session, bool running, bool peek, double elapsed)
        {
            StringBuilder report = new StringBuilder();

            string agent = string.IsNullOrWhiteSpace(session.Agentid) ? "unknown agent" : session.Agentid;

            if (running)
            {
                report.AppendLine(peek
                    ? $"Run [{threadId}] ({agent}) is still going after {elapsed:0.0}s — peeked, not waited for."
                    : $"Run [{threadId}] ({agent}) is still going after {elapsed:0.0}s and has NOT been stopped. "
                      + "Wait again to collect it.");
            }
            else
            {
                report.AppendLine($"Run [{threadId}] ({agent}) has finished: {session.State}.");

                string stopReason = LastState(session);

                if (!string.IsNullOrWhiteSpace(stopReason))
                    report.AppendLine($"Stop reason: {stopReason}");
            }

            string body = session.Lastmessage ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(body))
            {
                report.AppendLine();

                if (body.Length > MAX_REPORT_CHARS)
                    body = body.Substring(0, MAX_REPORT_CHARS)
                           + $"\n… truncated at {MAX_REPORT_CHARS} characters. The full record is the session "
                           + $"[{threadId}].";

                report.AppendLine(body);
            }

            // The child's answer is a claim like anyone else's, and this is where the caller reads it.
            report.AppendLine();
            report.AppendLine("(This is that agent's own report. Verify the artefact — the diff, the file, the "
                              + "run, the journal line — before treating it as done.)");

            return report.ToString().TrimEnd();
        }

        /// <summary>
        /// The last thing the run reported as its state. For a run that did not finish this is its
        /// stop reason ("Run did not finish: …"), which is the part a caller acts on.
        /// </summary>
        private static string LastState(Session session)
        {
            if (session.Events == null || session.Events.Count == 0)
                return string.Empty;

            for (int i = session.Events.Count - 1; i >= 0; i--)
            {
                SessionEvent evt = session.Events[i];

                if (evt != null && !string.IsNullOrWhiteSpace(evt.State))
                    return evt.State;
            }

            return string.Empty;
        }

        #endregion

        #region Helpers

        private static bool IsTrue(string value)
        {
            return !string.IsNullOrWhiteSpace(value)
                   && string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Read a named input, tolerating the case a model happens to use.</summary>
        private static string GetInput(Configuration inputs, string key)
        {
            if (inputs == null || inputs.Pairs == null)
                return null;

            foreach (ConfigPair pair in inputs.Pairs)
            {
                if (pair != null && string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value;
            }

            return null;
        }

        #endregion
    }
}
