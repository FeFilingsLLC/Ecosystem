using ES.Projects;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace ES.Projects.UnitTests
{
    /// <summary>
    /// The board's rules, held down where a caller cannot walk around them.
    ///
    /// These are the phase-2/3 rules from the plan of record: containment archives but never orphans;
    /// a stale write is refused rather than clobbering; an assignment is only ever a real agent; and a
    /// retried create does not become a second card.
    /// </summary>
    public sealed class BoardStoreTests
    {
        static readonly string[] Roster = { "software-1", "frontDesk" };

        [Fact]
        public void A_column_that_still_holds_cards_is_refused_and_the_cards_are_named()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");
            BoardStore.Column column = box.Store.CreateColumn(board.Id, "Doing", "roger", "lan");
            box.Store.CreateCard(board.Id, column.Id, "Ship the board", "", null, null, null, null, Roster, "roger", "lan");

            BoardStore.Refusal refusal = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.ArchiveColumn(column.Id, column.Version, "roger", "lan"));

            Assert.Equal(409, refusal.Status);
            Assert.Contains("Ship the board", refusal.Message);
            Assert.Contains("1 card", refusal.Message);
        }

        [Fact]
        public void A_board_archives_with_its_columns_and_cards_and_restore_brings_them_back()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");
            BoardStore.Column column = box.Store.CreateColumn(board.Id, "Doing", "roger", "lan");
            BoardStore.Card card = box.Store.CreateCard(board.Id, column.Id, "Ship the board", "",
                                                        null, null, null, null, Roster, "roger", "lan");

            BoardStore.Board archived = box.Store.ArchiveBoard(board.Id, board.Version, "roger", "lan");

            Assert.Equal(0, box.Store.ListColumns(board.Id).Count);
            Assert.Equal(0, box.Store.ListCards(board.Id).Count);

            box.Store.RestoreBoard(board.Id, archived.Version, "roger", "lan");

            Assert.Equal(1, box.Store.ListColumns(board.Id).Count);
            Assert.Equal(1, box.Store.ListCards(board.Id).Count);
            Assert.Null(box.Store.GetCard(card.Id).ArchivedAt);
        }

        [Fact]
        public void A_category_on_a_live_card_is_refused_and_the_cards_are_named()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");
            BoardStore.Column column = box.Store.CreateColumn(board.Id, "Doing", "roger", "lan");
            BoardStore.Category category = box.Store.CreateCategory(board.Id, "backend", "#aabbcc", "roger", "lan");

            box.Store.CreateCard(board.Id, column.Id, "Ship the board", "", null, null,
                                 new[] { category.Id }, null, Roster, "roger", "lan");

            BoardStore.Refusal refusal = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.ArchiveCategory(category.Id, category.Version, "roger", "lan"));

            Assert.Equal(409, refusal.Status);
            Assert.Contains("Ship the board", refusal.Message);
        }

        [Fact]
        public void A_write_that_states_a_stale_version_is_refused_and_says_both_versions()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");
            BoardStore.Column column = box.Store.CreateColumn(board.Id, "Doing", "roger", "lan");
            BoardStore.Card card = box.Store.CreateCard(board.Id, column.Id, "Ship the board", "",
                                                        null, null, null, null, Roster, "roger", "lan");

            box.Store.UpdateCard(card.Id, "Ship the board", "edited", null, null, null, false, 1, Roster, "roger", "lan");

            BoardStore.Refusal refusal = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.UpdateCard(card.Id, "Ship the board", "again", null, null, null, false, 1, Roster, "roger", "lan"));

            Assert.Equal(409, refusal.Status);
            Assert.Contains("version 2", refusal.Message);
            Assert.Contains("you sent 1", refusal.Message);
        }

        [Fact]
        public void An_update_without_a_version_is_refused_rather_than_guessing()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");

            BoardStore.Refusal refusal = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.UpdateBoard(board.Id, "Projects", "renamed", 0, "roger", "lan"));

            Assert.Equal(400, refusal.Status);
            Assert.Contains("If-Match", refusal.Message);
        }

        [Fact]
        public void A_retried_create_with_the_same_idempotency_key_makes_one_card()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");
            BoardStore.Column column = box.Store.CreateColumn(board.Id, "Doing", "roger", "lan");

            BoardStore.Card first = box.Store.CreateCard(board.Id, column.Id, "Ship the board", "",
                                                         null, null, null, "retry-1", Roster, "agent", "lan");
            BoardStore.Card second = box.Store.CreateCard(board.Id, column.Id, "Ship the board", "",
                                                          null, null, null, "retry-1", Roster, "agent", "lan");

            Assert.Equal(first.Id, second.Id);
            Assert.Single(box.Store.ListCards(board.Id));
        }

        [Fact]
        public void An_assignment_to_an_agent_the_engine_does_not_have_is_refused()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");
            BoardStore.Column column = box.Store.CreateColumn(board.Id, "Doing", "roger", "lan");

            BoardStore.Refusal refusal = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.CreateCard(board.Id, column.Id, "Ship the board", "", null, "ghost",
                                           null, null, Roster, "roger", "lan"));

            Assert.Equal(400, refusal.Status);
            Assert.Contains("ghost", refusal.Message);
        }

        [Fact]
        public void An_assignment_is_refused_when_the_roster_could_not_be_read()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");
            BoardStore.Column column = box.Store.CreateColumn(board.Id, "Doing", "roger", "lan");

            // null = the engine could not be asked. Refusing beats recording an assignment we could not
            // check — "unavailable" and "no such agent" are not the same answer, but neither is a yes.
            BoardStore.Refusal refusal = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.CreateCard(board.Id, column.Id, "Ship the board", "", null, "software-1",
                                           null, null, null, "roger", "lan"));

            Assert.Equal(409, refusal.Status);
            Assert.Contains("unavailable", refusal.Message);
        }

        [Fact]
        public void Moving_a_card_changes_its_column_and_bumps_its_version()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");
            BoardStore.Column doing = box.Store.CreateColumn(board.Id, "Doing", "roger", "lan");
            BoardStore.Column done = box.Store.CreateColumn(board.Id, "Done", "roger", "lan");
            BoardStore.Card card = box.Store.CreateCard(board.Id, doing.Id, "Ship the board", "",
                                                        null, null, null, null, Roster, "roger", "lan");

            BoardStore.Card moved = box.Store.MoveCard(card.Id, done.Id, 0, card.Version, "agent", "edge");

            Assert.Equal(done.Id, moved.ColumnId);
            Assert.Equal(2, moved.Version);

            // the audit says the write came from the public edge, which is the whole point of the marker
            BoardStore.Event move = box.Store.EventsOf(card.Id).Last(e => e.Action == "card.move");
            Assert.Equal("edge", move.ArrivedVia);
            Assert.Equal("agent", move.Actor);
        }

        [Fact]
        public void Two_boards_cannot_share_a_slug()
        {
            using Sandbox box = new Sandbox();

            box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");

            BoardStore.Refusal refusal = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.CreateBoard("projects", "Projects again", "", "roger", "lan"));

            Assert.Equal(409, refusal.Status);
            Assert.Contains("[projects]", refusal.Message);
        }
        [Fact]
        public void An_attached_image_is_stored_as_bytes_on_disk_with_a_reference_in_the_row()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");
            BoardStore.Column column = box.Store.CreateColumn(board.Id, "Doing", "roger", "lan");
            BoardStore.Card card = box.Store.CreateCard(board.Id, column.Id, "Ship the board", "",
                                                        null, null, null, null, Roster, "roger", "lan");

            byte[] png = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg==");

            BoardStore.Attachment attachment = box.Store.AddAttachment(card.Id, "screenshot.PNG", png, "agent", "lan");

            // The type comes from the bytes; the name's case is a claim and is not consulted.
            Assert.Equal("image/png", attachment.Mime);
            Assert.Equal(png.Length, attachment.Size);
            Assert.Equal(
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png)).ToLowerInvariant(),
                attachment.Sha256);

            // And the record is a POINTER: the bytes are at a path on disk, and reading them back matches.
            Assert.True(File.Exists(Path.Combine(box.AttachmentRoot, attachment.StoredPath)));
            Assert.Equal(png, box.Store.ReadAttachment(attachment.Id));
            Assert.Single(box.Store.AttachmentsOf(card.Id));
        }

        [Fact]
        public void A_file_over_the_cap_is_refused_and_says_the_size_and_the_cap()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");
            BoardStore.Column column = box.Store.CreateColumn(board.Id, "Doing", "roger", "lan");
            BoardStore.Card card = box.Store.CreateCard(board.Id, column.Id, "Ship the board", "",
                                                        null, null, null, null, Roster, "roger", "lan");

            byte[] tooBig = new byte[BoardStore.MaxAttachmentBytes + 1];

            BoardStore.Refusal refusal = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.AddAttachment(card.Id, "huge.png", tooBig, "agent", "lan"));

            Assert.Equal(400, refusal.Status);
            Assert.Contains("cap is", refusal.Message);
            Assert.Empty(box.Store.AttachmentsOf(card.Id));
        }

        [Fact]
        public void A_kind_the_board_does_not_take_is_refused_and_the_name_is_not_trusted()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");
            BoardStore.Column column = box.Store.CreateColumn(board.Id, "Doing", "roger", "lan");
            BoardStore.Card card = box.Store.CreateCard(board.Id, column.Id, "Ship the board", "",
                                                        null, null, null, null, Roster, "roger", "lan");

            byte[] zip = { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x00, 0x00, 0x08, 0x00 };

            BoardStore.Refusal refusal = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.AddAttachment(card.Id, "photo.png", zip, "agent", "lan"));

            Assert.Equal(400, refusal.Status);
            Assert.Contains("whatever [photo.png] says", refusal.Message);
            Assert.Empty(box.Store.AttachmentsOf(card.Id));
        }

        [Fact]
        public void Text_is_taken_and_a_binary_wearing_a_text_name_is_not()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");
            BoardStore.Column column = box.Store.CreateColumn(board.Id, "Doing", "roger", "lan");
            BoardStore.Card card = box.Store.CreateCard(board.Id, column.Id, "Ship the board", "",
                                                        null, null, null, null, Roster, "roger", "lan");

            byte[] text = System.Text.Encoding.UTF8.GetBytes("due 2026-12-01\nship it\n");
            Assert.Equal("text/plain", box.Store.AddAttachment(card.Id, "notes.txt", text, "agent", "lan").Mime);

            byte[] disguised = { 0x41, 0x00, 0x42 };

            BoardStore.Refusal refusal = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.AddAttachment(card.Id, "notes.txt", disguised, "agent", "lan"));

            Assert.Equal(400, refusal.Status);
        }

        [Fact]
        public void A_move_that_changes_nothing_is_refused_rather_than_reported_as_success()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");
            BoardStore.Column doing = box.Store.CreateColumn(board.Id, "Doing", "roger", "lan");
            BoardStore.Column done = box.Store.CreateColumn(board.Id, "Done", "roger", "lan");
            BoardStore.Card card = box.Store.CreateCard(board.Id, doing.Id, "Ship the board", "",
                                                        null, null, null, null, Roster, "roger", "lan");

            // Told exactly where it already is.
            BoardStore.Refusal same = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.MoveCard(card.Id, doing.Id, card.Position, card.Version, "roger", "lan"));

            Assert.Equal(409, same.Status);
            Assert.Contains("nothing to move", same.Message);

            // And a move with no position means the end of the column, so a card already last is a no-op too.
            BoardStore.Card only = box.Store.MoveCard(card.Id, done.Id, null, card.Version, "roger", "lan");

            BoardStore.Refusal last = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.MoveCard(only.Id, done.Id, null, only.Version, "roger", "lan"));

            Assert.Equal(409, last.Status);

            // The refusal must not have bumped the version: a no-op that invalidates everyone else's
            // held version is the thing being fixed.
            Assert.Equal(only.Version, box.Store.GetCard(card.Id).Version);

            // A real move still works, which is the point of refusing the other one.
            BoardStore.Card moved = box.Store.MoveCard(card.Id, doing.Id, null, only.Version, "roger", "lan");

            Assert.Equal(doing.Id, moved.ColumnId);
        }

        [Fact]
        public void Archive_and_restore_require_the_current_version_like_every_other_mutation()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");
            BoardStore.Board renamed = box.Store.UpdateBoard(board.Id, "Projects", "renamed",
                                                             board.Version, "roger", "lan");

            // Stale: the board moved on, so archiving on the old version is a conflict, not a silent win.
            BoardStore.Refusal stale = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.ArchiveBoard(board.Id, board.Version, "roger", "lan"));

            Assert.Equal(409, stale.Status);
            Assert.Null(box.Store.ListBoards(true).Single(b => b.Id == board.Id).ArchivedAt);

            // Missing: a mutation that does not say what it read is refused outright.
            BoardStore.Refusal missing = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.ArchiveBoard(board.Id, 0, "roger", "lan"));

            Assert.Equal(400, missing.Status);

            // Current: it works. Restoring something that is not archived is refused rather than a no-op.
            BoardStore.Board archived = box.Store.ArchiveBoard(board.Id, renamed.Version, "roger", "lan");
            Assert.NotNull(archived.ArchivedAt);

            BoardStore.Board back = box.Store.RestoreBoard(board.Id, archived.Version, "roger", "lan");
            Assert.Null(back.ArchivedAt);

            BoardStore.Refusal notArchived = Assert.Throws<BoardStore.Refusal>(
                () => box.Store.RestoreBoard(board.Id, back.Version, "roger", "lan"));

            Assert.Equal(409, notArchived.Status);
        }
    }

    /// <summary>A store on its own throwaway database and attachment directory, removed when the test ends.</summary>
    /// <summary>
    /// Holds down the burn stop race: the loop reads a burn row, runs a card for minutes, then used to
    /// save that whole row back — putting StopRequested = 0 and State = "running" over a stop that
    /// arrived meanwhile. The live symptom was a 200 from POST /burns/{id}/stop and the next GET
    /// reporting "running".
    /// </summary>
    public sealed class BurnStopTests
    {
        static readonly string[] Roster = { "software-1", "frontDesk" };

        [Fact]
        public void A_stop_that_lands_during_a_card_run_survives_the_progress_save()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("projects", "Projects", "", "roger", "lan");
            BoardStore.Column todo = box.Store.CreateColumn(board.Id, "Todo", "roger", "lan");
            BoardStore.Column done = box.Store.CreateColumn(board.Id, "Done", "roger", "lan");
            box.Store.CreateCard(board.Id, todo.Id, "Work it", "", null, null, null, null, Roster, "roger", "lan");

            BoardStore.Burn burn = box.Store.CreateBurn(board.Id, "software-1",
                new[] { todo.Id }, new[] { done.Id }, null, "roger", "lan");

            // The loop's copy, read before the stop and minutes old by the time it saves.
            BoardStore.Burn inFlight = box.Store.GetBurn(burn.Id);
            inFlight.CardsStarted++;
            inFlight.CurrentCardId = 1;

            box.Store.RequestStop(burn.Id, "roger", "lan");

            BoardStore.Burn saved = box.Store.SaveBurnProgress(inFlight);

            Assert.Equal(1, saved.StopRequested);
            Assert.Equal(BoardStore.BurnState.Stopping, saved.State);
            Assert.Equal(1, saved.CardsStarted);   // the loop's own progress is still recorded

            // The loop notices on its next tick and finishes the burn: that is what the page reads.
            BoardStore.Burn finishing = box.Store.GetBurn(burn.Id);
            finishing.State = BoardStore.BurnState.Stopped;
            finishing.LastReason = "stopped after 0 completed and 0 parked";

            BoardStore.Burn stopped = box.Store.SaveBurnProgress(finishing);

            Assert.Equal(BoardStore.BurnState.Stopped, stopped.State);
            Assert.Equal("stopped after 0 completed and 0 parked", stopped.LastReason);
        }

        [Fact]
        public void A_second_stop_finishes_a_burn_that_is_already_stopping()
        {
            // ⚠️ The reported bug, 2026-11-13: "when the orchestrator of a burn down fails, the burn ends up
            // in a bad state; I can't stop it — it says 'nothing to stop' — so it sits in stopping for ever".
            // Reaching `stopping` takes one press; getting OUT of it needed the burn loop, and when the loop
            // was not coming back for that row (the run it waited on failed and never returned) nothing could
            // move it. The button must always be able to end the burn.
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("stuck", "Stuck burn", "", "roger", "lan");
            BoardStore.Column todo = box.Store.CreateColumn(board.Id, "Todo", "roger", "lan");
            BoardStore.Column blocked = box.Store.CreateColumn(board.Id, "Blocked", "roger", "lan");
            box.Store.CreateCard(board.Id, todo.Id, "Work it", "", null, null, null, null, Roster, "roger", "lan");

            BoardStore.Burn burn = box.Store.CreateBurn(board.Id, "software-1",
                new[] { todo.Id }, Array.Empty<long>(), blocked.Id, "roger", "lan");

            // First press: the burn is now stopping, waiting on a loop that will never come back.
            BoardStore.Burn stopping = box.Store.RequestStop(burn.Id, "roger", "lan");
            Assert.Equal(BoardStore.BurnState.Stopping, stopping.State);
            Assert.Equal(1, stopping.StopRequested);

            // Second press: it ends here, with a reason a person can read and the time it ended.
            BoardStore.Burn finished = box.Store.RequestStop(burn.Id, "roger", "lan");

            Assert.Equal(BoardStore.BurnState.Stopped, finished.State);
            Assert.Equal(1, finished.StopRequested);
            Assert.NotNull(finished.EndedAt);
            Assert.Contains("second stop", finished.LastReason);
            Assert.Null(finished.CurrentCardId);

            // On disk, not just in the returned object.
            Assert.Equal(BoardStore.BurnState.Stopped, box.Store.GetBurn(burn.Id).State);

            // A terminal burn still refuses: the button is not a way to re-open work.
            Assert.Throws<BoardStore.Refusal>(() => { box.Store.RequestStop(burn.Id, "roger", "lan"); });
        }
    }

    sealed class Sandbox : IDisposable
    {
        readonly string _path;

        public BoardStore Store { get; }

        public string AttachmentRoot { get; }

        public Sandbox()
        {
            string stem = $"board-{Guid.NewGuid():N}";

            _path = Path.Combine(Path.GetTempPath(), stem + ".db");
            AttachmentRoot = Path.Combine(Path.GetTempPath(), stem + "-files");
            Store = new BoardStore(_path, AttachmentRoot);
        }

        public void Dispose()
        {
            Store.Dispose();

            foreach (string file in new[] { _path, _path + "-wal", _path + "-shm" })
            {
                try { File.Delete(file); } catch { }
            }

            try { Directory.Delete(AttachmentRoot, true); } catch { }
        }
    }
}
