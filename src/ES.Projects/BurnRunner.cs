using Microsoft.Extensions.Hosting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ES.Projects
{
    /// <summary>
    /// The loop that empties a board.
    ///
    /// ⚠️ ONE CARD IN FLIGHT PER BOARD, AND BOARDS DO NOT WAIT FOR EACH OTHER. The whole value of a
    /// burn-down is that a person can look at a chart and know what is happening on it, so two cards on
    /// the SAME board never move at once — "which agent is on this" would become unanswerable and a
    /// failure impossible to attribute. But two BOARDS are independent queues: burn A's card takes
    /// minutes and burn B has no reason to sit behind it. This loop used to await each burn's card
    /// before looking at the next burn, so a second board waited for the first board's whole run and
    /// the estate worked one session at a time whatever was asked of it.
    ///
    /// ⚠️ THE BOARD OWNS THE LOOP, not an agent. A single hours-long orchestrator run that dispatches
    /// children dies with the process that opened it and has no memory across a restart; a loop here
    /// restarts with the service, and the record of what it was doing is a row in the same database
    /// as the cards it is working.
    ///
    /// ⚠️ A RESTART IS NOT A RESUME. Burns left in `running` by a previous process are marked
    /// `interrupted`, never picked up again: resuming means a new process, with no memory of the card
    /// that was in flight, silently launching the same card a second time.
    /// </summary>
    public sealed class BurnRunner : BackgroundService
    {
        readonly BoardStore _store;
        readonly IAgentLauncher _launcher;
        readonly IAgentRoster _roster;
        readonly TierDirectory _tiers;

        /// <summary>
        /// How many BOARDS may be worked at once. The engine has its own global ceiling
        /// (MAXCONCURRENTOPERATIONS, 8 by default) and each burn still runs one card at a time, so this
        /// exists only to stop a flock of boards from stampeding an engine that is already busy.
        /// </summary>
        static int MaxConcurrentBurns()
        {
            string configured = Environment.GetEnvironmentVariable("BOARD_BURN_CONCURRENCY");

            return int.TryParse(configured, out int value) && value > 0 ? value : 4;
        }

        /// <summary>How long a burn waits for its own planning turn before falling back to board order.</summary>
        static readonly TimeSpan PlanCeiling = TimeSpan.FromMinutes(20);

        /// <summary>
        /// The longest a single card's run may stay unsettled before the burn gives up on it.
        ///
        /// ⚠️ `handle.Completion` had NO ceiling. An orchestrator run that failed without ever completing —
        /// the engine thread gone, the RPC dropped — left this loop awaiting a task that would never finish,
        /// so the burn stayed exactly where it was (`stopping`, if somebody had pressed stop) and every other
        /// board's burn waited behind it. A card legitimately takes minutes; two hours is far past any
        /// honest run, and the card is parked rather than killed, so the work is not lost.
        /// </summary>
        static readonly TimeSpan RunCeiling = TimeSpan.FromHours(2);

        static readonly TimeSpan Idle = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Failures in a row with no card reaching a done column before the burn pauses itself.
        ///
        /// ⚠️ THIS IS NOT A CAP. The owner asked for no ceiling on cards or hours and that is
        /// honoured — a burn that is making progress can run for days. This catches the one failure a
        /// stop button cannot: an orchestrator that keeps splitting cards, so the board GROWS while
        /// nothing finishes. Three in a row with no completion is a loop, not bad luck.
        /// </summary>
        const int NoProgressLimit = 3;

        // ⚠️ Guarded, because more than one burn now works at a time: a Dictionary is not safe for
        // concurrent writes even under different keys, and the corruption is silent until it is not.
        readonly Dictionary<long, int> _stalled = new Dictionary<long, int>();
        readonly HashSet<long> _planned = new HashSet<long>();
        readonly object _bookkeeping = new object();

        /// <summary>True the first time this burn is seen in a process — the plan turn runs once.</summary>
        bool ClaimPlan(long burnId)
        {
            lock (_bookkeeping) return _planned.Add(burnId);
        }

        void Forget(long burnId)
        {
            lock (_bookkeeping)
            {
                _planned.Remove(burnId);
                _stalled.Remove(burnId);
            }
        }

        public BurnRunner(BoardStore store, IAgentLauncher launcher, IAgentRoster roster, TierDirectory tiers)
        {
            _store = store;
            _launcher = launcher;
            _roster = roster;
            _tiers = tiers;
        }

        /// <summary>Burns this loop is inside `WorkAsync` for, right now.</summary>
        readonly HashSet<long> _inFlight = new();

        bool IsInFlight(long id)
        {
            lock (_inFlight) return _inFlight.Contains(id);
        }

        int InFlight()
        {
            lock (_inFlight) return _inFlight.Count;
        }

        void MarkInFlight(long id, bool inFlight)
        {
            lock (_inFlight)
            {
                if (inFlight) _inFlight.Add(id);
                else _inFlight.Remove(id);
            }
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            InterruptLeftovers();

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    foreach (BoardStore.Burn burn in _store.BurnsToWork())
                    {
                        if (stoppingToken.IsCancellationRequested)
                            break;

                        // ⚠️ A burn that is STOPPING and that this loop is not driving has nobody left to
                        // finish it: the wait it depended on failed and never returned, or the process that
                        // started it is gone. Left alone it sits in `stopping` for ever — and the stop
                        // button, which only knew how to stop a running burn, answered "there is nothing to
                        // stop" every time it was pressed. Close it here, once, on the next tick.
                        if (burn.State == BoardStore.BurnState.Stopping && !IsInFlight(burn.Id))
                        {
                            Finish(burn, BoardStore.BurnState.Stopped,
                                   $"stopped after {burn.CardsCompleted} completed and {burn.CardsFailed} parked; "
                                   + "nothing was driving it any more");

                            continue;
                        }

                        // One hung run used to stall every other board's burn, because the loop was one
                        // thread and nothing tracked what it was already working on.
                        if (IsInFlight(burn.Id))
                            continue;

                        // ⚠️ The cap is about the ENGINE, not about correctness: each burn already runs
                        // exactly one card. Stopping here rather than starting and then queueing means a
                        // burn that has not begun shows no state it is not in.
                        if (InFlight() >= MaxConcurrentBurns())
                            break;

                        Start(burn, stoppingToken);
                    }
                }
                catch (Exception exc)
                {
                    Console.WriteLine($"burn: loop error — {exc.Message}");
                }

                try
                {
                    await Task.Delay(Idle, stoppingToken).ConfigureAwait(false);
                }
                catch (TaskCanceledException)
                {
                    break;
                }
            }
        }

        /// <summary>
        /// Work one burn on its own task, so the other boards keep moving while this burn's card runs.
        ///
        /// ⚠️ Fire-and-forget is deliberate, and bounded: the task is tracked by burn id (so the next tick
        /// cannot start the same burn twice), its exceptions are caught HERE rather than lost with the
        /// task, and a burn that dies on an error is closed as `interrupted` with the reason — a burn left
        /// `running` with nothing driving it is the state that used to wedge the whole service.
        /// </summary>
        void Start(BoardStore.Burn burn, CancellationToken token)
        {
            MarkInFlight(burn.Id, true);

            _ = Task.Run(async () =>
            {
                try
                {
                    await WorkAsync(burn, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The service is stopping. InterruptLeftovers marks the burn on the way back up.
                }
                catch (Exception exc)
                {
                    // The loop must outlive one bad burn: a store refusal on one board must not stop
                    // every other board's queue — and the burn that failed must not be left
                    // `running` with nothing running it.
                    Console.WriteLine($"burn {burn.Id}: loop error — {exc.Message}");

                    try
                    {
                        BoardStore.Burn fresh = _store.GetBurn(burn.Id);

                        if (fresh != null
                            && (fresh.State == BoardStore.BurnState.Running
                                || fresh.State == BoardStore.BurnState.Stopping))
                        {
                            Finish(fresh, BoardStore.BurnState.Interrupted,
                                   "the burn stopped on an error: " + exc.Message);
                        }
                    }
                    catch (Exception nested)
                    {
                        Console.WriteLine($"burn {burn.Id}: could not record the failure ({nested.Message})");
                    }
                }
                finally
                {
                    MarkInFlight(burn.Id, false);
                }
            }, CancellationToken.None);
        }

        void InterruptLeftovers()
        {
            foreach (BoardStore.Burn burn in _store.BurnsLeftRunning())
            {
                burn.State = BoardStore.BurnState.Interrupted;
                burn.EndedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
                burn.LastReason = "the board service restarted while this burn was in flight; start it again to continue";

                _store.SaveBurn(burn);

                NoteCurrentCard(burn, $"burn {burn.Id} was interrupted: the board service restarted. "
                                      + "Nothing was lost; start the burn again to continue.");
            }
        }

        async Task WorkAsync(BoardStore.Burn burn, CancellationToken token)
        {
            // Re-read: the stop button and a human's edits both land between ticks.
            burn = _store.GetBurn(burn.Id);

            if (burn == null)
                return;

            if (burn.StopRequested != 0)
            {
                Finish(burn, BoardStore.BurnState.Stopped,
                       $"stopped after {burn.CardsCompleted} completed and {burn.CardsFailed} parked");

                return;
            }

            List<BoardStore.Card> pending = _store.PendingCards(burn);

            if (pending.Count == 0)
            {
                FinishEmptied(burn);

                return;
            }

            BoardStore.Board board = _store.RequireBoard(burn.BoardId);

            if (ClaimPlan(burn.Id))
            {
                await PlanAsync(burn, board, pending, token).ConfigureAwait(false);

                pending = _store.PendingCards(burn);
            }

            if (pending.Count == 0)
            {
                FinishEmptied(burn);

                return;
            }

            // ⚠️ The plan turn can run for PlanCeiling (20 min). A stop that arrived during it must be
            // honoured HERE, at the last moment it can be: "start no more" is the promise the button
            // makes, and the check at the top of this method is older than the plan.
            burn = _store.GetBurn(burn.Id) ?? burn;

            if (burn.StopRequested != 0)
            {
                Finish(burn, BoardStore.BurnState.Stopped,
                       $"stopped after {burn.CardsCompleted} completed and {burn.CardsFailed} parked");

                return;
            }

            BoardStore.Card card = pending[0];

            string agent = string.IsNullOrWhiteSpace(card.AssignedAgentId)
                ? burn.OrchestratorAgentId
                : card.AssignedAgentId;

            // The card's own engine wins; a card with none inherits the burn's, and a burn with none is
            // the engine this service started with. Resolved once, and used for both the label and the run
            // so a card mid-burn cannot be labelled with one engine and worked by another.
            string engineId = string.IsNullOrWhiteSpace(card.EngineId) ? burn.EngineId : card.EngineId;

            // ⚠️ A TIER DECIDES WHO DOES THE CARD, and a conflict PARKS it rather than launching something the
            // owner said that class of work must not go to. An unlabelled card is untouched: its assignee,
            // else the orchestrator — exactly what every existing board expects.
            if (!string.IsNullOrWhiteSpace(card.Tier))
            {
                IReadOnlyCollection<string> rosterForTier;

                try
                {
                    rosterForTier = await _roster.IdsAsync(engineId).ConfigureAwait(false);
                }
                catch (Exception exc)
                {
                    Settle(burn, card, false,
                           $"the [{card.Tier}] tier cannot be resolved: engine [{engineId}] could not be asked "
                           + $"for its roster ({exc.Message})");

                    return;
                }

                string chosen = TierRouter.Choose(card.Tier, card.AssignedAgentId,
                                                  _tiers.AgentsFor(card.Tier, engineId), _store.LiveCardsByAgent(),
                                                  rosterForTier, out string refusal);

                if (chosen == null)
                {
                    Settle(burn, card, false, refusal);

                    return;
                }

                if (!string.Equals(chosen, card.AssignedAgentId, StringComparison.OrdinalIgnoreCase))
                {
                    agent = chosen;

                    await AssignAsync(card, burn, agent, engineId).ConfigureAwait(false);
                }
                else
                {
                    agent = chosen;
                }
            }

            if (string.IsNullOrWhiteSpace(card.AssignedAgentId) && string.IsNullOrWhiteSpace(card.Tier))
                await AssignAsync(card, burn, agent, engineId).ConfigureAwait(false);

            burn.CurrentCardId = card.Id;
            burn.CardsStarted++;

            // Merge, not overwrite: a stop may have arrived since this row was read.
            burn = _store.SaveBurnProgress(burn) ?? burn;

            LaunchHandle handle;

            // ⚠️ The prompt names the board's OWN columns: where this card sits now (a split goes back
            // there) and the column the owner ticked as Done on this burn (where the card goes when the
            // work is finished). It used to recite "Pending Review" and "Backlog" at every board.
            List<BoardStore.Column> columns = _store.ListColumns(burn.BoardId);

            LaunchPrompt.CardContext context = new LaunchPrompt.CardContext(
                ColumnName(columns, card.ColumnId) ?? "its column",
                BurnPrompt.DoneColumn(burn, columns));

            try
            {
                handle = await _launcher
                    .StartAsync(engineId, agent, LaunchPrompt.Build(board.Slug, card.Id, "work", agent, context),
                                new[] { "board", board.Slug, "card-" + card.Id, "work", "burn-" + burn.Id })
                    .ConfigureAwait(false);
            }
            catch (Exception exc)
            {
                Settle(burn, card, false, "the engine could not start the run: " + exc.Message);

                return;
            }

            burn.CurrentThreadId = handle.ThreadId;

            burn = _store.SaveBurnProgress(burn) ?? burn;

            _store.AddNote(card.Id, $"Burn {burn.Id}: launched {agent} — engine thread {handle.ThreadId}.",
                           "burn-" + burn.Id, "lan");

            LaunchOutcome outcome;

            // ⚠️ Bounded. Without a ceiling a failed orchestrator run that never completes holds this loop
            // for ever — the burn stays in whatever state it was, a stop pressed meanwhile can never be
            // honoured, and (before the in-flight guard) every other board's burn waited behind it.
            Task settled = await Task.WhenAny(handle.Completion, Task.Delay(RunCeiling, token)).ConfigureAwait(false);

            if (settled != handle.Completion)
            {
                Settle(burn, card, false,
                       $"the run did not settle within {RunCeiling.TotalHours:0} h (engine thread {handle.ThreadId}) — "
                       + "the card is parked, nothing was killed");

                return;
            }

            try
            {
                outcome = await handle.Completion.ConfigureAwait(false);
            }
            catch (Exception exc)
            {
                Settle(burn, card, false, "the run ended abnormally: " + exc.Message);

                return;
            }

            BoardStore.Card after = _store.GetCard(card.Id);

            bool done = after != null && _store.IsCardDone(burn, card.Id);

            string message = outcome == null
                ? ""
                : (string.IsNullOrWhiteSpace(outcome.State) ? "" : outcome.State)
                  + (string.IsNullOrWhiteSpace(outcome.Message) ? "" : " — " + outcome.Message);

            if (done)
            {
                _store.AddNote(card.Id, $"Burn {burn.Id}: done. {message}".Trim(), "burn-" + burn.Id, "lan");

                Settle(burn, card, true, message);

                return;
            }

            _store.AddNote(card.Id,
                           $"Burn {burn.Id}: the run ended but the card is not in a done column. {message}".Trim(),
                           "burn-" + burn.Id, "lan");

            Settle(burn, card, false, message);
        }

        /// <summary>
        /// The pending column is empty: either the burn did its job, or it parked everything and left.
        ///
        /// ⚠️ THOSE ARE NOT THE SAME SENTENCE. A burn that parked all of its cards used to report
        /// "burned down: 0 completed, 2 parked" — the numbers were honest and the verb was a lie, and
        /// a person reading the board after it finished would believe work had been done. Emptying a
        /// board by blocking every card is a FAILURE to burn down, and it says so.
        /// </summary>
        void FinishEmptied(BoardStore.Burn burn)
        {
            if (burn.CardsCompleted > 0)
            {
                Finish(burn, BoardStore.BurnState.Completed,
                       $"burned down: {burn.CardsCompleted} completed, {burn.CardsFailed} parked");

                return;
            }

            Finish(burn, BoardStore.BurnState.Paused,
                   burn.CardsFailed > 0
                       ? $"nothing was burned down: all {burn.CardsFailed} card(s) were parked. "
                         + "Read the blocked cards before starting again."
                       : "the board had no pending cards, so there was nothing to burn down.");
        }

        /// <summary>The orchestrator's plan turn: order the board, split what is too big, start nothing.</summary>
        async Task PlanAsync(BoardStore.Burn burn, BoardStore.Board board,
                             IReadOnlyList<BoardStore.Card> pending, CancellationToken token)
        {
            string prompt = BurnPrompt.BuildPlan(burn, board.Slug, pending,
                                                 _store.ListColumns(burn.BoardId), false);

            try
            {
                LaunchHandle handle = await _launcher
                    .StartAsync(burn.EngineId, burn.OrchestratorAgentId, prompt,
                                new[] { "board", board.Slug, "plan", "burn-" + burn.Id })
                    .ConfigureAwait(false);

                Task finished = await Task.WhenAny(handle.Completion, Task.Delay(PlanCeiling, token))
                                          .ConfigureAwait(false);

                if (finished != handle.Completion)
                    Console.WriteLine($"burn {burn.Id}: plan turn did not answer within {PlanCeiling.TotalMinutes} min; "
                                      + "continuing in board order");

                _store.AddNote(pending[0].Id,
                               $"Burn {burn.Id}: planning turn run by {burn.OrchestratorAgentId} "
                               + $"(thread {handle.ThreadId}). The board's positions are the order.",
                               "burn-" + burn.Id, "lan");
            }
            catch (Exception exc)
            {
                // A burn that refuses to start because the planner is unavailable is not worth
                // having: board order is a perfectly good plan.
                Console.WriteLine($"burn {burn.Id}: planning turn failed ({exc.Message}); continuing in board order");
            }
        }

        void Settle(BoardStore.Burn burn, BoardStore.Card card, bool done, string message)
        {
            int stalled;

            lock (_bookkeeping)
            {
                if (done)
                {
                    burn.CardsCompleted++;
                    _stalled[burn.Id] = 0;
                    stalled = 0;
                }
                else
                {
                    burn.CardsFailed++;
                    _stalled.TryGetValue(burn.Id, out stalled);
                    stalled++;
                    _stalled[burn.Id] = stalled;
                }
            }

            if (!done)
                Park(burn, card, message);

            burn.CurrentCardId = null;
            burn.CurrentThreadId = null;

            // ONE save, and it MERGES: whatever the operator decided while this card ran comes back
            // with the row, so the pause decision below cannot be made on a stale stop flag.
            burn = _store.SaveBurnProgress(burn) ?? burn;

            // ⚠️ A burn that is already STOPPING must not be paused on the way out. The stop button
            // means "start no more"; turning that into `paused` left the board refusing every new burn
            // with "a burn is in progress" for a burn the owner had just stopped.
            if (!done
                && stalled >= NoProgressLimit
                && burn.StopRequested == 0)
            {
                Finish(burn, BoardStore.BurnState.Paused,
                       $"{stalled} cards in a row failed with nothing reaching a done column — "
                       + "the burn has paused itself rather than grow the board. Check the blocked cards.");
            }
        }

        void Park(BoardStore.Burn burn, BoardStore.Card card, string message)
        {
            if (!burn.BlockedColumnId.HasValue)
                return;

            try
            {
                BoardStore.Card current = _store.GetCard(card.Id);

                if (current == null || current.ArchivedAt != null)
                    return;

                if (_store.IsCardDone(burn, card.Id))
                    return;

                _store.MoveCard(card.Id, burn.BlockedColumnId.Value, null, current.Version,
                                "burn-" + burn.Id, "lan");

                _store.AddNote(card.Id,
                               $"Burn {burn.Id}: parked — the run did not finish this card. {message}".Trim(),
                               "burn-" + burn.Id, "lan");
            }
            catch (Exception exc)
            {
                Console.WriteLine($"burn {burn.Id}: could not park card {card.Id} ({exc.Message})");
            }
        }

        /// <summary>
        /// Give an unassigned card to the agent that is about to work it, so the chart says who has
        /// it rather than leaving a person to infer it from a burn row.
        ///
        /// ⚠️ The assignee is validated against the LIVE roster, the same rule the API enforces. If
        /// the roster cannot be reached the card is left unassigned and the run goes ahead anyway:
        /// a burn stopping because a label could not be written would be absurd.
        /// </summary>
        async Task AssignAsync(BoardStore.Card card, BoardStore.Burn burn, string agent, string engineId)
        {
            IReadOnlyCollection<string> known;

            try
            {
                known = await _roster.IdsAsync(engineId).ConfigureAwait(false);
            }
            catch (Exception exc)
            {
                Console.WriteLine($"burn {burn.Id}: roster unavailable, card {card.Id} left unassigned ({exc.Message})");

                return;
            }

            try
            {
                _store.UpdateCard(card.Id, card.Title, card.Description, card.DueDate, engineId, agent,
                                  null, false, card.Version, known, "burn-" + burn.Id, "lan");

                _store.AddNote(card.Id, $"Burn {burn.Id}: unassigned card given to {agent}.", "burn-" + burn.Id, "lan");
            }
            catch (Exception exc)
            {
                Console.WriteLine($"burn {burn.Id}: could not assign card {card.Id} ({exc.Message})");
            }
        }

        /// <summary>The name of one of this board's columns, or null when the id names none.</summary>
        static string ColumnName(IReadOnlyList<BoardStore.Column> columns, long columnId)
        {
            if (columns != null)
            {
                foreach (BoardStore.Column column in columns)
                    if (column.Id == columnId)
                        return column.Name;
            }

            return null;
        }

        void Finish(BoardStore.Burn burn, string state, string reason)
        {
            burn.State = state;
            burn.EndedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            burn.LastReason = reason;
            burn.CurrentCardId = null;
            burn.CurrentThreadId = null;

            // Merge, so a stop flag set while the last card ran is not erased by the finish.
            _store.SaveBurnProgress(burn);

            Forget(burn.Id);

            NoteCurrentCard(burn, $"Burn {burn.Id} {state}: {reason}.");
        }

        void NoteCurrentCard(BoardStore.Burn burn, string text)
        {
            if (!burn.CurrentCardId.HasValue)
                return;

            try
            {
                _store.AddNote(burn.CurrentCardId.Value, text, "burn-" + burn.Id, "lan");
            }
            catch
            {
                // The card may have been archived mid-burn; the burn row is still the record.
            }
        }
    }
}
