using ES.Engine.Service;
using System.Collections.Generic;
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
        /// <summary>Tools that exist whatever the skill library looks like.</summary>
        private static readonly string[] AlwaysBuilt =
        {
            "run_command", "run_on_host", "patch_on_host", "dispatch_agent", "wait", "generate_image",
            "read_file", "search_files", "write_file", "patch"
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
    }
}
