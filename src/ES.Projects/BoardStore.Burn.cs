using SQLite;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ES.Projects
{
    /// <summary>
    /// Burn-down: the record of one attempt to empty a board, and the only place its state is written.
    ///
    /// ⚠️ The burn is BOARD state, not engine state. It lives here, beside the cards, because the
    /// question "which card is being worked and which are left" is a question about the chart — and
    /// because a burn that lived in the engine could not survive the board service restarting, which
    /// is the one thing it must survive honestly (see BurnRunner's interrupted-on-restart rule).
    ///
    /// ⚠️ ONE RUNNING BURN PER BOARD. Two loops over the same chart dispatch the same card twice,
    /// and the second agent finds the work half-done and no note explaining why. Refused in code, in
    /// CreateBurn, not in the UI.
    /// </summary>
    public sealed partial class BoardStore
    {
        public static class BurnState
        {
            public const string Running = "running";
            public const string Stopping = "stopping";
            public const string Stopped = "stopped";
            public const string Completed = "completed";
            public const string Interrupted = "interrupted";
            public const string Paused = "paused";
        }

        [Table("Burn")]
        public sealed class Burn
        {
            [PrimaryKey, AutoIncrement] public long Id { get; set; }
            [Indexed] public long BoardId { get; set; }

            public string OrchestratorAgentId { get; set; }

            /// <summary>
            /// The engine the orchestrator (and the default assignee for cards with no agent of their own)
            /// lives on. Null means the engine the service was started with.
            /// </summary>
            public string EngineId { get; set; }

            /// <summary>CSV of the column ids chosen as "pending" when the burn was started.</summary>
            public string PendingColumnIds { get; set; }

            /// <summary>CSV of the column ids that count as finished.</summary>
            public string DoneColumnIds { get; set; }

            /// <summary>Where a card is parked when its run fails. Null leaves it where it lies.</summary>
            public long? BlockedColumnId { get; set; }

            public string State { get; set; }
            public string StartedAt { get; set; }
            public string EndedAt { get; set; }

            public int CardsStarted { get; set; }
            public int CardsCompleted { get; set; }
            public int CardsFailed { get; set; }

            public long? CurrentCardId { get; set; }
            public string CurrentThreadId { get; set; }

            /// <summary>Why the burn is not running, in a sentence a person can read. Null while running.</summary>
            public string LastReason { get; set; }

            /// <summary>Set by the stop button; the loop finishes the card in flight and then exits.</summary>
            public int StopRequested { get; set; }
        }

        public static List<long> IdsOf(string csv) =>
            string.IsNullOrWhiteSpace(csv)
                ? new List<long>()
                : csv.Split(',', StringSplitOptions.RemoveEmptyEntries)
                     .Select(part => long.TryParse(part.Trim(), out long value) ? value : 0)
                     .Where(value => value > 0)
                     .ToList();

        public static string CsvOf(IEnumerable<long> ids) =>
            string.Join(",", ids.Distinct().OrderBy(id => id));

        public Burn CreateBurn(long boardId, string orchestratorAgentId,
                               IEnumerable<long> pendingColumnIds, IEnumerable<long> doneColumnIds,
                               long? blockedColumnId, string actor, string via) =>
            CreateBurn(boardId, orchestratorAgentId, null, pendingColumnIds, doneColumnIds, blockedColumnId, actor, via);

        public Burn CreateBurn(long boardId, string orchestratorAgentId, string engineId,
                               IEnumerable<long> pendingColumnIds, IEnumerable<long> doneColumnIds,
                               long? blockedColumnId, string actor, string via) => Lock(() =>
        {
            Burn existing = _db.Table<Burn>()
                               .Where(b => b.BoardId == boardId
                                           && (b.State == BurnState.Running
                                               || b.State == BurnState.Stopping
                                               || b.State == BurnState.Paused))
                               .FirstOrDefault();

            if (existing != null)
            {
                // ⚠️ Name the STATE and the way out. "a burn is in progress" is a lie when the burn is
                // PAUSED — nothing is happening, and the owner is left pressing the button and reading
                // a sentence that tells them nothing about what is in the way.
                string what = existing.State == BurnState.Paused
                    ? $"burn {existing.Id} is PAUSED and waiting for a decision: {existing.LastReason}. "
                      + "Press Stop to clear it, then start a new burn."
                    : $"burn {existing.Id} is {existing.State.ToUpperInvariant()}"
                      + (string.IsNullOrWhiteSpace(existing.LastReason) ? "." : $": {existing.LastReason}. ")
                      + "Stop it before starting another.";

                throw Refusal.Bad($"this board cannot burn down again yet — {what}");
            }

            List<long> pending = pendingColumnIds?.ToList() ?? new List<long>();

            if (pending.Count == 0)
                throw Refusal.Bad("a burn needs at least one pending column");

            // Every column named must belong to THIS board: a burn told to watch another board's
            // column would sit there finding nothing and report a completed chart that never emptied.
            foreach (long columnId in pending.Concat(doneColumnIds ?? Enumerable.Empty<long>()))
            {
                Column column = _db.Find<Column>(columnId)
                                ?? throw Refusal.Bad($"column [{columnId}] does not exist");

                if (column.BoardId != boardId)
                    throw Refusal.Bad($"column [{column.Name}] is not on this board");
            }

            Burn burn = new Burn
            {
                BoardId = boardId,
                OrchestratorAgentId = orchestratorAgentId,
                EngineId = string.IsNullOrWhiteSpace(engineId) ? null : engineId.Trim().ToLowerInvariant(),
                PendingColumnIds = CsvOf(pending),
                DoneColumnIds = CsvOf(doneColumnIds ?? Enumerable.Empty<long>()),
                BlockedColumnId = blockedColumnId,
                State = BurnState.Running,
                StartedAt = Now(),
                StopRequested = 0,
            };

            _db.Insert(burn);

            return burn;
        });

        public Burn GetBurn(long id) => Lock(() => _db.Find<Burn>(id));

        public Burn ActiveBurn(long boardId) => Lock(() =>
            _db.Table<Burn>()
               .Where(b => b.BoardId == boardId
                           && (b.State == BurnState.Running
                               || b.State == BurnState.Stopping
                               || b.State == BurnState.Paused))
               .OrderByDescending(b => b.Id)
               .FirstOrDefault());

        /// <summary>
        /// The most recent burn on a board, whatever its state.
        ///
        /// The status endpoint uses this rather than ActiveBurn: a burn that has just COMPLETED is no
        /// longer active, and an endpoint that answered "no burn" at the moment of finishing left the
        /// page with nothing to show and no completion to report. The last outcome is what a person
        /// looks for after the chart empties.
        /// </summary>
        public Burn LatestBurn(long boardId) => Lock(() =>
            _db.Table<Burn>()
               .Where(b => b.BoardId == boardId)
               .OrderByDescending(b => b.Id)
               .FirstOrDefault());

        /// <summary>Every burn the loop should be working right now, oldest first.</summary>
        public List<Burn> BurnsToWork() => Lock(() =>
            _db.Table<Burn>()
               .Where(b => b.State == BurnState.Running || b.State == BurnState.Stopping)
               .ToList()
               .OrderBy(b => b.Id)
               .ToList());

        /// <summary>Burns left running by a process that is no longer the one running them.</summary>
        public List<Burn> BurnsLeftRunning() => Lock(() =>
            _db.Table<Burn>()
               .Where(b => b.State == BurnState.Running || b.State == BurnState.Stopping)
               .ToList());

        public Burn SaveBurn(Burn burn) => Lock(() =>
        {
            _db.Update(burn);

            return burn;
        });

        /// <summary>
        /// Write the loop's progress back WITHOUT clobbering a decision that arrived while a card was
        /// in flight.
        ///
        /// ⚠️ WHY THIS EXISTS. The runner holds a burn row in memory for the whole of a card's run —
        /// minutes, and up to the plan ceiling before that — and used to save that whole row
        /// afterwards. A stop pressed inside that window wrote StopRequested = 1 and State =
        /// "stopping"; the save then put the stale values back and the stop was gone. Observed live:
        /// POST /burns/{id}/stop answered 200, the page showed "stopping", and the next GET reported
        /// "running", stopRequested 0.
        ///
        /// The merge is deliberately narrow: the counters and the in-flight card belong to the loop,
        /// while the stop flag and the "stopping" state belong to the operator and outrank a stale
        /// "running" — until the loop writes a terminal state of its own, which is how a stopped burn
        /// finally reads "stopped".
        /// </summary>
        public Burn SaveBurnProgress(Burn progress) => Lock(() =>
        {
            Burn current = _db.Find<Burn>(progress.Id);

            if (current == null)
                return null;

            current.CardsStarted = progress.CardsStarted;
            current.CardsCompleted = progress.CardsCompleted;
            current.CardsFailed = progress.CardsFailed;
            current.CurrentCardId = progress.CurrentCardId;
            current.CurrentThreadId = progress.CurrentThreadId;

            // A stop that landed during the run survives this write.
            if (progress.StopRequested != 0 || current.StopRequested == 0)
                current.StopRequested = progress.StopRequested;

            bool operatorStopped = current.StopRequested != 0 && progress.StopRequested == 0;

            if (!operatorStopped || IsTerminal(progress.State))
            {
                current.State = progress.State;
                current.LastReason = progress.LastReason;
                current.EndedAt = progress.EndedAt;
            }

            _db.Update(current);

            return current;
        });

        static bool IsTerminal(string state) =>
            state == BurnState.Stopped || state == BurnState.Completed
            || state == BurnState.Paused || state == BurnState.Interrupted;

        public Burn RequestStop(long id, string actor, string via) => Lock(() =>
        {
            Burn burn = _db.Find<Burn>(id) ?? throw Refusal.NotFound($"no burn with id {id}");

            // ⚠️ ALREADY STOPPING IS NOT "NOTHING TO STOP". A burn reaches `stopping` the moment somebody
            // presses stop, and only the burn loop can move it on from there. When the loop is not coming
            // back for it — the run it was waiting on failed and the wait never returned, the service
            // restarted, the burn was abandoned — the row sat in `stopping` for ever while every press of
            // the button answered "there is nothing to stop". The promise the button makes is "this burn
            // ends", so a second press on a burn that is already stopping finishes it here.
            if (burn.State == BurnState.Stopping)
            {
                burn.StopRequested = 1;
                burn.State = BurnState.Stopped;
                burn.EndedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
                burn.CurrentCardId = null;
                burn.CurrentThreadId = null;
                burn.LastReason = $"stopped on a second stop request after {burn.CardsCompleted} completed "
                                  + $"and {burn.CardsFailed} parked; no run was driving it";

                _db.Update(burn);

                return burn;
            }

            if (burn.State != BurnState.Running && burn.State != BurnState.Paused)
                throw Refusal.Bad($"burn {id} is {burn.State}; there is nothing to stop");

            // The card in flight is not killed: stopping means "start no more", and the loop honours
            // it after the current run settles. A live agent stopped mid-thought leaves exactly the
            // half-finished work the estate spends its time cleaning up.
            burn.StopRequested = 1;
            burn.State = BurnState.Stopping;
            burn.LastReason = "stop requested; the card in flight will finish";

            _db.Update(burn);

            return burn;
        });

        /// <summary>
        /// The cards a burn still has to work: in its pending columns, not archived, in board order.
        ///
        /// Order is `Position, then Id` — which is the whole point of the orchestrator's plan turn:
        /// it reorders by moving cards, so the order a person sees on the board IS the order the burn
        /// works. Nothing parses the agent's prose to find out what it decided.
        /// </summary>
        public List<Card> PendingCards(Burn burn) => Lock(() =>
        {
            List<long> columns = IdsOf(burn.PendingColumnIds);

            return _db.Table<Card>()
                      .Where(c => c.BoardId == burn.BoardId && c.ArchivedAt == null)
                      .ToList()
                      .Where(c => columns.Contains(c.ColumnId))
                      .OrderBy(c => c.Position)
                      .ThenBy(c => c.Id)
                      .ToList();
        });

        public bool IsCardDone(Burn burn, long cardId) => Lock(() =>
        {
            Card card = _db.Find<Card>(cardId);

            if (card == null)
                return false;

            return IdsOf(burn.DoneColumnIds).Contains(card.ColumnId);
        });
    }
}
