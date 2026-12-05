using ES.Projects;
using System.Collections.Generic;
using Xunit;

namespace ES.Projects.UnitTests
{
    /// <summary>
    /// The orchestrator's plan turn. Two things are pinned here because both were wrong: the column a split
    /// card goes back into (it used to be the literal "Backlog" whichever columns the burn was actually
    /// working), and the column a finished card moves to (the burn's own Done selection, not "Pending Review").
    /// </summary>
    public sealed class BurnPromptTests
    {
        static BoardStore.Column Column(long id, string name) =>
            new BoardStore.Column { Id = id, BoardId = 1, Name = name, Position = (int)id, Version = 1 };

        static BoardStore.Card Card(long id, long columnId, string title) =>
            new BoardStore.Card { Id = id, BoardId = 1, ColumnId = columnId, Title = title, Version = 1 };

        [Fact]
        public void ThePlanNamesTheColumnEachCardIsIn()
        {
            var columns = new List<BoardStore.Column> { Column(1, "Todo"), Column(2, "Doing"), Column(3, "Shipped") };
            var pending = new List<BoardStore.Card> { Card(7, 2, "Fix the thing"), Card(9, 1, "Write the doc") };

            var burn = new BoardStore.Burn { Id = 3, BoardId = 1, OrchestratorAgentId = "chiefTechnicalOfficer",
                                             DoneColumnIds = "3" };

            string prompt = BurnPrompt.BuildPlan(burn, "cyborgage", pending, columns, replan: false);

            Assert.Contains("#7  [Doing]", prompt);
            Assert.Contains("#9  [Todo]", prompt);
            Assert.Contains("ITS OWN column", prompt);
            Assert.DoesNotContain("Backlog", prompt);
        }

        [Fact]
        public void ThePlanAsksForNoWorkAndSaysTheOrderIsExpressedByMoving()
        {
            var columns = new List<BoardStore.Column> { Column(1, "Todo"), Column(2, "Done") };
            var burn = new BoardStore.Burn { Id = 3, BoardId = 1, OrchestratorAgentId = "orchestrator",
                                             DoneColumnIds = "2" };

            string prompt = BurnPrompt.BuildPlan(burn, "b", new List<BoardStore.Card>(), columns, replan: true);

            Assert.Contains("Start no work", prompt);
            Assert.Contains("RE-PLAN", prompt);
            Assert.Contains("--position", prompt);
            Assert.Contains("\"break\",\"<cardId>\",\"--into\"", prompt);
            Assert.Contains("(none)", prompt);
        }

        [Fact]
        public void DoneColumnIsTheBurnsOwnSelectionResolvedToItsName()
        {
            var columns = new List<BoardStore.Column> { Column(1, "Todo"), Column(2, "Ready"), Column(3, "Shipped") };

            var burn = new BoardStore.Burn { DoneColumnIds = "3,2" };

            Assert.Equal("Shipped", BurnPrompt.DoneColumn(burn, columns));
        }

        [Fact]
        public void A_burn_with_no_done_column_resolves_to_null()
        {
            var columns = new List<BoardStore.Column> { Column(1, "Todo") };

            Assert.Null(BurnPrompt.DoneColumn(new BoardStore.Burn { DoneColumnIds = "" }, columns));
            Assert.Null(BurnPrompt.DoneColumn(null, columns));
        }

        [Fact]
        public void ThePlanIsShorterThanTheOneItReplaced()
        {
            var columns = new List<BoardStore.Column> { Column(1, "Todo") };
            var pending = new List<BoardStore.Card> { Card(1, 1, "One"), Card(2, 1, "Two") };
            var burn = new BoardStore.Burn { Id = 1, BoardId = 1, OrchestratorAgentId = "a", DoneColumnIds = "" };

            string prompt = BurnPrompt.BuildPlan(burn, "b", pending, columns, replan: false);

            Assert.True(prompt.Length < 2000, $"plan prompt is {prompt.Length} chars");
        }
    }
}
