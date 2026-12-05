using ES.Engine.Service;
using System.Collections.Generic;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The one terminal rule that is PER AGENT: who may push to a branch that deploys.
    ///
    /// A push to `main` in one of these repositories is a production release, so the default is a
    /// refusal for every agent — and the `terminal_push_main` grant is the only thing that lifts it, for
    /// the agent holding it. These pin both halves, and pin that a force push stays refused for EVERYONE
    /// including the CTO: the grant is permission to ship a commit, not to rewrite one.
    /// </summary>
    public class EngineTerminalBranchTests
    {
        [Fact]
        public void Without_the_grant_a_push_to_main_is_refused()
        {
            string refusal = EngineTerminal.Refuse("git push origin main", false);

            Assert.NotNull(refusal);
            Assert.Contains("DEPLOYS TO PRODUCTION", refusal);
        }

        [Fact]
        public void The_refusal_names_what_would_allow_it()
        {
            // The estate's rule for every refusal: name the thing that IS allowed, so the reader is not
            // left guessing whether some other door exists.
            string refusal = EngineTerminal.Refuse("git push origin main", false);

            Assert.Contains(EngineTerminal.MAIN_PUSH_GRANT, refusal);
        }

        [Theory]
        [InlineData("git push origin main")]
        [InlineData("git push origin master")]
        [InlineData("git push origin HEAD:main")]
        [InlineData("git push origin refs/heads/main")]
        [InlineData("git -C ~/repos/FeFilings/CyborgAge push origin main")]
        public void The_grant_lifts_the_refusal_on_every_spelling(string command)
        {
            Assert.NotNull(EngineTerminal.Refuse(command, false));
            Assert.Null(EngineTerminal.Refuse(command, true));
        }

        [Fact]
        public void A_force_push_is_refused_even_with_the_grant()
        {
            string refusal = EngineTerminal.Refuse("git push --force origin main", true);

            Assert.NotNull(refusal);
            Assert.Contains("force push", refusal);
        }

        [Fact]
        public void A_named_branch_stays_nobody_else_s_business()
        {
            // `my-main-fix` is a perfectly good branch name, and a substring test would refuse it.
            Assert.Null(EngineTerminal.Refuse("git push origin my-main-fix", false));
            Assert.Null(EngineTerminal.Refuse("git push origin main-fix", false));

            // …and the grant changes nothing about that.
            Assert.Null(EngineTerminal.Refuse("git push origin my-main-fix", true));
        }

        [Fact]
        public void The_grant_is_offered_to_the_console_but_is_not_a_tool()
        {
            // ⚠️ The regression that matters. The console ticks what GetToolList reports, so a grant
            // missing from the checklist can be withheld and never GIVEN — which is how a permission
            // comes to exist only in agents.json. It must be offered… and it must NOT be offered as a
            // tool, because nothing in the table answers to it.
            var grants = AgentWorkerThread.GrantChecklist();

            Assert.Contains(grants, g => g.Name == EngineTerminal.MAIN_PUSH_GRANT);
            Assert.Contains(grants, g => g.Name == EngineFiles.READ_GRANT);
            Assert.Contains(grants, g => g.Name == EngineFiles.EDIT_GRANT);

            Dictionary<string, AgentWorkerThread.ToolBinding> tools = AgentWorkerThread.LocalToolBindings(true, true);

            Assert.False(tools.ContainsKey(EngineTerminal.MAIN_PUSH_GRANT));
        }
    }
}
