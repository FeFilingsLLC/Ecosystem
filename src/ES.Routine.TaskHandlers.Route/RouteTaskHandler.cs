using ES.Routine.Interfaces;
using Fe.Core;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Text;

namespace ES.Routine.TaskHandlers.RouteTask
{
    /// <summary>
    /// Reads a decision and starts the routine that acts on it.
    ///
    /// This is how a chain is built. The intake routine does one job — work out what the
    /// message is — and hands it to the routine that does that job. The alternative, one
    /// long routine with branches, needs a language for jumps and loops; routines starting
    /// routines needs none, and each piece stays short enough to read and test on its own.
    ///
    /// <code>
    /// Route To   RouteKey=Decision
    ///            RouteMap=handle=frontdesk-reply;maintenance=dispatch-cleaning;roger=escalate-roger
    ///            RouteCarry=ClientMessage,ClientName
    /// </code>
    ///
    /// A step that routes ENDS its run: the decision has been made and the work now belongs
    /// to the routine that was started.
    ///
    /// ⚠️ <b>Only the values named in RouteCarry travel.</b> The whole tape is deliberately
    /// not forwarded — an agent downstream should see its own payload and nothing else, and
    /// naming what travels is what keeps that true as a chain grows.
    /// </summary>
    public class RouteTaskHandler : IRoutineTaskHandler, IRoutineDispatch
    {
        #region Constants
        const string TASK_COMMAND_ID = "Route";
        const string TO_CLI_ARG = "To";

        const string ROUTE_KEY_PARAM = "RouteKey";
        const string ROUTE_MAP_PARAM = "RouteMap";
        const string ROUTE_DEFAULT_PARAM = "RouteDefault";
        const string ROUTE_CARRY_PARAM = "RouteCarry";
        #endregion

        #region Members
        Dictionary<string, IList<TaskParameter>> _parametersForCliArgs = new Dictionary<string, IList<TaskParameter>>()
        {
            { TO_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(ROUTE_KEY_PARAM, "The value that was decided — a name the run already holds.",
                                     "Decision", TaskParameterKind.Keys),
                    TaskParameter.In(ROUTE_MAP_PARAM, "value=routineName;value=routineName — split on the first '='.",
                                     "handle=frontdesk-reply;maintenance=dispatch-cleaning"),
                    TaskParameter.Optional(ROUTE_CARRY_PARAM, "Values to pass to the routine that takes over. Only "
                                           + "what is named here travels.", "ClientMessage,ClientName",
                                           TaskParameterKind.Keys),
                    TaskParameter.Optional(ROUTE_DEFAULT_PARAM, "Where to go when the decision matches nothing.",
                                           "escalate-roger", TaskParameterKind.Reference, "routines")
                }
            }
        };
        #endregion

        #region Properties
        public string TaskCommandId => TASK_COMMAND_ID;

        public IList<string> AvailableCliArgs => new List<string>() { TO_CLI_ARG };

        public IDictionary<string, IList<TaskParameter>> ParametersForCliArg => _parametersForCliArgs;
        #endregion

        #region Task
        /// <summary>
        /// Decide where this goes, and fail the step when it goes nowhere.
        ///
        /// A decision that matches no route and has no default is a defect — a typo in the
        /// map, or an agent that answered something nobody planned for. Leaving the run to
        /// end quietly would look like success, and nobody re-reads a successful run.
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

                if (!Resolve(config, out RoutineDispatchRequest dispatch, out string note, out string error))
                {
                    Logging.Error($"{TASK_COMMAND_ID} {TO_CLI_ARG} cannot route this run: {error}");

                    // The reason travels to the run's history, so the failure says what was
                    // decided as well as that it was not understood.
                    SetTapeValue(config, RUN_MESSAGE_PARAM, error);

                    return false;
                }

                Logging.Info($"{TASK_COMMAND_ID} {TO_CLI_ARG}: {note}");

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to execute {TASK_COMMAND_ID} task command {taskCommandString}", exc);

                return false;
            }
        }

        /// <summary>
        /// The same decision, handed to the runner. Pure, like the pause: handler
        /// instances come from a class registry and may be shared between runs.
        /// </summary>
        public bool TryGetDispatches(string taskCommandString, Configuration config, out IList<RoutineDispatchRequest> dispatches)
        {
            dispatches = new List<RoutineDispatchRequest>();

            if (config == null)
                return false;

            if (!Resolve(config, out RoutineDispatchRequest dispatch, out _, out string error))
            {
                Logging.Error($"{TASK_COMMAND_ID} {TO_CLI_ARG} cannot route this run: {error}");

                return false;
            }

            dispatches.Add(dispatch);

            return true;
        }
        #endregion

        #region Routing

        /// <summary>
        /// What was decided, where that goes, and what travels with it.
        /// </summary>
        private static bool Resolve(Configuration config, out RoutineDispatchRequest dispatch, out string note, out string error)
        {
            dispatch = null;
            note = string.Empty;
            error = string.Empty;

            string routeKey = ReadValue(config, ROUTE_KEY_PARAM);
            string routeMap = ReadValue(config, ROUTE_MAP_PARAM);
            string routeDefault = ReadValue(config, ROUTE_DEFAULT_PARAM);

            if (string.IsNullOrWhiteSpace(routeKey))
            {
                error = $"{ROUTE_KEY_PARAM} is required and was empty";

                return false;
            }

            if (string.IsNullOrWhiteSpace(routeMap) && string.IsNullOrWhiteSpace(routeDefault))
            {
                error = $"give {ROUTE_MAP_PARAM} (value=routineName;value=routineName), or a {ROUTE_DEFAULT_PARAM} to fall back on";

                return false;
            }

            string decision = ReadValue(config, routeKey);

            if (string.IsNullOrWhiteSpace(decision))
            {
                error = $"[{routeKey}] holds nothing to route on";

                return false;
            }

            string wanted = Normalize(decision);
            string target = null;
            string matched = null;

            foreach (KeyValuePair<string, string> route in ParseMap(routeMap))
            {
                if (!string.Equals(Normalize(route.Key), wanted, StringComparison.OrdinalIgnoreCase))
                    continue;

                matched = route.Key;
                target = route.Value;

                break;
            }

            if (target == null && !string.IsNullOrWhiteSpace(routeDefault))
            {
                matched = "(no match — default)";
                target = routeDefault.Trim();
            }

            if (target == null)
            {
                // Naming what was decided and what the map holds is the difference between a
                // message an operator can act on and one they have to go and investigate.
                error = $"[{routeKey}] is [{decision}], which matches no route "
                        + $"({DescribeMap(routeMap)}) and there is no {ROUTE_DEFAULT_PARAM}";

                return false;
            }

            Configuration payload = new Configuration();

            foreach (string key in ReadValue(config, ROUTE_CARRY_PARAM).Split(','))
            {
                string name = key.Trim();

                if (string.IsNullOrWhiteSpace(name))
                    continue;

                string value = ReadValue(config, name);

                if (string.IsNullOrWhiteSpace(value))
                {
                    error = $"{ROUTE_CARRY_PARAM} names [{name}], which is not on this run's values";

                    return false;
                }

                payload.Pairs.Add(new ConfigPair() { Key = name, Value = value });
            }

            dispatch = new RoutineDispatchRequest()
            {
                Routine = target,
                Payload = payload,
                Reason = $"[{routeKey}] is [{matched}] -> {target}"
            };

            note = $"[{routeKey}] is [{decision}] -> {target} ({payload.Pairs.Count} value(s) carried)";

            return true;
        }

        /// <summary>
        /// "value=routineName;value=routineName". Split on the FIRST '=' so a routine name
        /// containing '=' or ':' survives — a routine name is text an operator chooses, and
        /// two of the live ones contain a colon.
        /// </summary>
        private static IEnumerable<KeyValuePair<string, string>> ParseMap(string map)
        {
            foreach (string entry in (map ?? string.Empty).Split(';'))
            {
                if (string.IsNullOrWhiteSpace(entry))
                    continue;

                int separator = entry.IndexOf('=');

                if (separator <= 0 || separator == entry.Length - 1)
                    continue;

                yield return new KeyValuePair<string, string>(
                    entry.Substring(0, separator).Trim(),
                    entry.Substring(separator + 1).Trim());
            }
        }

        private static string DescribeMap(string map)
        {
            List<string> values = new List<string>();

            foreach (KeyValuePair<string, string> route in ParseMap(map))
                values.Add(route.Key);

            return values.Count == 0 ? "the map is empty" : "known: " + string.Join(", ", values);
        }

        /// <summary>
        /// A plain answer, forgivingly read. A model told to reply with one word still
        /// returns "maintenance" with a trailing newline, or wrapped in quotes — trimming
        /// and unwrapping those is not papering over a mistake, it is accepting the answer
        /// that was actually given.
        ///
        /// Separator differences are the same answer too: a decision written as
        /// "request changes", "REQUEST_CHANGES" or "request-changes" is one decision, and a
        /// route map must not fail because the author used spaces and the model used
        /// underscores (or the reverse). Runs of whitespace, '_' and '-' collapse to a single
        /// '_' so both sides of the comparison are read the same way. Word order and wording
        /// are deliberately left alone: "changes requested" is not silently made equal to
        /// "request changes" — that is an alias for the route map to state explicitly.
        /// </summary>
        private static string Normalize(string value)
        {
            string result = (value ?? string.Empty).Trim();

            if (result.Length >= 2
                && ((result.StartsWith("\"", StringComparison.Ordinal) && result.EndsWith("\"", StringComparison.Ordinal))
                    || (result.StartsWith("'", StringComparison.Ordinal) && result.EndsWith("'", StringComparison.Ordinal))))
            {
                result = result.Substring(1, result.Length - 2).Trim();
            }

            StringBuilder normalized = new StringBuilder(result.Length);
            bool separator = false;

            foreach (char character in result)
            {
                if (char.IsWhiteSpace(character) || character == '_' || character == '-')
                {
                    separator = normalized.Length > 0;
                    continue;
                }

                if (separator)
                {
                    normalized.Append('_');
                    separator = false;
                }

                normalized.Append(character);
            }

            return normalized.ToString();
        }

        private static string ReadValue(Configuration config, string key)
        {
            foreach (ConfigPair pair in config.Pairs)
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value;

            return string.Empty;
        }

        /// <summary>Where a handler leaves the reason for its own failure.</summary>
        public const string RUN_MESSAGE_PARAM = "RunMessage";

        private static void SetTapeValue(Configuration config, string key, string value)
        {
            foreach (ConfigPair pair in config.Pairs)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    pair.Value = value;

                    return;
                }
            }

            config.Pairs.Add(new ConfigPair() { Key = key, Value = value });
        }
        #endregion
    }
}