using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using ES.Proto.Agents;
using ES.Proto.Chat;
using ES.Proto.Engine;

namespace ES.Engine.Service
{
    /// <summary>
    /// The ceilings that end an agent's run, resolved per AGENT rather than for the whole roster.
    ///
    /// ⚠️ Why per agent: the ceiling is a property of the class of work, not a taste. An orchestrator that plans,
    /// dispatches, deploys and then documents needs several times the turns of a worker that edits one file — and
    /// one number for everybody guarantees the orchestrator is the one that stops mid-sentence while the workers
    /// never come near it. Measured 2026-10-01: a Knowledge Base verification agent died at the ceiling on two of
    /// five boxes, on a job where the other three finished, and the same box passed an hour earlier — so the
    /// ceiling was ending legitimate work, nondeterministically.
    ///
    /// ⚠️ 0 means the default, so an agent needs no entry to keep the behaviour it had, and a value that is
    /// nonsense (negative) falls back rather than becoming a zero-turn run that cannot do anything.
    ///
    /// A pure resolver on purpose: the ceiling is a rule about a value, and a rule that can only be exercised by
    /// running a model is a rule that will not be tested.
    /// </summary>
    public static class AgentLimits
    {
        /// <summary>
        /// The most model turns a run may take when the agent does not say otherwise. One turn may make one tool
        /// call, so a tool-heavy task needs more turns than a plan-step count would suggest.
        /// </summary>
        public const int DEFAULT_STEPS = 40;

        /// <summary>
        /// The most tool calls that may fail one after another before a run stops, when the agent does not
        /// say otherwise. One bad call must not end a run: the model gets the failure back as an observation
        /// and may find another way, which is the difference between adapting and aborting.
        /// </summary>
        public const int DEFAULT_CONSECUTIVE_FAILURES = 3;

        /// <summary>
        /// How many model turns this agent may take.
        /// </summary>
        public static int Steps(Agent agent)
        {
            if (agent == null || agent.MaxSteps <= 0)
                return DEFAULT_STEPS;

            return agent.MaxSteps;
        }

        /// <summary>
        /// How many model turns this agent's THREAD may take in total, counting the turns it already had.
        /// Zero means no automatic continuation: the run stops at <see cref="Steps"/> as it always has.
        /// </summary>
        public static int TotalSteps(Agent agent)
        {
            if (agent == null || agent.MaxTotalSteps <= 0)
                return 0;

            return agent.MaxTotalSteps;
        }

        /// <summary>
        /// How many BYTES an agent's memory file may occupy when the agent says nothing.
        ///
        /// ⚠️ The THIRD level of three, and the last one: the agent's own <c>MemoryMaxBytes</c> field, then
        /// the ENGINE-level setting the caller hands in, then this literal. Memory is re-sent in full on the
        /// first call of every run, so the size of this file is a cost paid on every run rather than once —
        /// which is why the ceiling exists at all, and why it is counted in BYTES: characters and bytes stop
        /// being the same number the moment a line is non-ASCII.
        /// </summary>
        public const int DEFAULT_MEMORY_MAX_BYTES = 4096;

        /// <summary>
        /// How large this agent's memory file may be, in bytes — resolved in three levels, most specific
        /// first:
        ///
        ///   1. the AGENT's own <c>MemoryMaxBytes</c>, when it says one (> 0);
        ///   2. otherwise the ENGINE-level setting the caller hands in, when that is > 0;
        ///   3. otherwise <see cref="DEFAULT_MEMORY_MAX_BYTES"/>, so a run with no agent and no setting is
        ///      still bounded rather than unbounded.
        ///
        /// ⚠️ Nonsense falls back at every level rather than becoming a ZERO-BYTE cap: a 0 or a negative
        /// value is a blank config field, not an instruction to refuse every write, and a cap of 0 reads as
        /// "the engine cannot hold its memory" rather than as a typo.
        ///
        /// ⚠️ A value above <see cref="int.MaxValue"/> is CLAMPED rather than cast. The proto field is a
        /// uint32 and this engine holds ints, so a cast of a huge value would land on a NEGATIVE cap — which
        /// would then fall through the "<= 0" fallbacks and refuse everything, for the second time. Clamping
        /// keeps an absurd override meaning "effectively no cap", which is what the person who typed it
        /// meant, instead of "no memory at all".
        ///
        /// Pure and engine-free like the rest of this file: a ceiling is a rule about a value, and a rule
        /// that can only be exercised by running a model is a rule that will not be tested.
        /// </summary>
        /// <param name="agent">The agent, or null — which simply skips level one.</param>
        /// <param name="engineDefault">The engine-level setting resolved by the caller (0 means "not set").</param>
        public static int MemoryMaxBytes(Agent agent, int engineDefault) =>
            MemoryMaxBytes(agent, engineDefault, out _);

        /// <summary>The three levels of the memory cap, named, so a caller can say WHICH one decided.</summary>
        public const string CAP_SOURCE_AGENT = "agent";
        public const string CAP_SOURCE_ENGINE = "engine";
        public const string CAP_SOURCE_DEFAULT = "default";

        /// <summary>
        /// The same three-level ceiling, plus the NAME OF THE LEVEL that decided it.
        ///
        /// ⚠️ Why the source is worth reporting: a ceiling on screen as a bare number sends the owner to
        /// edit whatever field looks right. "4096" that came from the engine setting is not the agent's
        /// own number, and raising the agent's field would do nothing — so the console says which level
        /// is in force, and the owner edits the one that decides.
        ///
        /// ⚠️ 0 (or a negative/blank) <paramref name="engineDefault"/> means "the engine setting is not
        /// set", which is what makes level two distinguishable from level three. The ORDER and the
        /// fallbacks are unchanged — only the report is new.
        /// </summary>
        /// <param name="source">Exactly one of <see cref="CAP_SOURCE_AGENT"/>, <see cref="CAP_SOURCE_ENGINE"/>, <see cref="CAP_SOURCE_DEFAULT"/>.</param>
        public static int MemoryMaxBytes(Agent agent, int engineDefault, out string source)
        {
            if (agent != null && agent.MemoryMaxBytes > 0)
            {
                source = CAP_SOURCE_AGENT;

                return ClampMemoryMaxBytes(agent.MemoryMaxBytes);
            }

            if (engineDefault > 0)
            {
                source = CAP_SOURCE_ENGINE;

                return ClampMemoryMaxBytes(engineDefault);
            }

            source = CAP_SOURCE_DEFAULT;

            return DEFAULT_MEMORY_MAX_BYTES;
        }

        /// <summary>
        /// A uint32 memory cap made into an int that cannot be a negative cap.
        ///
        /// ⚠️ The clamp is the whole point: casting a uint32 above int.MaxValue lands on a negative int, and
        /// a negative cap falls through every "<= 0" fallback below it into a refusal of every write.
        /// </summary>
        public static int ClampMemoryMaxBytes(long value)
        {
            if (value <= 0)
                return DEFAULT_MEMORY_MAX_BYTES;

            return value > int.MaxValue ? int.MaxValue : (int)value;
        }

        /// <summary>
        /// How long one run of this agent may take: its own number when it has one, otherwise the engine's.
        ///
        /// ⚠️ 0/absent means the engine's value, so an agent that says nothing behaves exactly as it always has.
        /// ⚠️ Per agent for the same reason the step ceilings are: the class of work differs, and one number for
        /// the roster guarantees the busiest agent is the one that gets cut off mid-sentence.
        /// </summary>
        public static int DeadlineSeconds(Agent agent, int engineDefault)
        {
            if (agent != null && agent.RunDeadlineSeconds > 0)
                return agent.RunDeadlineSeconds;

            return engineDefault;
        }

        /// <summary>
        /// The absolute ceiling on this agent's thread — over the top of the deadline, because the deadline is
        /// exempt while a run waits and is extended at each continuation chunk.
        ///
        /// ⚠️ Never below the deadline: a cap under the deadline would stop a run before its own deadline could,
        /// which reads as a bug in an agent that was working correctly.
        /// </summary>
        public static int WallCapSeconds(Agent agent, int engineDefault, int deadlineSeconds)
        {
            int value = agent != null && agent.RunWallCapSeconds > 0
                ? agent.RunWallCapSeconds
                : engineDefault;

            return value < deadlineSeconds ? deadlineSeconds : value;
        }

        /// <summary>
        /// How many tool calls in a row may fail before this agent's run stops.
        ///
        /// ⚠️ Per agent for the same reason the step ceilings are per agent, only sharper: a BUILD LOOP fails
        /// on purpose. An agent iterating on compile errors produces a run of non-zero exits that is the
        /// information it is working ON, so a roster-wide number ends exactly the loop the guard is least
        /// needed for — measured 2026-10-05, it stopped the CTO mid-job at three exit 1s while it was fixing
        /// C++ compile errors in FluidPaint.
        ///
        /// ⚠️ 0/absent means the default, so an agent needs no entry to keep the behaviour it had, and a
        /// nonsense (negative) value falls back rather than becoming a zero-failure run that cannot survive
        /// one bad call.
        /// </summary>
        public static int ConsecutiveFailures(Agent agent)
        {
            if (agent == null || agent.MaxConsecutiveFailures <= 0)
                return DEFAULT_CONSECUTIVE_FAILURES;

            return agent.MaxConsecutiveFailures;
        }

        /// <summary>
        /// Why a run stopped on consecutive failures, in the owner's terms: the ceiling that stopped it AND the
        /// remedy that actually lifts it.
        ///
        /// ⚠️ The remedy depends on WHICH KIND of failure run it was — see <see cref="ClassifyFailures"/>. The
        /// failures may be a loop the agent was iterating on (a build failing, which is what this exists for), in
        /// which case the remedy is a bigger ceiling; or the model repeating a call the engine refuses or cannot
        /// parse, in which case a bigger ceiling only repeats it and the remedy is to change the call. A bare
        /// "3 tool calls failed in a row" sends a person looking for a fault in an agent that was working — the
        /// same discipline the step and wall-clock ceilings follow.
        /// </summary>
        public static string ConsecutiveFailureStopReason(Agent agent, int failures, FailureKind kind, string lastError)
        {
            int ceiling = ConsecutiveFailures(agent);

            string head = $"{failures} tool calls failed in a row — this agent's {ceiling}-consecutive-failure "
                        + $"ceiling; last error: {lastError}.";

            return kind == FailureKind.Stuck
                ? head + " The failures look like the CALL itself rather than the work — a refusal or a rejected "
                       + "input — so the remedy is a different call or a different approach; raising the ceiling "
                       + "would only repeat it, which is what this stopped."
                : head + " If the failures are a loop it is iterating on (a build failing, for instance), raise "
                       + "Max consecutive failures on the agent.";
        }

        /// <summary>
        /// The two shapes a run of consecutive tool failures takes, because the right fix differs and a
        /// one-size message gives the wrong advice half the time.
        /// </summary>
        public enum FailureKind
        {
            /// <summary>A tool RAN and failed — a build, a command. The failures are the work itself.</summary>
            Iteration,

            /// <summary>The engine refused the call, or the model mis-called a tool. Repeating it burns turns.</summary>
            Stuck,
        }

        /// <summary>
        /// Which kind a run of consecutive failures is.
        ///
        /// ⚠️ The signal is whether each result is a tool that RAN and returned non-zero: the engine renders
        /// those with an exit status ("exit 1 — 0s in /tmp"), and only those are the build-loop case the guard
        /// is relaxed for. A refusal ("Refused: …"), a missing argument ("'pattern' is required…"), a stale
        /// patch or a missing file carries no exit status — that is the CALL failing, not the tool's work, and
        /// the honest remedy is to change the call. ANY call-level failure makes the whole run "stuck": one
        /// malformed call in the run is the thing a bigger ceiling must not paper over.
        /// </summary>
        public static FailureKind ClassifyFailures(IReadOnlyList<string> outputs)
        {
            if (outputs == null || outputs.Count == 0)
                return FailureKind.Iteration;

            foreach (string output in outputs)
                if (!RanAndFailed(output))
                    return FailureKind.Stuck;

            return FailureKind.Iteration;
        }

        /// <summary>True when a failure result is a tool that ran and returned non-zero (an exit status).</summary>
        private static bool RanAndFailed(string output) =>
            !string.IsNullOrEmpty(output)
            && Regex.IsMatch(output, @"\bexit\s+-?\d", RegexOptions.IgnoreCase);

        /// <summary>
        /// How many model turns a stored conversation already spent, for the total-step ceiling to count against.
        ///
        /// ⚠️ NOT `session.Turns`: that counts how many times the thread has been STARTED — one per prompt — so
        /// using it would turn a "120 turns" ceiling into "120 runs" and the cap would not be the cap it says it
        /// is. One assistant message is one model turn, which is what a step is.
        /// </summary>
        public static int TurnsIn(ChatHistory history)
        {
            if (history == null)
                return 0;

            int turns = 0;

            foreach (ChatMessage message in history.Messages)
                if (string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                    turns++;

            return turns;
        }

        /// <summary>
        /// The number of turns this THREAD may take, which is what the model should be told: with continuation on
        /// it is the total, because a model told "turn 41 of at most 40" has been handed a contradiction.
        /// </summary>
        public static int Budget(Agent agent)
        {
            int total = TotalSteps(agent);

            return total > 0 ? total : Steps(agent);
        }

        /// <summary>
        /// At a chunk boundary — the run limit reached, the work not finished — should this run carry on in the
        /// same thread, or stop and say which ceiling stopped it?
        ///
        /// ⚠️ <paramref name="priorTurns"/> is what the THREAD already spent before this run (a manually
        /// continued thread arrives with history), so the count is cumulative across continuations rather than
        /// restarting at zero every time — which is what stops a loop of continuations from running all night.
        ///
        /// <param name="why"/> is a sentence for the owner either way: a run that stops has to name the
        /// ceiling that stopped it AND how to carry on, because "it stopped" on its own sends a person looking
        /// for a fault in an agent that was working correctly.
        ///
        /// <paramref name="cap"/> names WHICH ceiling, so the session can be recorded as "Capped · step
        /// limit" rather than an opaque failure. It is <see cref="RunCap.None"/> when the run carries on.
        /// </summary>
        public static bool ShouldContinue(Agent agent, int priorTurns, int stepsTaken, out string why, out RunCap cap)
        {
            int chunk = Steps(agent);
            int total = TotalSteps(agent);
            int cumulative = (priorTurns < 0 ? 0 : priorTurns) + stepsTaken;

            if (total <= 0)
            {
                cap = RunCap.RunSteps;

                why = $"reached the {chunk}-step run limit for this agent after {cumulative} turn(s) in this "
                      + $"thread, and it has no total-step budget to carry on automatically. Continue this thread "
                      + $"by hand from the Sessions page for another {chunk} turn(s) if the work is worth it.";

                return false;
            }

            if (cumulative >= total)
            {
                // ⚠️ Do NOT tell the owner to press Continue here. The thread's budget is spent, so a continuation
                // would stop at its first boundary — the honest remedy is a bigger total or a fresh thread.
                cap = RunCap.ThreadSteps;

                why = $"reached this agent's {total}-step thread total after {cumulative} turn(s), so it stopped "
                      + "here rather than running unattended all night. Raise Total steps on the agent, or start "
                      + "a new thread, if the work is worth more than that.";

                return false;
            }

            int remaining = total - cumulative;

            cap = RunCap.None;

            why = $"reached the {chunk}-step run limit, carrying on in the same thread: {cumulative} of at most "
                  + $"{total} turn(s) used, {remaining} left";

            return true;
        }

        /// <summary>
        /// What to show the owner: the value in force, and whether it is this agent's own or the default. Said
        /// out loud because "0" in a config field is not a number a person reads as "forty".
        /// </summary>
        public static string Describe(Agent agent)
        {
            int steps = Steps(agent);

            return agent != null && agent.MaxSteps > 0
                ? $"{steps} steps (set for this agent)"
                : $"{steps} steps (the engine default)";
        }
    }
}