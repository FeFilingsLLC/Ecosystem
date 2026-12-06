using ES.Engine.Service;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The agent memory file: the rules that decide where a memory may live.
    ///
    /// A memory write arrives from a CLIENT and becomes a FILENAME, which is the shape that turns a
    /// convenience feature into a write primitive if nobody checks it. The check and the path are pure, so
    /// they are pinned here; the read and write themselves need the engine's app-data directory and are
    /// exercised by running the engine.
    /// </summary>
    public class EngineMemoryTests
    {
        [Theory]
        [InlineData("chiefTechnicalOfficer")]
        [InlineData("software-1")]
        [InlineData("kb-verifier")]
        [InlineData("frontDesk")]
        [InlineData("agent.v2")]
        public void A_plain_agent_id_is_accepted(string id)
        {
            Assert.True(ESEngineImpl.IsPlainAgentId(id));
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("../etc/passwd")]
        [InlineData("..")]
        [InlineData(".")]
        [InlineData("a/b")]
        [InlineData("a\\b")]
        [InlineData("a b")]
        [InlineData("a\0b")]
        [InlineData("../../rt/appData/agents")]
        public void An_agent_id_that_is_a_path_is_refused(string id)
        {
            // `.` and `..` are refused by name as well as by charset, because they are made of legal
            // characters and still walk the tree.
            Assert.False(ESEngineImpl.IsPlainAgentId(id));
        }

        [Fact]
        public void A_memory_path_is_the_engine_app_data_directory_and_the_agent_id()
        {
            Assert.Equal("/rt/appData/memory/software-1.md", ESEngineImpl.MemoryPath("software-1"));
        }

        [Fact]
        public void A_traversing_id_has_no_memory_path_at_all()
        {
            Assert.Null(ESEngineImpl.MemoryPath("../../etc/passwd"));
            Assert.Null(ESEngineImpl.MemoryPath("a/b"));
            Assert.Null(ESEngineImpl.MemoryPath(null));
        }

        [Fact]
        public void Reading_and_writing_a_traversing_id_refuses_without_touching_anything()
        {
            // Both refuse before any filesystem call, so neither can be aimed outside the directory even
            // if the charset check were ever loosened by accident.
            Assert.False(ESEngineImpl.WriteMemory("../../tmp/pwned", "text"));
            Assert.Equal(string.Empty, ESEngineImpl.ReadMemory("../../tmp/pwned"));
        }

        [Fact]
        public void An_agent_with_no_memory_file_reads_as_empty_rather_than_failing()
        {
            // The normal state for most agents: memory is the exception, not the rule.
            Assert.Equal(string.Empty, ESEngineImpl.ReadMemory("no-such-agent-anywhere"));
        }
    }
}
