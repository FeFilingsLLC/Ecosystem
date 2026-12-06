using ES.Engine.Service;
using System.Collections.Generic;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The rules that decide whether a wait is allowed — pinned without an engine, a clock, a thread
    /// or a job, because a rule that only holds when a live run happens to exist is not pinned at all.
    /// </summary>
    public class EngineWaitTests
    {
        private const string WAIT = "wait";

        private static readonly string AThread = "8f2c1a44-1e0b-4b6a-9a5c-1d2e3f4a5b6c";

        private static readonly string AJob = "9f2c1a44be01";

        [Fact]
        public void A_wait_with_no_target_is_refused()
        {
            // "Wait" with nothing to wait for is a model that has lost the thread of what it asked for.
            Assert.NotNull(EngineWait.RefuseWait(null, null, null, false, out _));
            Assert.NotNull(EngineWait.RefuseWait("  ", "", "  ", false, out _));
        }

        [Fact]
        public void A_wait_naming_more_than_one_target_is_refused()
        {
            // A clock, a run and a job are three different questions; answering two at once would mean
            // guessing which one the answer belongs to.
            Assert.Contains("exactly ONE", EngineWait.RefuseWait("30", AThread, null, false, out _));
            Assert.Contains("exactly ONE", EngineWait.RefuseWait(null, AThread, AJob, false, out _));
            Assert.Contains("exactly ONE", EngineWait.RefuseWait("30", null, AJob, false, out _));
        }

        [Fact]
        public void Peek_without_a_thread_is_refused()
        {
            string refusal = EngineWait.RefuseWait("30", null, null, true, out _);

            Assert.NotNull(refusal);
            Assert.Contains("thread", refusal);
        }

        [Theory]
        [InlineData("0")]
        [InlineData("-5")]
        [InlineData("soon")]
        [InlineData("1.5")]
        public void A_clock_wait_that_is_not_a_positive_whole_number_is_refused(string seconds)
        {
            Assert.NotNull(EngineWait.RefuseWait(seconds, null, null, false, out _));
        }

        [Fact]
        public void A_clock_wait_is_bounded_and_the_refusal_names_the_ceiling()
        {
            // "Wait an hour" must not be the way a step outlives every ceiling on the run.
            string refusal = EngineWait.RefuseWait((EngineWait.MAX_WAIT_SECONDS + 1).ToString(), null, null,
                false, out _);

            Assert.NotNull(refusal);
            Assert.Contains(EngineWait.MAX_WAIT_SECONDS.ToString(), refusal);

            Assert.Null(EngineWait.RefuseWait(EngineWait.MAX_WAIT_SECONDS.ToString(), null, null, false, out int allowed));
            Assert.Equal(EngineWait.MAX_WAIT_SECONDS, allowed);
        }

        [Fact]
        public void A_thread_id_that_is_not_one_is_refused_before_it_can_be_a_path()
        {
            // Session ids are file names, so this check is also what stops "../../etc/passwd".
            Assert.NotNull(EngineWait.RefuseWait(null, "../../etc/passwd", null, false, out _));
            Assert.NotNull(EngineWait.RefuseWait(null, "not a thread id", null, false, out _));
        }

        [Fact]
        public void A_job_handle_that_is_not_one_is_refused()
        {
            // It is only a dictionary key today, which is exactly how a loose identifier becomes a
            // path or a shell argument later.
            Assert.NotNull(EngineWait.RefuseWait(null, null, "../../etc/passwd", false, out _));
            Assert.NotNull(EngineWait.RefuseWait(null, null, "job; rm -rf /", false, out _));
            Assert.NotNull(EngineWait.RefuseWait(null, null, "not a handle", false, out _));

            Assert.True(EngineWait.IsValidJobId(AJob));
            Assert.False(EngineWait.IsValidJobId(AJob + "x"));
            Assert.False(EngineWait.IsValidJobId(""));
            Assert.False(EngineWait.IsValidJobId(new string('a', 33)));
        }

        [Fact]
        public void A_well_formed_wait_on_a_thread_is_allowed_through()
        {
            Assert.Null(EngineWait.RefuseWait(null, AThread, null, false, out _));
            Assert.Null(EngineWait.RefuseWait(null, AThread, null, true, out _));   // peek is the same target
        }

        [Fact]
        public void A_well_formed_wait_on_a_job_is_allowed_through()
        {
            Assert.Null(EngineWait.RefuseWait(null, null, AJob, false, out _));
        }

        [Fact]
        public void The_wait_tool_is_in_the_table_so_it_can_be_granted()
        {
            // Same half as dispatch: a tool that is not in the built-in table cannot be ticked in the
            // console, so it could never be granted to the one agent that needs it.
            Dictionary<string, AgentWorkerThread.ToolBinding> local = AgentWorkerThread.LocalToolBindings(true, true);

            Assert.True(local.ContainsKey(WAIT));
        }

        [Fact]
        public void Both_command_tools_offer_the_background_form()
        {
            // The `background` input is what makes "wait for a process" something a model can ask for,
            // and a parameter the table does not advertise is a capability no agent will find.
            Dictionary<string, AgentWorkerThread.ToolBinding> local = AgentWorkerThread.LocalToolBindings(true, true);

            AgentWorkerThread.ToolBinding binding;
            Assert.True(local.TryGetValue("run_command", out binding));
            Assert.Contains(EngineTerminal.BACKGROUND_PARAM, binding.Tool.Description);

            // The estate tool offers it too, same parameter and same meaning: a long read or a deploy is
            // the other thing that outlives a run.
            Assert.True(local.TryGetValue("run_on_host", out binding));
            Assert.Contains(EngineTerminal.BACKGROUND_PARAM, binding.Tool.Description);
        }
    }
}
