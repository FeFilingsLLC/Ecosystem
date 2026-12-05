using ES.Projects;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace ES.Projects.UnitTests
{
    /// <summary>
    /// The delete verbs. They are the only irreversible thing the board can do, so what is pinned here is
    /// the refusal surface rather than the happy path: no confirm, the wrong confirm, a burn in flight, a
    /// column that still holds cards, the last column — and that a delete really does take the things that
    /// hang off a card with it, including the file on disk.
    /// </summary>
    public sealed class BoardDeleteTests
    {
        static readonly string[] Roster = { "software-1", "frontDesk" };

        [Fact]
        public void Deleting_a_board_needs_a_confirm_that_names_it()
        {
            using Sandbox box = new Sandbox();

            box.Store.CreateBoard("probe", "Probe", "", "roger", "lan");

            BoardStore.Refusal missing = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.DeleteBoard("probe", null, "roger", "lan"));
            Assert.Equal(400, missing.Status);
            Assert.Contains("cannot be undone", missing.Message);

            BoardStore.Refusal wrong = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.DeleteBoard("probe", "1", "roger", "lan"));
            Assert.Equal(400, wrong.Status);
            Assert.Contains("nothing was deleted", wrong.Message);

            // Still there.
            Assert.NotNull(box.Store.GetBoard("probe"));
        }

        [Fact]
        public void Deleting_a_board_takes_its_columns_cards_and_events_and_says_what_it_took()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("probe", "Probe", "", "roger", "lan");
            BoardStore.Column column = box.Store.CreateColumn(board.Id, "Todo", "roger", "lan");
            BoardStore.Card card = box.Store.CreateCard(board.Id, column.Id, "A probe card", "brief",
                                                        null, null, null, null, Roster, "roger", "lan");
            box.Store.AddNote(card.Id, "a note", "roger", "lan");

            BoardStore.DeleteReport report = box.Store.DeleteBoard("probe", "PROBE", "roger", "lan");

            Assert.Equal(1, report.Boards);
            Assert.Equal(1, report.Columns);
            Assert.Equal(1, report.Cards);
            Assert.True(report.Events >= 3, $"events was {report.Events}");

            Assert.Null(box.Store.GetBoard("probe"));
            Assert.Empty(box.Store.ListBoards(true));
            Assert.Throws<BoardStore.Refusal>(() => box.Store.GetCard(card.Id));
        }

        [Fact]
        public void A_board_with_a_burn_in_flight_is_refused()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("probe", "Probe", "", "roger", "lan");
            BoardStore.Column todo = box.Store.CreateColumn(board.Id, "Todo", "roger", "lan");
            BoardStore.Column done = box.Store.CreateColumn(board.Id, "Done", "roger", "lan");

            BoardStore.Burn burn = box.Store.CreateBurn(board.Id, "chiefTechnicalOfficer",
                                                        new[] { todo.Id }, new[] { done.Id }, null, "roger", "lan");

            BoardStore.Refusal refusal = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.DeleteBoard("probe", "probe", "roger", "lan"));

            Assert.Equal(409, refusal.Status);
            Assert.Contains("burn " + burn.Id, refusal.Message);
            Assert.Contains("Stop it first", refusal.Message);
        }

        [Fact]
        public void Deleting_a_column_that_holds_cards_is_refused_not_emptied()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("probe", "Probe", "", "roger", "lan");
            BoardStore.Column todo = box.Store.CreateColumn(board.Id, "Todo", "roger", "lan");
            box.Store.CreateColumn(board.Id, "Done", "roger", "lan");
            box.Store.CreateCard(board.Id, todo.Id, "Still wanted", "", null, null, null, null, Roster, "roger", "lan");

            BoardStore.Refusal refusal = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.DeleteColumn(todo.Id, "Todo", "roger", "lan"));

            Assert.Equal(409, refusal.Status);
            Assert.Contains("still holds 1 card", refusal.Message);
            Assert.Contains("does not empty a column", refusal.Message);
        }

        [Fact]
        public void The_last_column_is_never_deleted()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("probe", "Probe", "", "roger", "lan");
            BoardStore.Column only = box.Store.CreateColumn(board.Id, "Todo", "roger", "lan");

            BoardStore.Refusal refusal = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.DeleteColumn(only.Id, "Todo", "roger", "lan"));

            Assert.Equal(409, refusal.Status);
            Assert.Contains("last column", refusal.Message);
        }

        [Fact]
        public void An_empty_column_deletes_by_name()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("probe", "Probe", "", "roger", "lan");
            BoardStore.Column todo = box.Store.CreateColumn(board.Id, "Todo", "roger", "lan");
            BoardStore.Column spare = box.Store.CreateColumn(board.Id, "Spare", "roger", "lan");

            BoardStore.DeleteReport report = box.Store.DeleteColumn(spare.Id, "spare", "roger", "lan");

            Assert.Equal("Spare", report.Name);
            Assert.Single(box.Store.ListColumns(board.Id));
            Assert.Equal(todo.Id, box.Store.ListColumns(board.Id)[0].Id);
        }

        [Fact]
        public void Deleting_a_card_takes_its_notes_links_attachments_and_files()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("probe", "Probe", "", "roger", "lan");
            BoardStore.Column todo = box.Store.CreateColumn(board.Id, "Todo", "roger", "lan");
            BoardStore.Card card = box.Store.CreateCard(board.Id, todo.Id, "Probe card", "", null, null, null, null,
                                                        Roster, "roger", "lan");

            box.Store.AddNote(card.Id, "a note", "roger", "lan");
            box.Store.AddLink(card.Id, "session", "thread-1", "roger", "lan");
            BoardStore.Attachment attachment = box.Store.AddAttachment(card.Id, "probe.txt",
                                                                       System.Text.Encoding.UTF8.GetBytes("hello"),
                                                                       "roger", "lan");
            Assert.True(File.Exists(Path.Combine(box.AttachmentRoot, attachment.StoredPath)));

            BoardStore.DeleteReport report = box.Store.DeleteCard(card.Id, "#" + card.Id, "roger", "lan");

            Assert.Equal(1, report.Cards);
            Assert.False(File.Exists(Path.Combine(box.AttachmentRoot, attachment.StoredPath)),
                         "the attachment file outlived its row");
            Assert.Equal(1, report.Attachments);
            Assert.Equal(1, report.Files);
            Assert.Throws<BoardStore.Refusal>(() => box.Store.GetCard(card.Id));
        }

        [Fact]
        public void Deleting_a_card_needs_its_own_name()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("probe", "Probe", "", "roger", "lan");
            BoardStore.Column todo = box.Store.CreateColumn(board.Id, "Todo", "roger", "lan");
            BoardStore.Card card = box.Store.CreateCard(board.Id, todo.Id, "Real work", "", null, null, null, null,
                                                        Roster, "roger", "lan");

            BoardStore.Refusal refusal = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.DeleteCard(card.Id, "true", "roger", "lan"));

            Assert.Equal(400, refusal.Status);
            Assert.NotNull(box.Store.GetCard(card.Id));
        }
    }
}
