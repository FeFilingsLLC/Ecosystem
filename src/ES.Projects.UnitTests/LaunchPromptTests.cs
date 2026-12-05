using ES.Projects;
using System.Collections.Generic;
using Xunit;

namespace ES.Projects.UnitTests
{
    /// <summary>
    /// The launch prompt is the interface between a card and an agent, so its load-bearing instructions are
    /// pinned here: the card id, the board CLI, "never on main" for work, "do not implement" for a plan — and
    /// the two COLUMN names, which must come from the board rather than being recited at every card.
    ///
    /// The bug this replaced: every work prompt ended "move card N to Pending Review" whatever the board's
    /// columns or the burn's Done selection were, and every split/plan card was created in "Backlog" whether
    /// or not a column of that name existed.
    /// </summary>
    public sealed class LaunchPromptTests
    {
        static LaunchPrompt.CardContext Context(string column = "Backlog", string done = "Pending Review") =>
            new LaunchPrompt.CardContext(column, done);

        [Fact]
        public void WorkPromptPointsAtTheCardAndForbidsMain()
        {
            string prompt = LaunchPrompt.Build("cyborgage", 20, "work", "software-1", Context());

            Assert.Contains("card #20", prompt);
            Assert.Contains("cyborgage", prompt);
            Assert.Contains(LaunchPrompt.BoardSkillId, prompt);
            Assert.Contains("never on main", prompt);
        }

        [Fact]
        public void TheDoneColumnIsTheOneTheCallerResolved()
        {
            // The burn's Done selection, resolved to its name by BurnPrompt.DoneColumn.
            string prompt = LaunchPrompt.Build("board", 7, "work", "software-1", Context(done: "Ready to ship"));

            Assert.Contains("\"Ready to ship\"", prompt);
            Assert.DoesNotContain("Pending Review", prompt);
        }

        [Fact]
        public void A_board_with_no_review_column_is_told_to_leave_the_card_alone()
        {
            string prompt = LaunchPrompt.Build("board", 7, "work", "software-1", Context(done: null));

            Assert.Contains("no review column", prompt);
            Assert.DoesNotContain("\"move\"", prompt);
        }

        [Fact]
        public void PlanPromptForbidsImplementationAndUsesTheCardsOwnColumn()
        {
            string prompt = LaunchPrompt.Build("cyborgage", 20, "plan", "chiefTechnicalOfficer",
                                               Context(column: "Ideas"));

            Assert.Contains("PLANNING run", prompt);
            Assert.Contains("\"--column\",\"Ideas\"", prompt);
            Assert.Contains("\"--board\",\"cyborgage\"", prompt);
            Assert.Contains("do not implement", prompt);
            Assert.Contains("card #20", prompt);

            // "Backlog" is a board's column name, not a constant of the prompt.
            Assert.DoesNotContain("Backlog", prompt);
        }

        [Fact]
        public void ThePromptNoLongerTeachesAShellPrefixThatCannotWork()
        {
            // run_skill_script builds an argv, so `BOARD_ACTOR=x` arrives as a stray token. The engine sets
            // ES_AGENT_ID instead and board.py takes its actor from it.
            string prompt = LaunchPrompt.Build("board", 7, "work", "software-1", Context());

            Assert.DoesNotContain("BOARD_ACTOR=", prompt);
            Assert.Contains("run_skill_script", prompt);
        }

        [Fact]
        public void ThePromptIsShortEnoughToRead()
        {
            // It is resent with every turn of the run, so length is a running cost, not just a style question.
            // (The prompt this replaced was ~2,300 characters of mostly repeated command lines.)
            string work = LaunchPrompt.Build("board", 7, "work", "software-1", Context());
            string plan = LaunchPrompt.Build("board", 7, "plan", "software-1", Context());

            Assert.True(work.Length < 1500, $"work prompt is {work.Length} chars");

            // The plan prompt carries one extra paragraph now: the tier vocabulary and the rule that the
            // assignee is left to the board. Worth its ~250 characters — it is the difference between a
            // split that lands design work on a 1.5B model and one that does not.
            Assert.True(plan.Length < 1800, $"plan prompt is {plan.Length} chars");
        }


        // ---- which column counts as the review column ------------------------------------------------

        static BoardStore.Column Column(long id, string name) =>
            new BoardStore.Column { Id = id, BoardId = 1, Name = name, Position = (int)id, Version = 1 };

        [Fact]
        public void TheReviewColumnPrefersTheSpecificName()
        {
            var columns = new List<BoardStore.Column>
            {
                Column(1, "Backlog"), Column(2, "In Progress"), Column(3, "Done"), Column(4, "Pending Review")
            };

            Assert.Equal("Pending Review", LaunchPrompt.ReviewColumn(columns));
        }

        [Fact]
        public void A_board_that_calls_it_Done_still_matches()
        {
            var columns = new List<BoardStore.Column> { Column(1, "Todo"), Column(2, "done") };

            Assert.Equal("done", LaunchPrompt.ReviewColumn(columns));
        }

        [Fact]
        public void A_board_with_no_review_column_gets_null()
        {
            var columns = new List<BoardStore.Column> { Column(1, "Open"), Column(2, "Shipped-it") };

            Assert.Null(LaunchPrompt.ReviewColumn(columns));
            Assert.Null(LaunchPrompt.ReviewColumn(null));
        }

        [Fact]
        public void An_archived_column_is_not_the_review_column()
        {
            var columns = new List<BoardStore.Column>
            {
                new BoardStore.Column { Id = 1, BoardId = 1, Name = "Pending Review", ArchivedAt = "2026-01-01T00:00:00Z" },
                Column(2, "Done")
            };

            Assert.Equal("Done", LaunchPrompt.ReviewColumn(columns));
        }
    }
}
