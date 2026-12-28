using ES.Engine.Service;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The default terminal roots: repos, tools, /tmp — in that order.
    ///
    /// These tests read the PURE half of AllowedRoots() (DefaultRootCandidates + ExistingRoots), so they
    /// never touch TERMINALROOTS or any process-wide engine configuration and need no collection fixture.
    /// </summary>
    public class EngineTerminalRootsTests
    {
        /// <summary>
        /// `repos` must stay first: callers take roots[0] as the default working directory and generated
        /// images are written under it. Inserting anything ahead of it would move both.
        /// </summary>
        [Fact]
        public void DefaultRoots_are_repos_then_tools_then_tmp()
        {
            List<string> candidates = EngineTerminal.DefaultRootCandidates("/home/agent");

            Assert.Equal(3, candidates.Count);
            Assert.Equal(Path.Combine("/home/agent", "repos"), candidates[0]);
            Assert.Equal(Path.Combine("/home/agent", "tools"), candidates[1]);
            Assert.Equal("/tmp", candidates[2]);
        }

        /// <summary>A tools directory nobody created yet is skipped, not handed to an agent.</summary>
        [Fact]
        public void ExistingRoots_skip_a_missing_directory_and_keep_the_order()
        {
            List<string> candidates = new List<string> { "/exists-a", "/missing", "/exists-b" };

            List<string> roots = EngineTerminal.ExistingRoots(candidates, p => p != "/missing");

            Assert.Equal(new[] { Path.GetFullPath("/exists-a"), Path.GetFullPath("/exists-b") }, roots);
        }

        /// <summary>The two halves together: a home with repos but no tools still yields repos then /tmp.</summary>
        [Fact]
        public void Missing_tools_root_falls_out_of_the_defaults_without_moving_repos()
        {
            string home = Path.Combine(Path.GetTempPath(), "roots-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(home, "repos"));

            try
            {
                List<string> roots = EngineTerminal.ExistingRoots(
                    EngineTerminal.DefaultRootCandidates(home), Directory.Exists);

                Assert.Equal(Path.GetFullPath(Path.Combine(home, "repos")), roots[0]);
                Assert.DoesNotContain(Path.Combine(home, "tools"), roots);
            }
            finally
            {
                if (Directory.Exists(home))
                    Directory.Delete(home, true);
            }
        }
    }
}
