using ES.Engine.Service;
using ES.Proto.Agents;
using ES.Proto.Chat;
using ES.Proto.Engine;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The per-agent step ceiling.
    ///
    /// ⚠️ A ceiling that ends a run is a policy, and one number for the whole roster is what stopped a Knowledge
    /// Base verification agent mid-job on two of five boxes (2026-10-01) while the other three finished. These are
    /// the rules that decide which number an agent actually gets.
    /// </summary>
    public class AgentLimitTests
    {
        static Agent With(int steps) => new Agent() { Id = "test", Name = "Test", MaxSteps = steps };

        static Agent With(int steps, int total) =>
            new Agent() { Id = "test", Name = "Test", MaxSteps = steps, MaxTotalSteps = total };

        [Fact]
        public void An_agent_that_says_nothing_gets_the_engine_default()
        {
            // ⚠️ Absent has to keep today's behaviour, or every agent changes the moment this ships.
            Assert.Equal(AgentLimits.DEFAULT_STEPS, AgentLimits.Steps(With(0)));
            Assert.Equal(40, AgentLimits.DEFAULT_STEPS);
        }

        [Fact]
        public void A_run_with_no_agent_is_still_bounded()
        {
            // No agent means no opinion — never an unbounded loop.
            Assert.Equal(AgentLimits.DEFAULT_STEPS, AgentLimits.Steps(null));
        }

        [Fact]
        public void An_agents_own_limit_is_the_one_used()
        {
            Assert.Equal(80, AgentLimits.Steps(With(80)));

            // And a limit BELOW the default is honoured too: a small worker can be reined in deliberately.
            Assert.Equal(10, AgentLimits.Steps(With(10)));
        }

        [Fact]
        public void A_nonsense_limit_falls_back_rather_than_stopping_everything()
        {
            // ⚠️ A negative value must not become a zero-turn run: that is a run that cannot do anything, and it
            // would look like an agent that produces no output rather than a typo in a config field.
            Assert.Equal(AgentLimits.DEFAULT_STEPS, AgentLimits.Steps(With(-5)));
            Assert.Equal(AgentLimits.DEFAULT_STEPS, AgentLimits.Steps(With(int.MinValue)));
        }

        [Fact]
        public void The_description_says_whether_the_number_is_the_agents_own()
        {
            // "0" in a config field is not a number a person reads as "forty", so the console says which it is.
            Assert.Contains("set for this agent", AgentLimits.Describe(With(80)));
            Assert.Contains("80", AgentLimits.Describe(With(80)));

            Assert.Contains("engine default", AgentLimits.Describe(With(0)));
            Assert.Contains("40", AgentLimits.Describe(With(0)));

            Assert.Contains("engine default", AgentLimits.Describe(null));
        }

        // ---- Continuation ---------------------------------------------------------------------------------
        // The total-step ceiling: steps counted cumulatively across continuations, so carrying a run on in the
        // same thread stops being a cliff without becoming an all-night loop.

        [Fact]
        public void An_agent_with_no_total_never_carries_on_by_itself()
        {
            // ⚠️ This IS today's behaviour: stop at the run limit and wait for a person. Nothing changes when
            // continuation ships unless an agent is explicitly given a budget.
            Assert.False(AgentLimits.ShouldContinue(With(80, 0), 0, 80, out string why, out RunCap _));

            // And the reason has to say where to go next — "it stopped" on its own reads like a fault.
            Assert.Contains("80-step run limit", why);
            Assert.Contains("Sessions page", why);
        }

        [Fact]
        public void A_total_carries_the_run_on_past_the_run_limit()
        {
            Assert.True(AgentLimits.ShouldContinue(With(40, 120), 0, 40, out string why, out RunCap _));

            // The sentence names where the thread is and what is left, so a long run is legible as it goes.
            Assert.Contains("carrying on in the same thread", why);
            Assert.Contains("40 of at most 120", why);
            Assert.Contains("80 left", why);
        }

        [Fact]
        public void The_total_counts_what_the_thread_already_spent()
        {
            // ⚠️ THE rule that makes the cap real: a thread that was already continued by hand arrives with its
            // earlier turns, so the budget is spent once — not refreshed on every continuation. Without this, a
            // continuation loop could run all night, which is the exact thing a cap is for.
            Assert.False(AgentLimits.ShouldContinue(With(40, 120), 80, 40, out string why, out RunCap _));
            Assert.Contains("120-step thread total", why);
            Assert.Contains("Raise Total steps", why);

            // ⚠️ And it must NOT send the owner to the Continue button: the thread's budget is spent, so a
            // continuation stops at its first boundary. Guidance that does not work is worse than none.
            Assert.DoesNotContain("Continue the thread by hand", why);

            // One chunk earlier there was still room, and that is the boundary the loop actually sees.
            Assert.True(AgentLimits.ShouldContinue(With(40, 120), 40, 40, out _, out RunCap _));
        }

        [Fact]
        public void A_total_no_larger_than_the_run_limit_stops_at_the_boundary()
        {
            // A total that cannot buy another chunk is not a reason to carry on: it would report "continuing"
            // and then stop immediately, which reads as a bug in the agent.
            Assert.False(AgentLimits.ShouldContinue(With(40, 20), 0, 40, out _, out RunCap _));
            Assert.False(AgentLimits.ShouldContinue(With(40, 40), 0, 40, out _, out RunCap _));
        }

        [Fact]
        public void The_model_is_told_the_threads_budget_not_the_chunks()
        {
            // ⚠️ "This is turn 41 of at most 40" is a contradiction handed to the model mid-run; the budget is
            // what the prompt has to state when there is one.
            Assert.Equal(120, AgentLimits.Budget(With(40, 120)));

            // With no total, the run limit IS the budget.
            Assert.Equal(40, AgentLimits.Budget(With(40, 0)));
            Assert.Equal(80, AgentLimits.Budget(With(80, 0)));
        }

        [Fact]
        public void Negative_prior_turns_cannot_credit_a_thread()
        {
            // Defensive: a bad count must not BUY budget it did not have.
            Assert.True(AgentLimits.ShouldContinue(With(40, 120), -5, 40, out string why, out RunCap _));
            Assert.Contains("40 of at most 120", why);
        }

        [Fact]
        public void The_turn_count_comes_from_the_conversation_not_the_run_count()
        {
            // ⚠️ The stored session's own turn counter counts how many times the thread was STARTED (one per
            // prompt), so counting against it would turn a 120-turn ceiling into 120 RUNS and the cap would stop
            // being the cap it says it is. What counts is the model's turns in the stored conversation.
            // ⚠️ Deliberately UNBALANCED, the way a real tool-using thread is: every tool result arrives as a user
            // message, so there are always more user messages than model turns. A balanced fixture cannot tell
            // "count the model's turns" from "count everything that is not a system message".
            ChatHistory history = new ChatHistory();
            history.Messages.Add(new ChatMessage() { Role = "system", Content = "the agent prompt is rebuilt" });
            history.Messages.Add(new ChatMessage() { Role = "user", Content = "do a thing" });
            history.Messages.Add(new ChatMessage() { Role = "assistant", Content = "step 1" });
            history.Messages.Add(new ChatMessage() { Role = "user", Content = "tool result" });
            history.Messages.Add(new ChatMessage() { Role = "user", Content = "another tool result" });
            history.Messages.Add(new ChatMessage() { Role = "assistant", Content = "step 2" });
            history.Messages.Add(new ChatMessage() { Role = "user", Content = "one more tool result" });

            Assert.Equal(2, AgentLimits.TurnsIn(history));

            // A fresh thread, and a null one, spent nothing.
            Assert.Equal(0, AgentLimits.TurnsIn(new ChatHistory()));
            Assert.Equal(0, AgentLimits.TurnsIn(null));

            // And the count is what the ceiling is spent against: 2 spent + 40 taken is 42 of 120.
            Assert.True(AgentLimits.ShouldContinue(With(40, 120), AgentLimits.TurnsIn(history), 40, out string why, out RunCap _));
            Assert.Contains("42 of at most 120", why);
        }

        // ---- The wall clock --------------------------------------------------------------------------------
        // The other half of "a ceiling that ends good work": the deadline ends a run the steps never reach, and
        // the cap is what bounds a run that waits and then continues.

        static Agent Clock(int deadline, int cap) =>
            new Agent() { Id = "test", Name = "Test", RunDeadlineSeconds = deadline, RunWallCapSeconds = cap };

        #region The memory cap

        // ⚠️ THREE levels, most specific first: the agent's own field, then the engine setting, then the
        // literal default. Tested here because the resolver is pure and engine-free — an over-cap case
        // cannot be reached by running the product without arranging a full memory file first.

        static Agent WithMemoryCap(uint bytes) => new Agent() { Id = "test", Name = "Test", MemoryMaxBytes = bytes };

        [Fact]
        public void An_agents_own_memory_cap_wins_over_the_engines()
        {
            // Level one. An agent that asks for more (or less) than the roster gets its own number: the
            // class of work decides, not a single figure for everybody.
            Assert.Equal(8192, AgentLimits.MemoryMaxBytes(WithMemoryCap(8192), 4096));
            Assert.Equal(512, AgentLimits.MemoryMaxBytes(WithMemoryCap(512), 4096));
        }

        [Fact]
        public void An_agent_that_says_nothing_gets_the_engines_memory_cap()
        {
            // Level two. 0 means "no override", so an agent needs no entry to keep the behaviour it had.
            Assert.Equal(4096, AgentLimits.MemoryMaxBytes(WithMemoryCap(0), 4096));
            Assert.Equal(20000, AgentLimits.MemoryMaxBytes(WithMemoryCap(0), 20000));
        }

        [Fact]
        public void With_no_agent_and_no_setting_the_literal_default_bounds_it()
        {
            // Level three. No agent and no setting is still a bounded file, not an unbounded one.
            Assert.Equal(AgentLimits.DEFAULT_MEMORY_MAX_BYTES, AgentLimits.MemoryMaxBytes(null, 0));
            Assert.Equal(4096, AgentLimits.DEFAULT_MEMORY_MAX_BYTES);

            // …and an agent with no override and a nonsense engine value lands on the same default.
            Assert.Equal(AgentLimits.DEFAULT_MEMORY_MAX_BYTES, AgentLimits.MemoryMaxBytes(WithMemoryCap(0), 0));
            Assert.Equal(AgentLimits.DEFAULT_MEMORY_MAX_BYTES, AgentLimits.MemoryMaxBytes(WithMemoryCap(0), -1));
        }

        [Fact]
        public void A_nonsense_memory_cap_falls_back_rather_than_becoming_a_zero_byte_cap()
        {
            // ⚠️ A cap of 0 would refuse every write, and read as "the engine cannot hold its memory"
            // rather than as a blank field. Same discipline as the step ceilings.
            Assert.Equal(4096, AgentLimits.ClampMemoryMaxBytes(0));
            Assert.Equal(4096, AgentLimits.ClampMemoryMaxBytes(-1));
            Assert.Equal(4096, AgentLimits.ClampMemoryMaxBytes(long.MinValue));
        }

        [Fact]
        public void An_absurd_memory_cap_is_clamped_and_never_cast_into_a_negative_cap()
        {
            // ⚠️ The proto field is a uint32 and the engine holds ints, so casting a value above
            // int.MaxValue lands on a NEGATIVE number — which would then fall through every "<= 0"
            // fallback and refuse every write. Clamping keeps the override meaning "effectively no cap",
            // which is what the person who typed 4000000000 meant.
            Assert.Equal(int.MaxValue, AgentLimits.ClampMemoryMaxBytes(4000000000));
            Assert.Equal(int.MaxValue, AgentLimits.ClampMemoryMaxBytes(uint.MaxValue));
            Assert.Equal(int.MaxValue, AgentLimits.ClampMemoryMaxBytes(long.MaxValue));

            // …and through the resolver, where the cast would have happened.
            Assert.Equal(int.MaxValue, AgentLimits.MemoryMaxBytes(WithMemoryCap(uint.MaxValue), 4096));

            // Nothing on this path is ever negative.
            foreach (uint absurd in new uint[] { uint.MaxValue, 2147483648, 4000000000 })
                Assert.True(AgentLimits.MemoryMaxBytes(WithMemoryCap(absurd), 4096) > 0);
        }

        #endregion

        [Fact]
        public void An_agent_that_says_nothing_gets_the_engines_wall_clock()
        {
            // ⚠️ This IS today's behaviour — the engine-wide value — so nothing changes when this ships.
            Assert.Equal(3600, AgentLimits.DeadlineSeconds(With(0), 3600));
            Assert.Equal(14400, AgentLimits.DeadlineSeconds(null, 14400));
            Assert.Equal(14400, AgentLimits.WallCapSeconds(With(0), 14400, 3600));
        }

        [Fact]
        public void An_agents_own_wall_clock_is_the_one_used()
        {
            // Including BELOW the engine's: a small worker can be deliberately reined in.
            Assert.Equal(120, AgentLimits.DeadlineSeconds(Clock(120, 0), 3600));
            Assert.Equal(7200, AgentLimits.WallCapSeconds(Clock(120, 7200), 14400, 120));
        }

        [Fact]
        public void A_cap_below_the_deadline_becomes_the_deadline()
        {
            // ⚠️ A cap under the deadline would stop a run before its own deadline could — which reads as a bug in
            // an agent that was working correctly. The engine raises it rather than obeying it.
            Assert.Equal(900, AgentLimits.WallCapSeconds(Clock(900, 60), 14400, 900));

            // And the same guard applies when it is the ENGINE's cap that sits below the agent's deadline.
            Assert.Equal(7200, AgentLimits.WallCapSeconds(Clock(7200, 0), 60, 7200));
        }

        [Fact]
        public void A_nonsense_deadline_falls_back_to_the_engines()
        {
            // A negative value must not become a zero-second run: that is a run that cannot do anything, and it
            // would look like an agent that produces no output rather than a typo in a config field.
            Assert.Equal(3600, AgentLimits.DeadlineSeconds(Clock(-5, 0), 3600));
            Assert.Equal(3600, AgentLimits.DeadlineSeconds(Clock(int.MinValue, 0), 3600));
        }

        // ---- The consecutive-failure ceiling ---------------------------------------------------------------
        // The third kind of ceiling, and the one that ends good work most often when it is not per agent: a build
        // loop fails ON PURPOSE. An agent iterating on compile errors produces a run of non-zero exits that is the
        // information it is working ON, so a roster-wide number stops exactly the loop it is least needed for.

        static Agent Failures(int n) =>
            new Agent() { Id = "test", Name = "Test", MaxConsecutiveFailures = n };

        [Fact]
        public void An_agent_that_says_nothing_gets_the_default_consecutive_failure_ceiling()
        {
            // ⚠️ This IS today's behaviour — three in a row — so nothing changes when this ships.
            Assert.Equal(AgentLimits.DEFAULT_CONSECUTIVE_FAILURES, AgentLimits.ConsecutiveFailures(Failures(0)));
            Assert.Equal(3, AgentLimits.DEFAULT_CONSECUTIVE_FAILURES);

            // No agent means no opinion — never unlimited while the rest of the run still has a guard.
            Assert.Equal(AgentLimits.DEFAULT_CONSECUTIVE_FAILURES, AgentLimits.ConsecutiveFailures(null));
        }

        [Fact]
        public void An_agents_own_consecutive_failure_ceiling_is_the_one_used()
        {
            // The whole point: an agent iterating on build errors raises this and survives the loop.
            Assert.Equal(12, AgentLimits.ConsecutiveFailures(Failures(12)));

            // And BELOW the default is honoured too: a worker that must not flail can be reined in deliberately.
            Assert.Equal(1, AgentLimits.ConsecutiveFailures(Failures(1)));
        }

        [Fact]
        public void A_raised_ceiling_is_what_lets_a_build_loop_survive()
        {
            // The waiting case, as a rule: three failures in a row end the default agent and do NOT end the one
            // that raised its ceiling. This is the difference the owner asked for, pinned without a model.
            Agent plain = Failures(0);
            Agent builder = Failures(10);

            Assert.True(3 >= AgentLimits.ConsecutiveFailures(plain));
            Assert.False(3 >= AgentLimits.ConsecutiveFailures(builder));
        }

        [Fact]
        public void A_nonsense_consecutive_failure_ceiling_falls_back()
        {
            // ⚠️ A negative value must not become a zero-failure run: that would end on the FIRST bad call, which
            // is the opposite of the adaptation the guard exists to allow — and it would look like flakiness.
            Assert.Equal(AgentLimits.DEFAULT_CONSECUTIVE_FAILURES, AgentLimits.ConsecutiveFailures(Failures(-1)));
            Assert.Equal(AgentLimits.DEFAULT_CONSECUTIVE_FAILURES, AgentLimits.ConsecutiveFailures(Failures(int.MinValue)));
        }

        [Fact]
        public void The_consecutive_failure_stop_reason_names_the_ceiling_and_the_remedy()
        {
            // ⚠️ "3 tool calls failed in a row; last error: exit 1" on its own sends a person looking for a fault
            // in an agent that was working. The reason has to name the number in force AND how to lift it — the
            // same discipline the step and wall-clock ceilings follow.
            string why = AgentLimits.ConsecutiveFailureStopReason(Failures(0), 3, AgentLimits.FailureKind.Iteration, "exit 1");

            Assert.Contains("3 tool calls failed in a row", why);
            Assert.Contains("3-consecutive-failure ceiling", why);
            Assert.Contains("exit 1", why);
            Assert.Contains("Max consecutive failures", why);
        }

        [Fact]
        public void The_stop_reason_names_the_agents_own_number_when_it_has_one()
        {
            // With the ceiling raised, the reason must say so — otherwise the reader cannot tell whether the
            // default or their own value stopped the run.
            string why = AgentLimits.ConsecutiveFailureStopReason(Failures(10), 10, AgentLimits.FailureKind.Iteration, "make: *** [build] Error 1");

            Assert.Contains("10-consecutive-failure ceiling", why);
            Assert.Contains("Max consecutive failures", why);
        }

        // ---- The cap enum, and the KIND of failure run ------------------------------------------------
        // Which ceiling ended a run (so it is "Capped · step limit", not an opaque failure), and whether a run
        // of failures is the work (iteration) or the call (stuck) — because the remedy is opposite.

        [Fact]
        public void A_run_limit_stop_names_the_step_ceiling()
        {
            Assert.False(AgentLimits.ShouldContinue(With(80, 0), 0, 80, out _, out RunCap cap));
            Assert.Equal(RunCap.RunSteps, cap);
        }

        [Fact]
        public void A_thread_total_stop_names_the_thread_ceiling()
        {
            Assert.False(AgentLimits.ShouldContinue(With(40, 120), 80, 40, out _, out RunCap cap));
            Assert.Equal(RunCap.ThreadSteps, cap);
        }

        [Fact]
        public void Carrying_on_is_not_a_cap()
        {
            // ⚠️ A run that carries on must NOT be recorded as capped — the cap is only for a run that stopped.
            Assert.True(AgentLimits.ShouldContinue(With(40, 120), 0, 40, out _, out RunCap cap));
            Assert.Equal(RunCap.None, cap);
        }

        [Fact]
        public void A_command_that_ran_and_failed_is_iteration()
        {
            // The build-loop case the guard is relaxed for: every failure carries an exit status.
            Assert.Equal(AgentLimits.FailureKind.Iteration, AgentLimits.ClassifyFailures(new[]
            {
                "exit 1 — 2.1s in /tmp",
                "exit 2 — 0s in /tmp",
                "exit 1 — 1.0s in /home/user/repos/FeFilings/CFDStudio",
            }));
        }

        [Fact]
        public void A_refused_or_malformed_call_is_stuck()
        {
            // The 9bb8cd9c case: the model repeating a mis-called tool. Raising the ceiling would repeat it.
            Assert.Equal(AgentLimits.FailureKind.Stuck,
                AgentLimits.ClassifyFailures(new[] { "'pattern' is required: give the regex to look for." }));
            Assert.Equal(AgentLimits.FailureKind.Stuck,
                AgentLimits.ClassifyFailures(new[] { "No file at [/tmp/x]." }));
            Assert.Equal(AgentLimits.FailureKind.Stuck,
                AgentLimits.ClassifyFailures(new[] { "Refused: a probe is a single plain command" }));
        }

        [Fact]
        public void One_call_level_failure_makes_the_whole_run_stuck()
        {
            // ⚠️ A bigger ceiling must not paper over a malformed call hidden among command failures.
            Assert.Equal(AgentLimits.FailureKind.Stuck, AgentLimits.ClassifyFailures(new[]
            {
                "exit 1 — 2.1s in /tmp",
                "'pattern' is required: give the regex to look for.",
            }));
        }

        [Fact]
        public void No_failures_recorded_is_treated_as_iteration()
        {
            // Defensive: with nothing to judge, do not invent a stuck verdict.
            Assert.Equal(AgentLimits.FailureKind.Iteration, AgentLimits.ClassifyFailures(new string[0]));
            Assert.Equal(AgentLimits.FailureKind.Iteration, AgentLimits.ClassifyFailures(null));
        }

        [Fact]
        public void The_remedy_matches_the_kind()
        {
            // Iteration: raise the ceiling — the failure IS the work.
            string iteration = AgentLimits.ConsecutiveFailureStopReason(Failures(0), 3, AgentLimits.FailureKind.Iteration, "exit 1");
            Assert.Contains("Max consecutive failures", iteration);

            // Stuck: do NOT tell the owner to raise the ceiling — that would only repeat the bad call.
            string stuck = AgentLimits.ConsecutiveFailureStopReason(Failures(0), 3, AgentLimits.FailureKind.Stuck, "'pattern' is required");
            Assert.Contains("3-consecutive-failure ceiling", stuck);
            Assert.DoesNotContain("Max consecutive failures", stuck);
            Assert.Contains("different", stuck);
        }
    }
}