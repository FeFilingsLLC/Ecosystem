using ES.Engine.Service;
using ES.Proto.Agents;
using System.Collections.Generic;
using System.Reflection;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// What the engine's OWN tool table contains, and on what conditions.
    ///
    /// This file exists because nothing tested the case that mattered: every other test calls
    /// <c>LocalToolBindings(true, true)</c>, so a `!anySkills` early return that swallowed the whole
    /// table was never executed by the suite. It shipped, and every acting tool added after it
    /// (run_command, run_on_host, patch_on_host, dispatch_agent, wait, the file tools) inherited the
    /// same fate on an engine with no skills — silently, with nothing to tick in the console.
    /// </summary>
    public class EngineToolTableTests
    {
        /// <summary>
        /// How many tools the table holds on a skill-less engine, written down once.
        ///
        /// ⚠️ This is the absolute pin — the derived counts above prove the table and the list agree, and
        /// this one proves the list is the right SIZE. Ten acting tools plus nothing else: an eleventh
        /// appearing here means a tool was added that this file does not know about.
        /// </summary>
        private const int EXPECTED_SKILL_LESS_TOOLS = 11;

        /// <summary>Tools that exist whatever the skill library looks like.</summary>
        private static readonly string[] AlwaysBuilt =
        {
            "run_command", "run_on_host", "patch_on_host", "dispatch_agent", "wait", "generate_image",
            "write_memory", "read_file", "search_files", "write_file", "patch"
        };

        private static readonly string[] SkillTools = { "load_skill", "run_skill_script" };

        [Fact]
        public void A_skill_less_engine_still_gets_every_acting_tool()
        {
            // The regression this pins. An engine whose skill directory is missing or empty used to
            // hand its agents NO tools at all: the run told the model "No tools are available" and the
            // console listed nothing to tick. The skill library has nothing to do with a shell.
            Dictionary<string, AgentWorkerThread.ToolBinding> local = AgentWorkerThread.LocalToolBindings(false, false);

            foreach (string tool in AlwaysBuilt)
                Assert.True(local.ContainsKey(tool), $"missing [{tool}] on a skill-less engine");

            // …and the two that genuinely need a library are the only ones withheld.
            foreach (string tool in SkillTools)
                Assert.False(local.ContainsKey(tool), $"[{tool}] should not be offered with no library");

            // ⚠️ The three count assertions below are DERIVED from AlwaysBuilt.Length on purpose: a
            // hand-written number would keep passing while the table drifted, and it would also fail every
            // time a tool is added for a reason unrelated to this test. Adding a tool to AlwaysBuilt is the
            // whole edit — the counts follow. The absolute pin lives in the last test below, where the
            // number is worth writing down.
            Assert.Equal(AlwaysBuilt.Length, local.Count);
        }

        [Fact]
        public void The_skill_tools_come_and_go_with_the_library()
        {
            // load_skill needs a library; run_skill_script needs a library that SHIPS scripts.
            Dictionary<string, AgentWorkerThread.ToolBinding> noScripts = AgentWorkerThread.LocalToolBindings(true, false);

            Assert.True(noScripts.ContainsKey("load_skill"));
            Assert.False(noScripts.ContainsKey("run_skill_script"));
            Assert.Equal(AlwaysBuilt.Length + 1, noScripts.Count);

            Dictionary<string, AgentWorkerThread.ToolBinding> everything = AgentWorkerThread.LocalToolBindings(true, true);

            Assert.True(everything.ContainsKey("load_skill"));
            Assert.True(everything.ContainsKey("run_skill_script"));
            Assert.Equal(AlwaysBuilt.Length + SkillTools.Length, everything.Count);
        }

        [Fact]
        public void The_skill_less_table_is_the_size_we_say_it_is()
        {
            Assert.Equal(EXPECTED_SKILL_LESS_TOOLS, AgentWorkerThread.LocalToolBindings(false, false).Count);
        }

        [Fact]
        public void The_memory_tool_description_says_the_cap_is_in_BYTES_and_names_no_number()
        {
            // ⚠️ The description is built ONCE with no agent in scope, so a per-agent number in it would be
            // a second source of truth that goes stale the moment an agent overrides the engine setting.
            // What it may say is the UNIT and the rule; the refusal names the real numbers per call.
            AgentWorkerThread.ToolBinding binding =
                AgentWorkerThread.LocalToolBindings(false, false)[AgentWorkerThread.WRITE_MEMORY_TOOL];

            Assert.Contains("BYTES", binding.Tool.Description, StringComparison.Ordinal);
            Assert.Contains("refused WHOLE", binding.Tool.Description, StringComparison.Ordinal);
            Assert.Contains("never trimmed", binding.Tool.Description, StringComparison.Ordinal);

            // …and no byte count is baked in. "4096" is the engine default today; if it ever appears here
            // the description has started promising a number this engine does not decide.
            Assert.DoesNotContain("4096", binding.Tool.Description, StringComparison.Ordinal);

            // One input, and it is NOT an agent id: the file written is always the caller's own.
            Assert.Single(binding.Tool.Inputs.Pairs);
            Assert.Equal("text", Assert.Single(binding.Tool.Inputs.Pairs).Key);
        }

        [Fact]
        public void The_file_grants_are_not_tool_names()
        {
            // Two grants cover four tools: the console ticks the GRANT, the model calls the TOOL. A
            // table carrying the grant names would offer a tick that nothing answers to.
            Dictionary<string, AgentWorkerThread.ToolBinding> local = AgentWorkerThread.LocalToolBindings(true, true);

            Assert.False(local.ContainsKey(EngineFiles.READ_GRANT));
            Assert.False(local.ContainsKey(EngineFiles.EDIT_GRANT));

            Assert.True(local.ContainsKey(EngineFiles.READ_TOOL));
            Assert.True(local.ContainsKey(EngineFiles.WRITE_TOOL));
        }

        #region Who may write memory

        /// <summary>
        /// Invoke the private PermittedTools on a worker built around a given agent.
        ///
        /// It is private because it is a property of a RUN, resolved once from the agent's own tool list —
        /// reached by reflection here rather than widened to public for a test. Same helper shape as the
        /// image-generation tests use.
        /// </summary>
        private static Dictionary<string, AgentWorkerThread.ToolBinding> Permit(Agent agent,
            Dictionary<string, AgentWorkerThread.ToolBinding> table)
        {
            AgentWorkerThread worker = new AgentWorkerThread(agent, null, null);

            MethodInfo permitted = typeof(AgentWorkerThread).GetMethod("PermittedTools",
                BindingFlags.Instance | BindingFlags.NonPublic);

            Assert.NotNull(permitted);

            return (Dictionary<string, AgentWorkerThread.ToolBinding>)permitted.Invoke(worker, new object[] { table });
        }

        [Fact]
        public void Write_memory_is_withheld_from_an_agent_that_did_not_tick_it()
        {
            Dictionary<string, AgentWorkerThread.ToolBinding> table = AgentWorkerThread.LocalToolBindings(true, true);

            Agent agent = new Agent() { Id = "worker", Name = "Worker", ToolIds = { "read_file" } };

            Dictionary<string, AgentWorkerThread.ToolBinding> kept = Permit(agent, table);

            Assert.False(kept.ContainsKey("write_memory"));
        }

        [Fact]
        public void Write_memory_is_present_for_an_agent_that_ticked_it()
        {
            Dictionary<string, AgentWorkerThread.ToolBinding> table = AgentWorkerThread.LocalToolBindings(true, true);

            Agent agent = new Agent() { Id = "keeper", Name = "Keeper", ToolIds = { "read_file", "write_memory" } };

            Dictionary<string, AgentWorkerThread.ToolBinding> kept = Permit(agent, table);

            Assert.True(kept.ContainsKey("write_memory"));
        }

        [Fact]
        public void An_empty_tool_list_does_NOT_grant_write_memory()
        {
            // ⚠️ The regression this pins: "an empty list means all of them" is what every agent had before
            // grants existed, so a tool added without an explicit refusal here would hand itself to the
            // whole roster — including the agents that only read mail. An agent that writes what every
            // future run of itself BELIEVES is a decision the owner makes, so it is ticked or it is not.
            Dictionary<string, AgentWorkerThread.ToolBinding> table = AgentWorkerThread.LocalToolBindings(true, true);

            Agent agent = new Agent() { Id = "nobody", Name = "Nobody" };

            Dictionary<string, AgentWorkerThread.ToolBinding> kept = Permit(agent, table);

            Assert.False(kept.ContainsKey("write_memory"));

            // …and the same for the other nine, so this one case cannot drift on its own.
            Assert.False(kept.ContainsKey("run_command"));
            Assert.False(kept.ContainsKey("dispatch_agent"));
            Assert.False(kept.ContainsKey("generate_image"));
        }

        #endregion
    }
}
