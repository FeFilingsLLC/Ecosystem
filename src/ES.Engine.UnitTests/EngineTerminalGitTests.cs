using System;
using System.Collections.Generic;
using System.IO;
using ES.Engine.Service;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The terminal hands a command a git credential as a PATH, never as a value.
    ///
    /// These pin the two halves of that: a shell that gets the askpass helper can fetch (which an
    /// agent that can read a repository otherwise cannot), and the environment that reaches the
    /// command holds no secret even when it is misconfigured.
    /// </summary>
    public class EngineTerminalGitTests
    {
        [Fact]
        public void An_unset_askpass_leaves_git_exactly_as_it_was()
        {
            var environment = new Dictionary<string, string>();

            EngineTerminal.AddGitAskPass(environment, null);

            Assert.Empty(environment);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        public void A_blank_askpass_setting_is_not_a_configuration(string askPassPath)
        {
            var environment = new Dictionary<string, string>();

            EngineTerminal.AddGitAskPass(environment, askPassPath);

            Assert.Empty(environment);
        }

        [Fact]
        public void A_path_that_is_not_there_is_not_half_configured()
        {
            // Better to leave git as it was than to point GIT_ASKPASS at nothing: that turns every
            // git call into a credential failure nobody can explain.
            var environment = new Dictionary<string, string>();

            EngineTerminal.AddGitAskPass(environment, Path.Combine(Path.GetTempPath(), "no-such-askpass-" + Guid.NewGuid().ToString("N")));

            Assert.Empty(environment);
        }

        [Fact]
        public void A_configured_askpass_gives_git_the_path_and_nothing_else()
        {
            string helper = Path.Combine(Path.GetTempPath(), $"askpass-{Guid.NewGuid():N}.sh");
            File.WriteAllText(helper, "#!/bin/sh\necho x-access-token\n");

            try
            {
                var environment = new Dictionary<string, string>();

                EngineTerminal.AddGitAskPass(environment, "  " + helper + "  ");

                Assert.Equal(helper, environment["GIT_ASKPASS"]);
                Assert.Equal("force", environment["GIT_ASKPASS_REQUIRE"]);
                Assert.Equal("0", environment["GIT_TERMINAL_PROMPT"]);

                // The whole point: a path travels, a credential does not.
                Assert.Equal(3, environment.Count);
            }
            finally
            {
                File.Delete(helper);
            }
        }

        [Theory]
        [InlineData("~/repos/FeFilings/SB", "/home/fefilings", "/home/fefilings/repos/FeFilings/SB")]
        [InlineData("~", "/home/fefilings", "/home/fefilings")]
        [InlineData("/home/fefilings/repos", "/home/fefilings", "/home/fefilings/repos")]
        [InlineData("FeFilings/SB", "/home/fefilings", "FeFilings/SB")]
        public void A_leading_tilde_is_expanded_and_everything_else_is_left_alone(string path, string home, string expected)
        {
            // `~` is not a rooted path on Unix, so before this it was appended to the first root and
            // became /home/fefilings/repos/~/repos/FeFilings/SB. A real run hit exactly that.
            Assert.Equal(expected, EngineTerminal.ExpandHome(path, home));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void A_blank_path_is_returned_unchanged(string path)
        {
            // The caller decides what a blank cwd means (the first root); this must not invent one.
            Assert.Equal(path ?? string.Empty, EngineTerminal.ExpandHome(path, "/home/fefilings"));
        }

        [Fact]
        public void Without_a_home_directory_nothing_is_invented()
        {
            Assert.Equal("~/repos", EngineTerminal.ExpandHome("~/repos", null));
        }
    }
}
