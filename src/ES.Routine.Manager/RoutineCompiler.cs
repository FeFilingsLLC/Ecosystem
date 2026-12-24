using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using ES.Routine.Interfaces;
using EPR = ES.Proto.Routine;
using Fe.Proto.Config;

namespace ES.Routine.Manager
{
    /// <summary>
    /// Compile a small declarative SPEC into a stored routine.
    ///
    /// Why a compiler at all: the stored routine is a list of tasks whose parameters are free-form key/value
    /// pairs, which is exactly the shape a person writes by hand and an agent cannot guess. The spec is the
    /// shape a caller can reason about — "run this agent with this prompt", "stop if that came back empty" —
    /// and the compiler is where the guessing and the four lint rules live.
    ///
    /// ⚠️ The lint rules are not style. Each one is a mistake that shipped:
    ///   L1 a `{Key}` in a prompt that a LATER step produces — the model is handed the literal text.
    ///   L2 a prompt that names one agent while the step runs another ("assign it to software-1" in the
    ///      software-3 step) — the run dies at the new step instead of the old one.
    ///   L3 a description with its own idea of when the routine runs — the CyborgAge routine said 06:30 for
    ///      five weeks while its cron said 04:30, and prose is what a person reads.
    ///   L4 a step told to read the board before the step that fetched it.
    ///
    /// Refuse only what cannot work; warn about the rest. The owner's rule, and the reason L1/L4 warn: a
    /// placeholder may legitimately name a value the TRIGGER will supply, which cannot be known statically.
    /// </summary>
    public static class RoutineCompiler
    {
        #region Constants

        // The STORED form of a command is "<handler id> <method>", so these are the three shorthands spelled
        // the way the manager stores them: Agent Run, Guard Check, Notify Send. The handler ids come from the
        // handlers themselves (Agent, Guard, Notify) — a shorthand that invented its own spelling would compile
        // to a command nothing answers to.
        public const string AGENT_COMMAND = "Agent Run";
        public const string GUARD_COMMAND = "Guard Check";
        public const string NOTIFY_COMMAND = "Notify Send";
        const string HTTP_HANDLER = "Http";

        const string ID_PATTERN = @"^[a-z0-9][a-z0-9\-]{1,62}$";
        static readonly Regex Placeholder = new Regex(@"\{([A-Za-z][A-Za-z0-9_]*)\}", RegexOptions.Compiled);
        static readonly Regex Clockish = new Regex(@"(\d{1,2}:\d{2})|(\bruns? at\b)|(\bevery (day|monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        static readonly Regex Boardish = new Regex(@"\b(card|board)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// The estate's numbered agent ids (`software-3`, `agent-7`). Recognised WITHOUT the roster, because the
        /// defect this catches was a prompt naming `software-1` — an id that had already been retired, so a
        /// roster-only check would have found nothing to compare against and passed.
        /// </summary>
        static readonly Regex AgentLike = new Regex(@"\b(?:software|agent)-\d+\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        #endregion

        #region Result

        public sealed class Result
        {
            public EPR.Routine Routine { get; set; }
            public List<string> Errors { get; } = new List<string>();
            public List<string> Warnings { get; } = new List<string>();
            public bool CanSave => Errors.Count == 0 && Routine != null;
            /// <summary>The sentence the compiler wrote into the description, for a caller to echo back.</summary>
            public string Timing { get; set; } = string.Empty;
        }

        #endregion

        #region Compile

        public static Result Compile(string json, IList<IRoutineTaskHandler> handlers, RoutineValidation.Values values,
                                     string author = null)
        {
            Result result = new Result();

            if (string.IsNullOrWhiteSpace(json))
            {
                result.Errors.Add("There is no spec to compile.");

                return result;
            }

            JsonDocument document;

            try
            {
                document = JsonDocument.Parse(json);
            }
            catch (JsonException exc)
            {
                result.Errors.Add($"The spec is not valid JSON: {exc.Message}");

                return result;
            }

            using (document)
            {
                JsonElement root = document.RootElement;

                if (root.ValueKind != JsonValueKind.Object)
                {
                    result.Errors.Add("The spec must be a JSON object.");

                    return result;
                }

                EPR.Routine routine = new EPR.Routine
                {
                    Routineid = Text(root, "id"),
                    Routinename = Text(root, "name"),
                    Draft = true,
                    Author = author ?? "unknown"
                };

                if (string.IsNullOrWhiteSpace(routine.Routineid))
                    result.Errors.Add("The spec needs an \"id\" — a short slug, e.g. cyborgage-weekly-audit.");
                else if (!Regex.IsMatch(routine.Routineid, ID_PATTERN))
                    result.Errors.Add($"[{routine.Routineid}] is not a usable id: lowercase letters, digits and "
                                      + "hyphens only, starting with a letter or digit, at most 63 characters.");

                if (string.IsNullOrWhiteSpace(routine.Routinename))
                    result.Errors.Add("The spec needs a \"name\" — the line a person reads in the list.");

                string description = Text(root, "description") ?? string.Empty;

                if (!string.IsNullOrEmpty(description) && Clockish.IsMatch(description))
                {
                    // L3. The compiler owns the timing sentence, so it cannot disagree with the cron.
                    result.Errors.Add("The description must not say when the routine runs — the compiler writes "
                                      + "that sentence from the cron. Remove the timing words (\"runs at\", "
                                      + "\"06:30\", \"every day\") from the description.");
                }

                ApplyTrigger(root, routine, result);

                if (string.IsNullOrEmpty(routine.Notifyonfail))
                    routine.Notifyonfail = Text(root, "notifyOnFail") ?? string.Empty;

                // Which groups it is filed under. Optional: a spec that says nothing leaves the routine
                // ungrouped, and RoutineWriter carries the stored grouping forward on an update.
                routine.Groups.AddRange(Groups(root, result));

                routine.Allowconcurrent = Flag(root, "allowConcurrent");
                routine.Maxconcurrent = Number(root, "maxConcurrent") ?? 0;

                List<Step> steps = ReadSteps(root, handlers, result);

                for (int index = 0; index < steps.Count; index++)
                    routine.Tasks.Add(steps[index].Task);

                Lint(steps, values, result);

                string timing = TimingSentence(routine);

                result.Timing = timing;
                routine.Description = string.IsNullOrWhiteSpace(description)
                    ? timing
                    : description.Trim().TrimEnd('.') + ". " + timing;

                // ⚠️ Set unconditionally: CanSave is "no errors AND a routine exists", so gating the assignment
                // on CanSave made it false for every spec — the check could never pass once.
                result.Routine = routine;

                return result;
            }
        }

        #endregion

        #region Spec reading

        sealed class Step
        {
            public EPR.RoutineTask Task { get; set; }
            public int Index { get; set; }
            public string Command { get; set; }
            public string AgentId { get; set; }
            public string Prompt { get; set; }
            public string Produces { get; set; }

            /// <summary>
            /// The tape keys this step writes, as the run will actually write them. A step that renames its
            /// output writes ONE key (the chosen name); a step whose handler writes fixed names writes those,
            /// whatever the spec asked for.
            /// </summary>
            public List<string> TapeKeys { get; } = new List<string>();

            public bool IsBoardFetch { get; set; }
        }

        static void ApplyTrigger(JsonElement root, EPR.Routine routine, Result result)
        {
            string cron = null;
            string mode = null;

            if (root.TryGetProperty("trigger", out JsonElement trigger))
            {
                if (trigger.ValueKind == JsonValueKind.String)
                {
                    string value = trigger.GetString() ?? string.Empty;

                    if (value.Equals("on-demand", StringComparison.OrdinalIgnoreCase)
                        || value.Equals("triggered", StringComparison.OrdinalIgnoreCase))
                    {
                        mode = "triggered";
                    }
                    else
                    {
                        cron = value;
                    }
                }
                else if (trigger.ValueKind == JsonValueKind.Object)
                {
                    cron = Text(trigger, "cron");
                    mode = Text(trigger, "mode");
                }
            }

            if (string.IsNullOrWhiteSpace(cron))
                cron = Text(root, "cron");

            if (string.IsNullOrWhiteSpace(mode))
                mode = Text(root, "mode");

            mode = string.IsNullOrWhiteSpace(mode) ? "schedule" : mode.Trim().ToLowerInvariant();

            if (mode != "schedule" && mode != "triggered" && mode != "both")
                result.Errors.Add($"\"mode\" is [{mode}]; it must be schedule, triggered or both.");

            if ((mode == "schedule" || mode == "both") && string.IsNullOrWhiteSpace(cron))
            {
                result.Errors.Add("A scheduled routine needs a cron — five fields, e.g. \"30 4 * * *\".");

                return;
            }

            if (!string.IsNullOrWhiteSpace(cron) && !CronLooksSane(cron, out string cronError))
            {
                result.Errors.Add(cronError);

                return;
            }

            routine.Triggermode = mode;

            if (!string.IsNullOrWhiteSpace(cron))
            {
                routine.Schedule = new EPR.Schedule
                {
                    Cron = cron.Trim(),
                    Repeats = mode == "schedule" || mode == "both"
                };
            }
        }

        /// <summary>
        /// Five fields, numbers in range. Deliberately not a full cron expression parser: what the scheduler
        /// does with a valid cron is its business, and a wrong-but-parseable expression is a run at a silly hour,
        /// not a broken routine. What is refused is a string the scheduler cannot parse at all.
        /// </summary>
        static bool CronLooksSane(string cron, out string error)
        {
            error = null;
            string[] fields = cron.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            if (fields.Length != 5)
            {
                error = $"The cron [{cron}] has {fields.Length} field(s); a cron is five: minute hour day month weekday.";

                return false;
            }

            (int Max, int Min, string Name)[] limits =
            {
                (59, 0, "minute"), (23, 0, "hour"), (31, 1, "day of month"), (12, 1, "month"), (7, 0, "weekday")
            };

            for (int index = 0; index < 5; index++)
            {
                if (fields[index] == "*")
                    continue;

                // Every numeric run in the field (supports 1-5, *,*/10, 1,2,3) must be inside its range.
                foreach (Match number in Regex.Matches(fields[index], @"\d+"))
                {
                    if (!int.TryParse(number.Value, out int value) || value < limits[index].Min || value > limits[index].Max)
                    {
                        error = $"The cron [{cron}]: {number.Value} is not a valid {limits[index].Name} "
                                + $"({limits[index].Min}-{limits[index].Max}).";

                        return false;
                    }
                }

                if (!Regex.IsMatch(fields[index], @"^[0-9*/,\-A-Za-z]+$"))
                {
                    error = $"The cron [{cron}]: [{fields[index]}] is not something a cron field can hold.";

                    return false;
                }
            }

            return true;
        }

        static List<Step> ReadSteps(JsonElement root, IList<IRoutineTaskHandler> handlers, Result result)
        {
            List<Step> steps = new List<Step>();

            if (!root.TryGetProperty("steps", out JsonElement array) || array.ValueKind != JsonValueKind.Array)
            {
                result.Errors.Add("The spec needs a \"steps\" array.");

                return steps;
            }

            int index = 0;

            foreach (JsonElement element in array.EnumerateArray())
            {
                index++;

                if (element.ValueKind != JsonValueKind.Object)
                {
                    result.Errors.Add($"Step {index} is not an object.");

                    continue;
                }

                Step step = ReadStep(element, index, handlers, result);

                if (step != null)
                    steps.Add(step);
            }

            if (steps.Count == 0 && result.Errors.Count == 0)
                result.Errors.Add("The spec has no steps.");

            return steps;
        }

        static Step ReadStep(JsonElement element, int index, IList<IRoutineTaskHandler> handlers, Result result)
        {
            EPR.RoutineTask task = new EPR.RoutineTask { Taskid = Guid.NewGuid().ToString() };
            Step step = new Step { Task = task, Index = index };
            string where = $"Step {index}";

            string agent = Text(element, "agent");
            string guard = Text(element, "guard");
            string notify = Text(element, "notify");

            if (!string.IsNullOrWhiteSpace(agent))
            {
                task.Command = AGENT_COMMAND;
                step.AgentId = agent;
                step.Prompt = Text(element, "prompt");

                if (string.IsNullOrWhiteSpace(step.Prompt))
                    result.Errors.Add($"{where}: an agent step needs a \"prompt\".");

                Set(task, "AgentId", agent);
                Set(task, "Prompt", step.Prompt ?? string.Empty);
                SetOptional(task, "Tags", Text(element, "tags"));
            }
            else if (!string.IsNullOrWhiteSpace(guard))
            {
                task.Command = GUARD_COMMAND;
                Set(task, "GuardKey", guard);
                Set(task, "GuardTest", Text(element, "test") ?? "nonempty");
                Set(task, "GuardOnFail", Text(element, "onFail") ?? "stop");
                SetOptional(task, "GuardNotify", Text(element, "notifyOn"));
                SetOptional(task, "GuardMessage", Text(element, "message"));
            }
            else if (!string.IsNullOrWhiteSpace(notify))
            {
                task.Command = NOTIFY_COMMAND;
                Set(task, "NotifyTarget", notify);
                Set(task, "Message", Text(element, "message") ?? string.Empty);
                SetOptional(task, "NotifyKeys", Text(element, "keys"));
            }
            else
            {
                string command = Text(element, "command");

                if (string.IsNullOrWhiteSpace(command))
                {
                    result.Errors.Add($"{where}: give it a \"command\", or one of the shorthands — "
                                      + "\"agent\", \"guard\" or \"notify\".");

                    return null;
                }

                task.Command = command.Trim();

                if (element.TryGetProperty("params", out JsonElement parameters) && parameters.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty property in parameters.EnumerateObject())
                    {
                        string value = property.Value.ValueKind == JsonValueKind.String
                            ? property.Value.GetString()
                            : property.Value.GetRawText();

                        Set(task, property.Name, value ?? string.Empty);
                    }
                }
            }

            step.Command = task.Command;
            step.Produces = Text(element, "produces");

            // Handler + method must exist, or the validator would refuse it later with a worse sentence.
            string[] parts = task.Command.Split(new[] { ' ' }, 2);

            IRoutineTaskHandler handler = handlers?.FirstOrDefault(h =>
                string.Equals(h.TaskCommandId, parts[0], StringComparison.OrdinalIgnoreCase));

            if (handler == null)
            {
                result.Errors.Add($"{where}: there is no task handler called [{parts[0]}]. "
                                  + "GET /catalogue lists the commands that exist.");

                return step;
            }

            string method = parts.Length > 1 ? parts[1].Trim() : null;

            if (!string.IsNullOrEmpty(method)
                && !handler.AvailableCliArgs.Any(m => string.Equals(m, method, StringComparison.OrdinalIgnoreCase)))
            {
                result.Errors.Add($"{where}: [{parts[0]}] has no method [{method}]. It has: "
                                  + string.Join(", ", handler.AvailableCliArgs) + ".");
            }

            // Required inputs the spec left out, named the way the catalogue names them.
            if (handler.ParametersForCliArg != null
                && handler.ParametersForCliArg.TryGetValue(method ?? string.Empty, out IList<TaskParameter> declared))
            {
                foreach (TaskParameter parameter in declared.Where(p => p.Direction == TaskParameterDirection.In && p.Required))
                {
                    if (!Has(task, parameter.Name))
                        result.Errors.Add($"{where}: [{task.Command}] needs {parameter.Name}"
                                          + (string.IsNullOrWhiteSpace(parameter.Description)
                                              ? "."
                                              : $" — {parameter.Description}"));
                }

                if (!string.IsNullOrWhiteSpace(step.Produces))
                    ApplyProduces(element, task, declared, step, where, result);
                else
                {
                    foreach (TaskParameter output in declared.Where(p => p.Direction == TaskParameterDirection.Out))
                        step.TapeKeys.Add(output.Name);
                }
            }
            else if (!string.IsNullOrWhiteSpace(step.Produces))
            {
                result.Errors.Add($"{where}: cannot place the output name [{step.Produces}] because "
                                  + $"[{task.Command}] declares no parameters.");
            }

            step.IsBoardFetch = task.Command.StartsWith(HTTP_HANDLER + " Get", StringComparison.OrdinalIgnoreCase)
                                && (ValueOf(task, "HttpTarget") + " " + ValueOf(task, "HttpPath"))
                                    .IndexOf("board", StringComparison.OrdinalIgnoreCase) >= 0;

            return step;
        }

        /// <summary>
        /// Put the `produces` name where the handler will actually WRITE it — or refuse, when it cannot.
        ///
        /// ⚠️ Only a RENAMEABLE output can carry a chosen name, and the metadata already says which those are:
        /// a handler that lets the author name its output declares the SAME parameter twice, once as an input
        /// (Agent Run's `OutputKey`, Http's `HttpOutputKey`) and once as an output. A handler whose output is a
        /// fixed name — Git's `HistoryOutput`, Guard's `Result`/`Found`/`Verdict` — declares it ONLY as an
        /// output, and the run always writes that name.
        ///
        /// This was learned the hard way: the first version wrote `produces: "Head"` into Git's `HistoryOutput`
        /// parameter, which the handler ignores, so the tape got `HistoryOutput` and the next step's `{Head}` was
        /// empty — a routine that validated, saved, enabled and FAILED at run time. The compiler's own version of
        /// the bug it exists to catch. Refusing is the only honest answer: naming a value the run will not create
        /// cannot work.
        /// </summary>
        static void ApplyProduces(JsonElement element, EPR.RoutineTask task, IList<TaskParameter> declared,
                                  Step step, string where, Result result)
        {
            string produces = Text(element, "produces");
            string into = Text(element, "into");

            HashSet<string> inputs = new HashSet<string>(
                declared.Where(p => p.Direction == TaskParameterDirection.In).Select(p => p.Name),
                StringComparer.OrdinalIgnoreCase);

            List<TaskParameter> outputs = declared
                .Where(p => p.Direction == TaskParameterDirection.Out)
                .ToList();

            List<string> renameable = outputs
                .Where(o => inputs.Contains(o.Name))
                .Select(o => o.Name)
                .ToList();

            List<string> fixedOutputs = outputs
                .Where(o => !inputs.Contains(o.Name))
                .Select(o => o.Name)
                .ToList();

            if (fixedOutputs.Count > 0)
                step.TapeKeys.AddRange(fixedOutputs);

            if (renameable.Count == 0)
            {
                result.Errors.Add(outputs.Count == 0
                    ? $"{where}: [{task.Command}] writes nothing, so \"produces\" has nothing to name."
                    : $"{where}: [{task.Command}] always writes under {string.Join(", ", fixedOutputs.Select(n => "[" + n + "]"))} "
                      + "and cannot be renamed. Drop \"produces\" and read that name in a later step"
                      + (fixedOutputs.Count == 1 ? "." : ", or use \"into\" to say which one."));

                return;
            }

            string name = null;

            if (!string.IsNullOrWhiteSpace(into))
            {
                name = renameable.FirstOrDefault(n => string.Equals(n, into, StringComparison.OrdinalIgnoreCase));

                if (name == null)
                {
                    result.Errors.Add($"{where}: \"into\" is [{into}], which [{task.Command}] cannot rename. "
                                      + $"It writes fixed {string.Join(", ", fixedOutputs.Select(n => "[" + n + "]"))} "
                                      + $"and renames only {string.Join(", ", renameable.Select(n => "[" + n + "]"))}.");

                    return;
                }
            }
            else if (renameable.Count == 1)
            {
                name = renameable[0];
            }
            else
            {
                result.Errors.Add($"{where}: [{task.Command}] can be renamed under any of "
                                  + $"{string.Join(", ", renameable.Select(n => "[" + n + "]"))}, so \"produces\" "
                                  + "has to say which with \"into\": \"<one of those names>\".");

                return;
            }

            Set(task, name, produces);
            step.TapeKeys.Add(produces);
        }

        /// <summary>The four rules. Errors refuse; warnings save.</summary>
        static void Lint(List<Step> steps, RoutineValidation.Values values, Result result)
        {
            Dictionary<string, int> produced = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (int index = 0; index < steps.Count; index++)
            {
                // The keys the run will ACTUALLY write — a fixed-output step writes its own names whatever the
                // spec asked for, so a prompt reading {HistoryOutput} is correct and {Head} is not.
                foreach (string key in steps[index].TapeKeys)
                {
                    if (!produced.ContainsKey(key))
                        produced[key] = index;
                }
            }

            int boardStep = steps.FindIndex(s => s.IsBoardFetch);

            for (int index = 0; index < steps.Count; index++)
            {
                Step step = steps[index];
                string where = $"Step {step.Index}";

                foreach (string key in Placeholders(step))
                {
                    if (produced.TryGetValue(key, out int at) && at > index)
                    {
                        // L1, the refusal case: the value exists, later. That is a wiring mistake, not a guess.
                        result.Errors.Add($"{where}: the prompt reads {{{key}}}, but step {steps[at].Index} is the "
                                          + "one that produces it. Referencing a value before it exists hands the "
                                          + "model the literal text.");
                    }
                    else if (!produced.ContainsKey(key))
                    {
                        // L1, the warning case: it may be supplied by the trigger's payload, which cannot be known.
                        result.Warnings.Add($"{where}: the prompt reads {{{key}}} and no step produces it — if the "
                                            + "routine is never triggered with a [{key}] value, the model will see "
                                            + "the braces.");
                    }
                }

                // L2: a prompt that names a different agent than the step runs as.
                if (!string.IsNullOrWhiteSpace(step.AgentId) && !string.IsNullOrWhiteSpace(step.Prompt))
                {
                    List<string> named = new List<string>();

                    IList<string> agents = null;

                    if (values?.Rosters != null)
                        values.Rosters.TryGetValue("agents", out agents);

                    if (agents != null)
                    {
                        foreach (string agent in agents)
                        {
                            if (Regex.IsMatch(step.Prompt, @"\b" + Regex.Escape(agent) + @"\b", RegexOptions.IgnoreCase)
                                && !named.Contains(agent, StringComparer.OrdinalIgnoreCase))
                            {
                                named.Add(agent);
                            }
                        }
                    }

                    foreach (Match match in AgentLike.Matches(step.Prompt))
                    {
                        if (!named.Contains(match.Value, StringComparer.OrdinalIgnoreCase))
                            named.Add(match.Value);
                    }

                    foreach (string agent in named)
                    {
                        if (string.Equals(agent, step.AgentId, StringComparison.OrdinalIgnoreCase))
                            continue;

                        string gone = agents != null && !agents.Contains(agent, StringComparer.OrdinalIgnoreCase)
                            ? $" ([{agent}] is not an agent the engine lists either, so nothing would run it.)"
                            : string.Empty;

                        result.Errors.Add($"{where}: the prompt names [{agent}] but the step runs as "
                                          + $"[{step.AgentId}].{gone} An agent told the card is assigned to "
                                          + "someone else looks for nothing and the run stops here.");
                    }
                }

                // L4: text that reads the board before anything fetched it.
                if (boardStep > 0 && index < boardStep && !string.IsNullOrWhiteSpace(step.Prompt)
                    && Boardish.IsMatch(step.Prompt))
                {
                    result.Warnings.Add($"{where}: this step talks about the board or a card, but step "
                                        + $"{steps[boardStep].Index} is what fetches it. The step may be working "
                                        + "from something the prompt brings with it — check the order.");
                }
            }
        }

        static IEnumerable<string> Placeholders(Step step)
        {
            List<string> keys = new List<string>();

            if (string.IsNullOrWhiteSpace(step.Prompt))
                return keys;

            foreach (Match match in Placeholder.Matches(step.Prompt))
            {
                string key = match.Groups[1].Value;

                if (!keys.Contains(key, StringComparer.OrdinalIgnoreCase))
                    keys.Add(key);
            }

            return keys;
        }

        #endregion

        #region Description

        /// <summary>
        /// The timing sentence, from the cron. Written by the compiler so a description cannot drift from the
        /// schedule it describes — the failure that hid for five weeks on the CyborgAge routine.
        /// </summary>
        static string TimingSentence(EPR.Routine routine)
        {
            string mode = routine.Triggermode;

            if (mode == "triggered")
                return "Runs only when something triggers it; there is no schedule.";

            string cron = routine.Schedule?.Cron ?? string.Empty;
            string[] fields = cron.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string when;

            if (fields.Length == 5 && fields[0] != "*" && fields[1] != "*" && fields[2] == "*" && fields[3] == "*")
            {
                if (!int.TryParse(fields[0], out int minute) || !int.TryParse(fields[1], out int hour))
                    return $"Runs on cron [{cron}] (local time).";

                string clock = $"{hour:00}:{minute:00}";
                string day = fields[4];

                if (day == "*")
                    when = $"Runs at {clock} local every day.";
                else if (int.TryParse(day, out int weekday) && weekday >= 0 && weekday <= 6)
                    when = $"Runs at {clock} local every {DayName(weekday)}.";
                else
                    when = $"Runs at {clock} local on cron [{cron}].";
            }
            else
            {
                when = $"Runs on cron [{cron}] (local time).";
            }

            return mode == "both"
                ? when + " It also runs when something triggers it."
                : when;
        }

        static string DayName(int weekday)
        {
            // C# 7.3 in this project — a switch statement, not a switch expression.
            switch (weekday)
            {
                case 0: return "Sunday";
                case 1: return "Monday";
                case 2: return "Tuesday";
                case 3: return "Wednesday";
                case 4: return "Thursday";
                case 5: return "Friday";
                case 6: return "Saturday";
                default: return "day";
            }
        }

        #endregion

        #region Helpers

        static string Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        /// <summary>
        /// The group names a spec filed this routine under, either as a string or as a list of them.
        ///
        /// ⚠️ A group the compiler cannot use is a REFUSAL, not a silent drop. A spec that said `"groups":
        /// ["estate backup"]` and stored nothing would look like it worked, and the routine would turn up in
        /// the flat list with no way to tell the author the filing was lost.
        /// </summary>
        static IList<string> Groups(JsonElement root, Result result)
        {
            List<string> names = new List<string>();

            if (!root.TryGetProperty("groups", out JsonElement groups))
                return names;

            if (groups.ValueKind == JsonValueKind.String)
            {
                string name = (groups.GetString() ?? string.Empty).Trim();

                if (name.Length == 0)
                {
                    result.Errors.Add($"\"groups\" names an empty group: a group name needs at least one character"
                                      + $" and at most {RoutineGroups.MAX_NAME_LENGTH}.");

                    return names;
                }

                if (!RoutineGroups.NameIsUsable(name))
                {
                    // ⚠️ REFUSED, NOT DROPPED. A spec that named a group and stored nothing would look as
                    // though it worked, and the routine would turn up in the flat list with no way to tell the
                    // author the filing was lost.
                    result.Errors.Add($"\"groups\" names [{name}]: a group name needs at least one character"
                                      + $" and at most {RoutineGroups.MAX_NAME_LENGTH}.");

                    return names;
                }

                names.Add(name);

                return names;
            }

            if (groups.ValueKind != JsonValueKind.Array)
            {
                result.Errors.Add("\"groups\" must be a name or a list of names, e.g. \"groups\": [\"estate\"].");

                return names;
            }

            foreach (JsonElement element in groups.EnumerateArray())
            {
                string name = (element.ValueKind == JsonValueKind.String ? element.GetString() : null) ?? string.Empty;
                name = name.Trim();

                if (name.Length == 0)
                {
                    if (element.ValueKind == JsonValueKind.String)
                        result.Errors.Add($"\"groups\" names an empty group: a group name needs at least one character"
                                          + $" and at most {RoutineGroups.MAX_NAME_LENGTH}.");

                    continue;
                }

                if (!RoutineGroups.NameIsUsable(name))
                {
                    result.Errors.Add($"\"groups\" names [{name}]: a group name needs at least one character"
                                      + $" and at most {RoutineGroups.MAX_NAME_LENGTH}.");

                    continue;
                }

                if (!names.Contains(name, StringComparer.OrdinalIgnoreCase))
                    names.Add(name);
            }

            return names;
        }

        static bool Flag(JsonElement element, string name) =>
            element.TryGetProperty(name, out JsonElement value)
            && (value.ValueKind == JsonValueKind.True
                || (value.ValueKind == JsonValueKind.String
                    && bool.TryParse(value.GetString(), out bool parsed) && parsed));

        static int? Number(JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out JsonElement value))
                return null;

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number))
                return number;

            if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out int parsed))
                return parsed;

            return null;
        }

        static void Set(EPR.RoutineTask task, string key, string value)
        {
            if (task.Parameters == null)
                task.Parameters = new Configuration();
            task.Parameters.Pairs.Add(new ConfigPair { Key = key, Value = value ?? string.Empty });
        }

        static void SetOptional(EPR.RoutineTask task, string key, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                Set(task, key, value);
        }

        static bool Has(EPR.RoutineTask task, string key) =>
            task.Parameters != null && task.Parameters.Pairs.Any(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));

        static string ValueOf(EPR.RoutineTask task, string key) =>
            task.Parameters?.Pairs.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase))?.Value
            ?? string.Empty;

        #endregion
    }
}
