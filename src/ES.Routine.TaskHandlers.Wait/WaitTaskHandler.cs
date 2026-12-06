using ES.Routine.Interfaces;
using Fe.Core;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace ES.Routine.TaskHandlers.WaitTask
{
    /// <summary>
    /// Parks a run until a given moment.
    ///
    /// This is the step that makes a routine capable of work with a long tail: dispatch the
    /// cleaner, wait, then check whether the cleaner turned up. Without it a routine can
    /// only do things that finish inside one pass.
    ///
    /// The run is not held in memory while it waits. It is written down with the moment it
    /// is due and the state <c>waiting</c>, and the scheduler starts it again when that
    /// moment passes — so a restart, or a week, changes nothing. Everything the run has
    /// assembled so far (its tape, its step) is still there when it resumes.
    ///
    /// <code>
    /// Wait For     WaitSeconds=60                        resume in a minute
    /// Wait For     WaitDays=7, WaitReason=confirm crew   resume in a week
    /// Wait Until   WaitUntil=2026-10-03T14:00:00Z        resume at a stated moment
    /// </code>
    ///
    /// The parameters are a duration where it is cheapest to test and a real window where
    /// it matters: the same step tested with <c>WaitSeconds=60</c> on the homelab is the
    /// step that waits a week in production.
    /// </summary>
    public class WaitTaskHandler : IRoutineTaskHandler, IRoutinePause
    {
        #region Constants
        const string TASK_COMMAND_ID = "Wait";

        const string FOR_CLI_ARG = "For";
        const string UNTIL_CLI_ARG = "Until";

        const string SECONDS_PARAM = "WaitSeconds";
        const string MINUTES_PARAM = "WaitMinutes";
        const string HOURS_PARAM = "WaitHours";
        const string DAYS_PARAM = "WaitDays";
        const string UNTIL_PARAM = "WaitUntil";
        const string REASON_PARAM = "WaitReason";

        /// <summary>
        /// The longest a single wait may park a run. Not a feature limit — a guard against
        /// a typed duration that is a mistake (WaitDays=100000) quietly parking a run for
        /// years where nothing will ever look at it again. Raise it if a real window needs
        /// more.
        /// </summary>
        public const int MAX_WAIT_DAYS = 30;
        #endregion

        #region Members
        Dictionary<string, IList<TaskParameter>> _parametersForCliArgs = new Dictionary<string, IList<TaskParameter>>()
        {
            { FOR_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(SECONDS_PARAM, "How long to park the run. Seconds, because that is the one "
                                     + "that makes a test quick.", "60", TaskParameterKind.Duration),

                    // A duration is cumulative: WaitDays=1 with WaitHours=2 is 26 hours.
                    TaskParameter.Optional(MINUTES_PARAM, "Added to the wait.", "5", TaskParameterKind.Duration),
                    TaskParameter.Optional(HOURS_PARAM, "Added to the wait.", "2", TaskParameterKind.Duration),
                    TaskParameter.Optional(DAYS_PARAM, "Added to the wait — 30 days is the cap.", "1",
                                           TaskParameterKind.Duration),
                    TaskParameter.Optional(REASON_PARAM, "Why the run is waiting. Shown in the history.",
                                           "waiting for the crew to confirm")
                }
            },
            { UNTIL_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(UNTIL_PARAM, "The moment to resume. No offset means UTC.",
                                     "2026-10-03T14:00:00Z", TaskParameterKind.DateTime),
                    TaskParameter.Optional(REASON_PARAM, "Why the run is waiting. Shown in the history.")
                }
            }
        };
        #endregion

        #region Properties
        public string TaskCommandId => TASK_COMMAND_ID;

        public IList<string> AvailableCliArgs => new List<string>() { FOR_CLI_ARG, UNTIL_CLI_ARG };

        public IDictionary<string, IList<TaskParameter>> ParametersForCliArg => _parametersForCliArgs;
        #endregion

        #region Task
        /// <summary>
        /// Nothing to do but check the parameters make sense. The run is parked by the
        /// runner, after this returns, using <see cref="TryGetResumeAt"/> — this handler
        /// cannot reach the run from here.
        /// </summary>
        public bool ExecuteTask(string taskCommandString, Configuration config)
        {
            try
            {
                if (config == null)
                {
                    Logging.Error($"{TASK_COMMAND_ID} task has no configuration to read from.");

                    return false;
                }

                string method = MethodOf(taskCommandString);

                if (!TryGetResumeAt(taskCommandString, config, DateTime.UtcNow, out DateTime resumeAt, out string note, out string error))
                {
                    Logging.Error($"{TASK_COMMAND_ID} {method} is unusable: {error}");

                    return false;
                }

                Logging.Info($"{TASK_COMMAND_ID} {method} will park this run until {resumeAt:yyyy-MM-dd HH:mm:ss} UTC. {note}");

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to execute {TASK_COMMAND_ID} task command {taskCommandString}", exc);

                return false;
            }
        }

        /// <summary>
        /// When to resume. Pure: it reads the command and the values and nothing else, so a
        /// shared handler instance cannot carry one run's horizon into another.
        /// </summary>
        public bool TryGetResumeAt(string taskCommandString, Configuration config, DateTime nowUtc, out DateTime resumeAtUtc, out string note)
        {
            return TryGetResumeAt(taskCommandString, config, nowUtc, out resumeAtUtc, out note, out _);
        }

        private bool TryGetResumeAt(string taskCommandString, Configuration config, DateTime nowUtc, out DateTime resumeAtUtc, out string note, out string error)
        {
            resumeAtUtc = DateTime.MinValue;
            note = string.Empty;
            error = string.Empty;

            if (config == null)
            {
                error = "no configuration";

                return false;
            }

            string method = MethodOf(taskCommandString);
            string reason = ReadValue(config, REASON_PARAM);

            if (string.Equals(method, UNTIL_CLI_ARG, StringComparison.OrdinalIgnoreCase))
            {
                string until = ReadValue(config, UNTIL_PARAM);

                if (string.IsNullOrWhiteSpace(until))
                {
                    error = $"{UNTIL_PARAM} is required and was empty";

                    return false;
                }

                // No offset means UTC. AdjustToUniversal converts an offset that is given,
                // so a stated local time is honoured rather than silently read as UTC.
                if (!DateTime.TryParse(until.Trim(), CultureInfo.InvariantCulture,
                                       DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                                       out DateTime parsed))
                {
                    error = $"{UNTIL_PARAM} [{until}] is not a date and time I can read "
                            + "(use ISO 8601, e.g. 2026-10-03T14:00:00Z)";

                    return false;
                }

                if (parsed <= nowUtc)
                {
                    error = $"{UNTIL_PARAM} [{parsed:yyyy-MM-dd HH:mm:ss} UTC] has already passed";

                    return false;
                }

                resumeAtUtc = parsed;
                note = Describe(nowUtc, parsed, reason);

                return true;
            }

            if (!string.Equals(method, FOR_CLI_ARG, StringComparison.OrdinalIgnoreCase))
            {
                error = $"unknown method [{method}]";

                return false;
            }

            TimeSpan duration = TimeSpan.Zero;
            bool any = false;

            foreach (string key in new[] { SECONDS_PARAM, MINUTES_PARAM, HOURS_PARAM, DAYS_PARAM })
            {
                string raw = ReadValue(config, key);

                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || value < 0)
                {
                    error = $"{key} [{raw}] is not a number of {key.Replace("Wait", string.Empty).ToLowerInvariant()}";

                    return false;
                }

                any = true;

                if (string.Equals(key, SECONDS_PARAM, StringComparison.OrdinalIgnoreCase)) duration += TimeSpan.FromSeconds(value);
                else if (string.Equals(key, MINUTES_PARAM, StringComparison.OrdinalIgnoreCase)) duration += TimeSpan.FromMinutes(value);
                else if (string.Equals(key, HOURS_PARAM, StringComparison.OrdinalIgnoreCase)) duration += TimeSpan.FromHours(value);
                else duration += TimeSpan.FromDays(value);
            }

            if (!any || duration <= TimeSpan.Zero)
            {
                error = $"give a duration: {SECONDS_PARAM}, or {MINUTES_PARAM} / {HOURS_PARAM} / {DAYS_PARAM} (they add up)";

                return false;
            }

            if (duration > TimeSpan.FromDays(MAX_WAIT_DAYS))
            {
                error = $"the wait is longer than {MAX_WAIT_DAYS} days, which is more likely a mistake than a plan";

                return false;
            }

            resumeAtUtc = nowUtc.Add(duration);
            note = Describe(nowUtc, resumeAtUtc, reason);

            return true;
        }

        /// <summary>The line the operator reads in the run's history.</summary>
        private static string Describe(DateTime nowUtc, DateTime resumeAtUtc, string reason)
        {
            TimeSpan wait = resumeAtUtc - nowUtc;

            string howLong = wait.TotalDays >= 1
                ? $"{wait.TotalDays:0.##} day(s)"
                : wait.TotalHours >= 1
                    ? $"{wait.TotalHours:0.##} hour(s)"
                    : $"{wait.TotalMinutes:0.##} minute(s)";

            return $"Waiting {howLong} until {resumeAtUtc:yyyy-MM-dd HH:mm:ss} UTC"
                   + (string.IsNullOrWhiteSpace(reason) ? string.Empty : $" — {reason.Trim()}");
        }

        private static string MethodOf(string taskCommandString)
        {
            string[] parts = (taskCommandString ?? string.Empty).Split(' ');

            return parts.Length < 2 ? string.Empty : parts[1];
        }

        private static string ReadValue(Configuration config, string key)
        {
            foreach (ConfigPair pair in config.Pairs)
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value;

            return string.Empty;
        }
        #endregion
    }
}