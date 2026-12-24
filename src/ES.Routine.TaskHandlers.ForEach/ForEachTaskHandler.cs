using ES.Routine.Interfaces;
using Fe.Core;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ES.Routine.TaskHandlers.ForEachTask
{
    /// <summary>
    /// Runs the same work once per item, instead of one hand-written task per item.
    ///
    /// This is a routine's ability to REPEAT. It was done by hand when Knowledge Base Verification was split
    /// into five per-host tasks, each a copy of the same prompt with one word changed — the classic sign of a
    /// missing loop. Adding a sixth host should be one comma, not a sixth task.
    ///
    /// <code>
    /// ForEach Over   EachItems=host-one,host-two,host-four,host-three,the inference host
    ///                EachRoutine=KB Verify One Host
    ///                EachCarry=HostName
    ///                EachResultKey=KbVerifyResult
    /// </code>
    ///
    /// ⚠️ <b>This handler does not start anything.</b> A handler cannot: it is loaded into the runner, which
    /// owns the run store. It DECLARES the children through <see cref="IRoutineFanOut"/> and parks itself
    /// through <see cref="IRoutinePause"/>; the runner starts them, keeps this run alive, and writes their
    /// results back onto this run's tape when they have all finished. See <see cref="FanOutTape"/>.
    ///
    /// ⚠️ <b>Each child gets the item and nothing else of the parent's values.</b> A child sees its own payload,
    /// so the item is bound under <c>EachCarry</c> (default <c>Item</c>) and the child routine names that —
    /// including inside an agent prompt, where <c>{HostName}</c> is replaced by the value (see AgentRun).
    ///
    /// ⚠️ <b>What happens when a child fails is the author's choice, and it is never silent.</b>
    /// <c>EachOnFailure=Continue</c> (the default) carries on and puts the failure in the results by name, so a
    /// following <c>Collect Into</c> still produces a complete digest; <c>EachFailedCount</c> goes on the tape,
    /// so a <c>Guard Check</c> can fail the run if the author wants that instead. <c>Stop</c> fails the parent as
    /// soon as the results are in, before the following steps run.
    /// </summary>
    public class ForEachTaskHandler : IRoutineTaskHandler, IRoutineFanOut, IRoutinePause, IRoutineSkip
    {
        #region Constants
        const string TASK_COMMAND_ID = "ForEach";
        const string OVER_CLI_ARG = "Over";

        const string ITEMS_PARAM = "EachItems";
        const string ITEMS_KEY_PARAM = "EachItemsKey";
        const string EMPTY_PARAM = "EachEmpty";
        const string EMPTY_CONTINUE = "Continue";
        const string ROUTINE_PARAM = "EachRoutine";
        const string CARRY_PARAM = FanOutTape.CARRY_PARAM;
        const string RESULT_KEY_PARAM = FanOutTape.RESULT_KEY_PARAM;
        const string MAX_PARAM = "EachMax";
        const string ONFAILURE_PARAM = FanOutTape.ONFAILURE_PARAM;

        const string COUNT_PARAM = FanOutTape.COUNT_KEY;

        /// <summary>
        /// Where the console gets the on-failure choices. A Choice names a set in the handler-values config file
        /// rather than a list in this class, so the owner can change what is offered without a redeploy.
        /// </summary>
        public const string ONFAILURE_SOURCE = "eachonfailure";

        public const string RUN_MESSAGE_PARAM = "RunMessage";

        const string DEFAULT_CARRY = FanOutTape.DEFAULT_CARRY;
        const string DEFAULT_RESULT_KEY = FanOutTape.DEFAULT_RESULT_KEY;
        const int DEFAULT_MAX = 20;

        /// <summary>
        /// How long the parent waits before looking again, when the join does not wake it first.
        ///
        /// ⚠️ The join normally brings it forward within a scheduler pass of the last child finishing, so this
        /// is a BACKSTOP rather than the mechanism — it exists so a parent whose children were all pruned or
        /// lost still makes progress (and fails loudly at the next step, saying what is missing) instead of
        /// waiting for ever.
        /// </summary>
        const int BACKSTOP_MINUTES = 60;
        #endregion

        #region Members
        Dictionary<string, IList<TaskParameter>> _parametersForCliArgs = new Dictionary<string, IList<TaskParameter>>()
        {
            { OVER_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.Optional(ITEMS_PARAM, "The items, comma-separated. One child run is started per item, "
                                     + "so adding a host is one comma — not another task. Give either this or EachItemsKey.",
                                     "host-a,host-b,host-c,host-d", TaskParameterKind.Text),
                    TaskParameter.Optional(ITEMS_KEY_PARAM, "Read the items from this run value instead of EachItems. "
                                           + "An empty value ends the run as skipped (unless EachEmpty=Continue).",
                                           "PendingIssues", TaskParameterKind.Keys),
                    TaskParameter.Optional(EMPTY_PARAM, "What an empty list does: Skip ends the run as 'nothing pending', Continue moves to the next step.", "Skip", TaskParameterKind.Choice, "eachempty"),
                    TaskParameter.In(ROUTINE_PARAM, "The routine to run once per item. It has to exist — a name "
                                     + "that matches nothing starts nothing.",
                                     "KB Verify One Host", TaskParameterKind.Reference, "routines"),
                    TaskParameter.Optional(CARRY_PARAM, "The name each item is bound to in the child run, which is "
                                           + "how the child knows which item it is. A child sees its own values "
                                           + "and nothing else of this run's.", DEFAULT_CARRY,
                                           TaskParameterKind.Text),
                    TaskParameter.Optional(RESULT_KEY_PARAM, "The name in the child's own values that holds its "
                                           + "answer — what this run gathers back.", DEFAULT_RESULT_KEY,
                                           TaskParameterKind.Text),
                    TaskParameter.Optional(MAX_PARAM, "What to do when the list is longer than this — a guard "
                                           + "against a list that is unexpectedly huge. The step is refused, "
                                           + "nothing is started.", DEFAULT_MAX.ToString(CultureInfo.InvariantCulture),
                                           TaskParameterKind.Number),
                    TaskParameter.Optional(ONFAILURE_PARAM, "What to do when a child did not finish cleanly: "
                                           + "carry on with the failures named in the results (Continue), or "
                                           + "fail this run once they are all in (Stop).",
                                           FanOutTape.ONFAILURE_CONTINUE, TaskParameterKind.Choice,
                                           ONFAILURE_SOURCE),

                    TaskParameter.Out(COUNT_PARAM, "How many child runs this step asked for.")
                }
            }
        };
        #endregion

        #region Properties
        public string TaskCommandId => TASK_COMMAND_ID;

        public IList<string> AvailableCliArgs => new List<string>() { OVER_CLI_ARG };

        public IDictionary<string, IList<TaskParameter>> ParametersForCliArg => _parametersForCliArgs;
        #endregion

        #region Task
        /// <summary>
        /// Read the list and record what the runner needs to start the children. Nothing is started here.
        ///
        /// Pure with respect to the run: everything comes from the command and the values, and nothing is held
        /// in a field — handler instances come from a class registry and may be shared between runs.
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

                if (!TryReadItems(config, out IList<string> items, out int max, out string itemsError))
                    return Fail(config, itemsError);

                string routine = (ReadValue(config, ROUTINE_PARAM) ?? string.Empty).Trim();

                if (routine.Length == 0)
                {
                    return Fail(config, $"{ROUTINE_PARAM} is required and was empty. Name the routine to run "
                                        + "once per item.");
                }

                // The runner reads these back when it starts the children and when it joins them, so what this
                // step decided is on the tape rather than in the runner's head.
                SetTapeValue(config, COUNT_PARAM, items.Count.ToString(CultureInfo.InvariantCulture));
                SetTapeValue(config, CARRY_PARAM, CarryName(config));
                SetTapeValue(config, RESULT_KEY_PARAM, ResultKey(config));
                SetTapeValue(config, ITEMS_PARAM, string.Join(",", items));

                Logging.Info($"{TASK_COMMAND_ID} {OVER_CLI_ARG}: {items.Count} child run(s) of [{routine}] to "
                             + $"start, one per item ({max} is the ceiling)");

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to execute {TASK_COMMAND_ID} task command {taskCommandString}", exc);

                return false;
            }
        }

        /// <summary>
        /// What to start: one run per item, each carrying the item and nothing else.
        ///
        /// ⚠️ The payload holds ONLY the item binding. A child that inherited this run's values would be able to
        /// name them, and "which values does a child actually have" would stop having an answer — the same rule
        /// a dispatch follows.
        /// </summary>
        public bool TryGetChildren(string taskCommandString, Configuration config, out IList<RoutineDispatchRequest> children)
        {
            children = new List<RoutineDispatchRequest>();

            if (config == null || !string.Equals(Method(taskCommandString), OVER_CLI_ARG, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!TryReadItems(config, out IList<string> items, out _, out _) || items.Count == 0)
                return false;

            string routine = (ReadValue(config, ROUTINE_PARAM) ?? string.Empty).Trim();

            if (routine.Length == 0)
                return false;

            string carry = CarryName(config);

            foreach (string item in items)
            {
                Configuration payload = new Configuration();

                payload.Pairs.Add(new ConfigPair() { Key = carry, Value = item });

                children.Add(new RoutineDispatchRequest()
                {
                    Routine = routine,
                    Payload = payload,
                    Reason = $"item [{item}]"
                });
            }

            return true;
        }

        /// <summary>
        /// Park the run: the children have been asked for, and the next thing this routine does must wait until
        /// they have all reported.
        ///
        /// ⚠️ The time returned is a BACKSTOP, not the mechanism — the runner's join wakes this run as soon as
        /// the last child finishes. It is here so that a parent whose children were lost still moves on and fails
        /// loudly at the following step rather than waiting for ever.
        /// </summary>
        public bool TryGetResumeAt(string taskCommandString, Configuration config, DateTime nowUtc,
                                   out DateTime resumeAtUtc, out string note)
        {
            resumeAtUtc = nowUtc;
            note = string.Empty;

            if (config == null || !string.Equals(Method(taskCommandString), OVER_CLI_ARG, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!TryReadItems(config, out IList<string> items, out _, out _) || items.Count == 0)
                return false;

            resumeAtUtc = nowUtc.AddMinutes(BACKSTOP_MINUTES);
            note = $"Waiting for {items.Count} child run(s) to finish";

            return true;
        }
        #endregion

        #region Reading the list
        /// <summary>
        /// The items, and the ceiling that was in force.
        ///
        /// ⚠️ The ceiling is checked HERE rather than at the join, because nothing should be started that the
        /// author did not sanction: a list that is unexpectedly huge is a defect, and a step that refuses
        /// before starting is the only version of that which leaves nothing behind.
        /// </summary>
        private static bool TryReadItems(Configuration config, out IList<string> items, out int max, out string error)
        {
            items = new List<string>();
            error = null;
            max = ReadMax(config);

            string raw;

            string itemsKey = (ReadValue(config, ITEMS_KEY_PARAM) ?? string.Empty).Trim();

            if (itemsKey.Length > 0)
            {
                raw = (ReadValue(config, itemsKey) ?? string.Empty).Trim();

                if (raw.Length == 0)
                    return true; // nothing pending; ExecuteTask writes count 0 and IRoutineSkip ends the run
            }
            else
            {
                raw = (ReadValue(config, ITEMS_PARAM) ?? string.Empty).Trim();

                if (raw.Length == 0)
                {
                    error = $"{ITEMS_PARAM} is required and was empty. Name the items to repeat over "
                            + "(e.g. EachItems=host-one,host-two,host-four) or name a run value with "
                            + $"{ITEMS_KEY_PARAM}.";

                    return false;
                }
            }

            foreach (string part in raw.Split(new char[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string item = part.Trim();

                if (item.Length > 0)
                    items.Add(item);
            }

            if (items.Count == 0)
            {
                if (itemsKey.Length > 0)
                    return true; // empty run value means nothing pending; IRoutineSkip ends the run

                error = $"{ITEMS_PARAM} [{raw}] named no items to repeat over.";

                return false;
            }

            if (items.Count > max)
            {
                error = $"{ITEMS_PARAM} names {items.Count} items, which is more than the {max} this step allows. "
                        + $"Start the work by hand, or raise {MAX_PARAM} deliberately.";

                return false;
            }

            return true;
        }

        private static int ReadMax(Configuration config)
        {
            string raw = (ReadValue(config, MAX_PARAM) ?? string.Empty).Trim();

            if (raw.Length == 0)
                return DEFAULT_MAX;

            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int max) || max <= 0)
            {
                Logging.Warn($"{TASK_COMMAND_ID}: {MAX_PARAM} [{raw}] is not a positive number; using {DEFAULT_MAX}");

                return DEFAULT_MAX;
            }

            return max;
        }

        private static string CarryName(Configuration config)
        {
            string carry = (ReadValue(config, CARRY_PARAM) ?? string.Empty).Trim();

            return carry.Length == 0 ? DEFAULT_CARRY : carry;
        }

        private static string ResultKey(Configuration config)
        {
            string key = (ReadValue(config, RESULT_KEY_PARAM) ?? string.Empty).Trim();

            return key.Length == 0 ? DEFAULT_RESULT_KEY : key;
        }

        /// <summary>An empty list read from a run value means there is nothing pending — skip the run.</summary>
        public bool TryGetSkip(string taskCommandString, Configuration config, out string note)
        {
            note = null;

            if (config == null || !string.Equals(Method(taskCommandString), OVER_CLI_ARG, StringComparison.OrdinalIgnoreCase))
                return false;

            string count = (ReadValue(config, COUNT_PARAM) ?? string.Empty).Trim();

            if (count == "0")
            {
                if (string.Equals((ReadValue(config, EMPTY_PARAM) ?? string.Empty).Trim(), EMPTY_CONTINUE, StringComparison.OrdinalIgnoreCase))
                    return false;

                note = "No items to repeat over — nothing pending.";
                return true;
            }

            return false;
        }

        /// <summary>The method a command names — "ForEach Over" is the method "Over".</summary>
        private static string Method(string taskCommandString)
        {
            string[] parts = (taskCommandString ?? string.Empty)
                .Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            return parts.Length > 1 ? parts[1] : string.Empty;
        }
        #endregion

        #region Tape
        /// <summary>
        /// ⚠️ The tape carries every earlier step's PARAMETERS as well as their outputs — the runner puts each
        /// task's parameters on it as the run reaches that step — so a key can appear more than once and this
        /// takes the LAST one. The newest value is the current step's own parameter, which is the one the step
        /// was written with.
        /// </summary>
        private static string ReadValue(Configuration config, string key)
        {
            if (config == null || config.Pairs == null)
                return string.Empty;

            string found = string.Empty;

            foreach (ConfigPair pair in config.Pairs)
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    found = pair.Value;

            return found;
        }

        /// <summary>
        /// Write an output. The most recent pair for the key is updated in place rather than a second pair being
        /// added, so a run's outputs do not accumulate duplicates of themselves.
        /// </summary>
        private static void SetTapeValue(Configuration config, string key, string value)
        {
            ConfigPair latest = null;

            foreach (ConfigPair pair in config.Pairs)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    latest = pair;
            }

            if (latest != null)
            {
                latest.Value = value;

                return;
            }

            config.Pairs.Add(new ConfigPair() { Key = key, Value = value });
        }

        /// <summary>A defect in the routine: the reason goes where the runner looks, and the run fails.</summary>
        private static bool Fail(Configuration config, string reason)
        {
            SetTapeValue(config, RUN_MESSAGE_PARAM, reason);

            Logging.Warn($"{TASK_COMMAND_ID} {OVER_CLI_ARG}: {reason}");

            return false;
        }
        #endregion
    }
}