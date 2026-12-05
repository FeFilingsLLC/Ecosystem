using ES.Engine.Service;
using ES.Proto.Agents;
using System.Collections.Generic;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The rules that decide whether one agent may hand work to another.
    ///
    /// These are pinned without a running engine on purpose: the refusals are the part that must
    /// hold whatever the roster happens to look like, and a rule that only holds when a live agent
    /// exists is not pinned at all.
    ///
    /// ⚠️ The list is the CALLER's own. The rule used to be one engine-wide list (DISPATCHABLEAGENTS
    /// in esengine.cfg) plus "an agent that holds the dispatch tool is never dispatched". Both are
    /// gone: an agent's list is now a property of that agent, and a dispatcher IS dispatchable when
    /// the caller names it — which is how the Operations Officer hands the CTO a software job.
    /// </summary>
    public class EngineDispatchTests
    {
        private const string DISPATCH = "dispatch_agent";

        private static Agent AnAgent(string id, string[] tools = null, string[] dispatchable = null)
        {
            Agent agent = new Agent() { Id = id };

            if (tools != null)
                foreach (string tool in tools)
                    agent.ToolIds.Add(tool);

            if (dispatchable != null)
                foreach (string target in dispatchable)
                    agent.DispatchableAgentIds.Add(target);

            return agent;
        }

        // The roster shape the owner chose on 2026-10-07: the officer dispatches the CTO and HR;
        // the CTO dispatches its team. Nothing else dispatches anything.
        private static Agent Officer() => AnAgent("operationsOfficer", new[] { DISPATCH, "run_on_host" },
                                                  new[] { "frontDesk", "chiefTechnicalOfficer" });

        private static Agent Cto() => AnAgent("chiefTechnicalOfficer", new[] { DISPATCH, "run_command" },
                                              new[] { "software-1", "software-2", "software-3", "software-4", "kb-verifier" });

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void A_dispatch_that_names_no_agent_is_refused(string target)
        {
            Assert.NotNull(EngineDispatch.RefuseDispatch("operationsOfficer", target, "do the thing",
                Officer(), AnAgent("chiefTechnicalOfficer")));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void A_dispatch_with_no_work_is_refused(string task)
        {
            // An agent that is dispatched cannot ask a question back, so an empty brief is not a
            // small brief — it is a run that will invent its own scope.
            Assert.NotNull(EngineDispatch.RefuseDispatch("operationsOfficer", "chiefTechnicalOfficer", task,
                Officer(), Cto()));
        }

        [Fact]
        public void An_agent_with_no_list_of_its_own_may_dispatch_nobody()
        {
            // The estate's reachability rule, now read per agent: nothing declared means nothing
            // reachable. A worker with an empty list is not a dispatcher at all.
            string refusal = EngineDispatch.RefuseDispatch("software-1", "software-2", "do the thing",
                AnAgent("software-1"), AnAgent("software-2"));

            Assert.NotNull(refusal);
            Assert.Contains("may dispatch nobody", refusal);
        }

        [Fact]
        public void An_unknown_caller_cannot_dispatch()
        {
            // With no caller there is no list to read — say that, rather than reporting an empty list.
            string refusal = EngineDispatch.RefuseDispatch("nobody", "chiefTechnicalOfficer", "do the thing",
                null, Cto());

            Assert.NotNull(refusal);
            Assert.Contains("no agent named", refusal);
        }

        [Fact]
        public void An_agent_cannot_dispatch_itself()
        {
            string refusal = EngineDispatch.RefuseDispatch("chiefTechnicalOfficer", "chiefTechnicalOfficer",
                "plan your own work", Cto(), Cto());

            Assert.NotNull(refusal);
            Assert.Contains("itself", refusal);
        }

        [Fact]
        public void A_target_not_on_the_callers_list_is_refused()
        {
            // The officer may dispatch the CTO — but not the CTO's team. The list is the caller's.
            string refusal = EngineDispatch.RefuseDispatch("operationsOfficer", "software-2", "do the thing",
                Officer(), AnAgent("software-2"));

            Assert.NotNull(refusal);
            Assert.Contains("not on", refusal);
            Assert.Contains("chiefTechnicalOfficer", refusal);   // the refusal names what it MAY dispatch

            // ...and it must not offer the refused name as a permitted one.
            string offered = refusal.Substring(refusal.IndexOf("may dispatch", System.StringComparison.Ordinal));
            Assert.DoesNotContain("software-2", offered);
        }

        [Fact]
        public void One_agents_list_does_not_open_another()
        {
            // software-2 is dispatchable by the CTO, and that must not make it dispatchable by the
            // officer. This is the whole point of the list being per agent.
            Assert.NotNull(EngineDispatch.RefuseDispatch("operationsOfficer", "software-2", "do the thing",
                Officer(), AnAgent("software-2")));

            Assert.Null(EngineDispatch.RefuseDispatch("chiefTechnicalOfficer", "software-2", "do the thing",
                Cto(), AnAgent("software-2")));
        }

        [Fact]
        public void An_agent_that_does_not_exist_is_refused()
        {
            string refusal = EngineDispatch.RefuseDispatch("operationsOfficer", "software-9", "do the thing",
                AnAgent("operationsOfficer", null, new[] { "software-9" }), null);

            Assert.NotNull(refusal);
            Assert.Contains("no agent named", refusal);
        }

        [Fact]
        public void The_officer_may_dispatch_the_CTO()
        {
            // ⭐ The case that was refused until now. The CTO holds the dispatch tool itself, and the
            // old flat rule ("an agent that holds this tool is never dispatched") made this impossible.
            // Per-agent lists replace that rule: direction, not a blanket refusal, is what shapes the
            // graph, and the owner's lists make this edge legitimate.
            Assert.Null(EngineDispatch.RefuseDispatch("operationsOfficer", "chiefTechnicalOfficer",
                "Take the engine-network plan through the trust decision; acceptance: a written design "
                + "with the options and a recommendation.",
                Officer(), Cto()));
        }

        [Fact]
        public void The_dispatch_tool_is_in_the_table_so_it_can_be_granted()
        {
            // A tool that is not in the built-in table cannot be ticked in the console, so it cannot
            // be granted to anyone — this is the half that makes "only the CTO has it" expressible.
            Dictionary<string, AgentWorkerThread.ToolBinding> local = AgentWorkerThread.LocalToolBindings(true, true);

            Assert.True(local.ContainsKey(DISPATCH));
        }

        [Fact]
        public void A_started_dispatch_hands_back_the_thread_and_how_to_collect_it()
        {
            // The dispatch no longer waits: what the caller is told has to carry the handle and the
            // one instruction that makes the handle useful — read it with wait, when you choose.
            DispatchOutcome outcome = new DispatchOutcome()
            {
                Target = "software-3",
                ThreadId = "8f2c1a44-1e0b-4b6a-9a5c-1d2e3f4a5b6c",
                Started = true,
                ElapsedSeconds = 0.4
            };

            string report = EngineDispatch.BuildReport(outcome);

            Assert.Contains("8f2c1a44-1e0b-4b6a-9a5c-1d2e3f4a5b6c", report);
            Assert.Contains("wait", report);
            Assert.Contains("started", report);
            Assert.Contains("Verify the artefact", report);   // the caution travels with the handle
            Assert.DoesNotContain("did not start", report);
        }

        [Fact]
        public void A_dispatch_that_did_not_start_says_why_and_offers_no_collection_instruction()
        {
            // An engine that refused the run (its concurrency limit, a target gone between check and
            // call) must NOT send the caller off to wait on a thread that was never started.
            DispatchOutcome outcome = new DispatchOutcome()
            {
                Target = "software-3",
                Message = "Engine is at its limit of 8 concurrent operations",
                Started = false,
                ElapsedSeconds = 0.2
            };

            string report = EngineDispatch.BuildReport(outcome);

            Assert.Contains("did not start", report);
            Assert.Contains("at its limit", report);
            Assert.DoesNotContain("`wait`", report);
        }

        [Fact]
        public void A_dispatch_with_no_reason_still_says_what_happened()
        {
            DispatchOutcome outcome = new DispatchOutcome() { Target = "software-3", Started = false };

            string report = EngineDispatch.BuildReport(outcome);

            Assert.Contains("did not start", report);
            Assert.Contains("no reason", report);
        }
    }
}
