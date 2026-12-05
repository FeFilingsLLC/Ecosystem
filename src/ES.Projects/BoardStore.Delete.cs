using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SQLite;

namespace ES.Projects
{
    /// <summary>
    /// Permanent removal — the one verb in this store that cannot be undone.
    ///
    /// ⚠️ EVERYTHING ELSE ARCHIVES. A board, a column, a card, a category, a link and an attachment all
    /// have an archived stamp and a restore, because the usual reason to remove something is that it is
    /// finished, not that it was never real. Delete exists for the second case only: a probe board, a
    /// scratch card, a column created by mistake. If the thing might be wanted again, archive it.
    ///
    /// Three rules keep it from being a footgun:
    ///  - `confirm` must NAME the thing (its slug, id or title). A mistyped URL or a stray call from a
    ///    model cannot wipe a board by accident; the caller has to have read what it is about to lose.
    ///  - a board with a burn in flight is refused, because a runner is holding that board in memory and
    ///    would write rows back into a board that no longer exists.
    ///  - a column that still holds cards is refused rather than emptying them: the cards are somebody's
    ///    work, and "move or delete them first" is a decision the owner gets to make consciously.
    /// </summary>
    public sealed partial class BoardStore
    {
        /// <summary>What a delete actually removed — printed rather than assumed.</summary>
        public sealed class DeleteReport
        {
            public string Kind { get; set; }
            public string Name { get; set; }
            public int Boards { get; set; }
            public int Columns { get; set; }
            public int Cards { get; set; }
            public int Events { get; set; }
            public int Links { get; set; }
            public int Attachments { get; set; }
            public int Files { get; set; }
            public List<string> Warnings { get; set; } = new List<string>();
        }

        /// <summary>
        /// Delete a board and everything inside it. Irreversible: there is no restore for a deleted row.
        /// </summary>
        public DeleteReport DeleteBoard(string slug, string confirm, string actor, string via) => Lock(() =>
        {
            Board board = _db.Table<Board>().FirstOrDefault(b => b.Slug == slug)
                           ?? throw Refusal.NotFound($"no board with slug [{slug}]");

            RequireConfirm(confirm, $"the board's slug ([{board.Slug}])", board.Slug);

            List<Burn> burns = _db.Table<Burn>().Where(b => b.BoardId == board.Id).ToList();

            Burn live = burns.FirstOrDefault(b => b.State == BurnState.Running || b.State == BurnState.Stopping);

            if (live != null)
            {
                throw Refusal.Conflict(
                    $"burn {live.Id} on board [{board.Slug}] is {live.State}. Stop it first "
                    + "(`POST /api/v1/burns/{id}/stop`) — a runner holding this board would write into it after "
                    + "the delete, and nothing would be left to write into.");
            }

            List<Card> cards = _db.Table<Card>().Where(c => c.BoardId == board.Id).ToList();
            List<Column> columns = _db.Table<Column>().Where(c => c.BoardId == board.Id).ToList();
            List<Category> categories = _db.Table<Category>().Where(c => c.BoardId == board.Id).ToList();

            DeleteReport report = new DeleteReport
            {
                Kind = "board", Name = board.Slug, Boards = 1,
                Columns = columns.Count, Cards = cards.Count
            };

            // Cards first: their events, links, categories and attachment ROWS are keyed by card id, and
            // once the cards are gone there is no way to find them again.
            foreach (Card card in cards)
            {
                RemoveCardRows(card.Id, report);

                // The card row itself, which RemoveCardRows deliberately does not touch: the card verbs
                // own their own row so a caller can see what was removed.
                _db.Delete(card);
            }

            foreach (Category category in categories)
                _db.Delete(category);

            foreach (Column column in columns)
                _db.Delete(column);

            foreach (Burn burn in burns)
                _db.Delete(burn);

            foreach (BoardAgent row in _db.Table<BoardAgent>().Where(a => a.BoardId == board.Id).ToList())
                _db.Delete(row);

            _db.Delete(board);

            // The event log goes last and is counted by board, so the delete itself is not in it: a log
            // that outlives nothing is clutter, but the actor and the time are worth keeping in the
            // service log rather than a table keyed to a board that no longer exists.
            // ⚠️ += not =: the card loop has already counted each card's events, and assigning here would
            // report only the board-level rows — the count would quietly under-report what went.
            report.Events += _db.Execute("delete from BoardEvent where BoardId = ?", board.Id);

            // The event log rows are gone with the board, so the record of the delete is the service log:
            // systemd keeps stdout, and the owner can still see who removed what and when.
            Console.WriteLine(
                $"[board] {actor} deleted board [{board.Slug}] via {via}: {report.Columns} column(s), "
                + $"{report.Cards} card(s), {report.Events} event(s), {report.Attachments} attachment row(s)");

            return report;
        });

        /// <summary>
        /// Delete a column. Refused while it holds cards, and never the board's last live column.
        /// </summary>
        public DeleteReport DeleteColumn(long id, string confirm, string actor, string via) => Lock(() =>
        {
            Column column = _db.Find<Column>(id) ?? throw Refusal.NotFound($"no column with id {id}");

            RequireConfirm(confirm, $"the column's name or id ([{column.Name}] or [{column.Id}])",
                           column.Name, column.Id.ToString());

            int holding = _db.Table<Card>().Where(c => c.ColumnId == id && c.ArchivedAt == null).ToList().Count;

            if (holding > 0)
            {
                throw Refusal.Conflict(
                    $"column [{column.Name}] still holds {holding} card(s). Move them to another column, or "
                    + "delete them one at a time, before deleting the column — this verb does not empty a "
                    + "column on its behalf.");
            }

            int others = _db.Table<Column>()
                            .Where(c => c.BoardId == column.BoardId && c.ArchivedAt == null && c.Id != column.Id)
                            .ToList().Count;

            if (others == 0)
                throw Refusal.Conflict($"column [{column.Name}] is the board's last column; a board with no columns is not a board");

            // Archived cards still sit in this column by id; they are archived, so they stay readable in
            // the archive and simply stop resolving a column name.
            DeleteReport report = new DeleteReport { Kind = "column", Name = column.Name, Columns = 1 };

            _db.Delete(column);

            Append(column.BoardId, null, actor, "column.delete", Json(column), "null", via);

            return report;
        });

        /// <summary>
        /// Delete a card permanently — with its events, links, categories and attachments. Archive is the
        /// reversible verb; this is for a card that was never real.
        /// </summary>
        public DeleteReport DeleteCard(long id, string confirm, string actor, string via) => Lock(() =>
        {
            Card card = _db.Find<Card>(id) ?? throw Refusal.NotFound($"no card with id {id}");

            RequireConfirm(confirm, $"the card's id or title ([{card.Id}] or [{card.Title}])",
                           card.Title, card.Id.ToString());

            DeleteReport report = new DeleteReport { Kind = "card", Name = "#" + card.Id + " " + card.Title, Cards = 1 };

            RemoveCardRows(card.Id, report);

            _db.Delete(card);

            Append(card.BoardId, null, actor, "card.delete", Json(card), "null", via);

            return report;
        });

        /// <summary>
        /// The rows that hang off one card. Shared by both delete verbs so the two cannot drift apart —
        /// a card deleted through the board would otherwise keep its attachments alive on disk.
        /// </summary>
        void RemoveCardRows(long cardId, DeleteReport report)
        {
            report.Links += _db.Execute("delete from Link where CardId = ?", cardId);
            report.Events += _db.Execute("delete from BoardEvent where CardId = ?", cardId);
            _db.Execute("delete from CardCategory where CardId = ?", cardId);

            foreach (Attachment attachment in _db.Table<Attachment>().Where(a => a.CardId == cardId).ToList())
            {
                report.Attachments++;

                if (!string.IsNullOrWhiteSpace(attachment.StoredPath))
                {
                    // ⚠️ StoredPath is RELATIVE to the attachment root (see AddAttachment). Joining it is
                    // the difference between deleting the file and quietly leaving it on disk: a bare
                    // File.Exists on the relative name looks at the process's working directory, finds
                    // nothing, and skips the delete without a word.
                    string absolute = Path.Combine(_attachmentRoot, attachment.StoredPath);

                    try
                    {
                        if (File.Exists(absolute))
                        {
                            File.Delete(absolute);
                            report.Files++;
                        }
                        else
                        {
                            report.Warnings.Add($"attachment [{attachment.Filename}] was already missing from disk");
                        }
                    }
                    catch (Exception exception)
                    {
                        // A file that cannot be removed is worth saying out loud, never worth failing the
                        // delete for: the row is gone either way, and the caller needs to know the disk
                        // still holds bytes.
                        report.Warnings.Add($"could not remove {attachment.Filename}: {exception.Message}");
                    }
                }

                _db.Delete(attachment);
            }
        }

        /// <summary>
        /// The confirmation token. ⚠️ It is the name, not a flag: `?confirm=1` or a bare `DELETE` from a
        /// script that guessed a URL must not be enough to lose a board.
        /// </summary>
        static void RequireConfirm(string confirm, string what, params string[] names)
        {
            string given = (confirm ?? string.Empty).Trim().TrimStart('#');

            if (given.Length == 0)
                throw Refusal.Bad($"this deletes permanently and cannot be undone — pass confirm= with {what}");

            foreach (string name in names)
            {
                if (name != null && string.Equals(given, name.Trim(), StringComparison.OrdinalIgnoreCase))
                    return;
            }

            throw Refusal.Bad($"confirm [{confirm}] does not match {what} — nothing was deleted");
        }
    }
}
