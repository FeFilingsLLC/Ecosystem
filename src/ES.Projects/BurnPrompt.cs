using System;
using System.Collections.Generic;
using System.Text;

namespace ES.Projects
{
    /// <summary>
    /// The two turns a burn-down asks of its orchestrator, kept pure so the wording is testable.
    ///
    /// ⚠️ THE ORDER IS EXPRESSED BY MOVING CARDS, not by prose. An earlier sketch had the agent
    /// answer with a list of card ids and the board parse it — which makes a sentence the interface
    /// between a model and a scheduler, and fails the first time the model writes "Card 7, then 3"
    /// with a full stop in the wrong place. Here the orchestrator reorders the board with the same
    /// CLI a person uses, the loop reads `Position, then Id`, and what the owner sees on the chart is
    /// exactly what will happen next.
    ///
    /// ⚠️ COLUMN NAMES COME FROM THE BOARD. The child of a split card goes back into the column that
    /// card is IN (a burn's pending columns are chosen per burn and are not always called "Backlog"),
    /// and the column a finished card moves to is the one the owner ticked as Done on the burn.
    /// </summary>
    public static class BurnPrompt
    {
        // Same shape as LaunchPrompt's: a JSON array of tokens, because a one-string `args` is split on
        // whitespace by the engine and cannot carry a column name with a space in it.
        static string Command(params string[] argv) => LaunchPrompt.Command(argv);

        /// <summary>
        /// The plan turn: order the pending cards, split anything too big, start no work.
        ///
        /// Run once at the start of a burn, and again — narrower — when the chart has changed shape
        /// underneath the plan (cards added, removed or re-assigned by a human or by a worker).
        /// </summary>
        public static string BuildPlan(BoardStore.Burn burn, string boardSlug,
                                       IReadOnlyList<BoardStore.Card> pending,
                                       IReadOnlyList<BoardStore.Column> columns,
                                       bool replan)
        {
            StringBuilder text = new StringBuilder();

            text.AppendLine("You are agent `" + burn.OrchestratorAgentId + "`, the ORCHESTRATOR for burn " + burn.Id
                            + " on board \"" + boardSlug + "\".");
            text.AppendLine("A burn works this board's pending cards one at a time, in the order they SIT; another");
            text.AppendLine("agent does each card's work, so you are not expected to do it yourself.");
            text.AppendLine();

            if (replan)
            {
                text.AppendLine("This is a RE-PLAN: work has started and the board's shape has changed since the first plan.");
                text.AppendLine();
            }

            text.AppendLine("Pending now, in the order the burn would take them if you did nothing:");
            text.AppendLine();

            if (pending == null || pending.Count == 0)
            {
                text.AppendLine("  (none)");
            }
            else
            {
                foreach (BoardStore.Card card in pending)
                {
                    string column = ColumnName(columns, card.ColumnId);

                    text.AppendLine($"  #{card.Id}  [{column}]  {card.Title}"
                                    + (string.IsNullOrWhiteSpace(card.AssignedAgentId)
                                        ? "   (unassigned — the burn will hand it to the orchestrator)"
                                        : "   -> " + card.AssignedAgentId));
                }
            }

            text.AppendLine();
            text.AppendLine("1. ORDER. Move each card to the position you want it worked in, inside ITS OWN column");
            text.AppendLine("   (0 = worked first; cards you leave alone keep their order and follow after):");
            text.AppendLine("     " + Command("move", "<cardId>", "<column>", "--position", "<n>"));
            text.AppendLine();
            text.AppendLine("2. SPLIT. A card too big to finish in one sitting becomes small cards in the SAME column,");
            text.AppendLine("   each with a title that states the change and a DONE-WHEN description, in one call:");
            text.AppendLine("     " + Command("break", "<cardId>", "--into", "part one", "part two"));
            text.AppendLine("   Then note the original and archive it — a split card left pending is worked twice.");
            text.AppendLine("   A part inherits the parent's tier; if a part is a different class of work, say so:");
            text.AppendLine("     " + Command("break", "<cardId>", "--into", "a", "b", "--tier", "mechanical"));
            text.AppendLine();
            text.AppendLine("Rules:");
            text.AppendLine("- Start no work and change no repository.");
            text.AppendLine("- Do not move a card out of its pending column except to archive one you have split.");
            text.AppendLine("- Every command goes through the skill tool above; the engine hands the script your name.");
            text.AppendLine("- Finish with one paragraph: the order you chose and why, and anything you split.");

            return text.ToString();
        }

        /// <summary>
        /// The column a finished card moves to: the burn's own Done selection, resolved to its name.
        /// Null when the owner chose none — the prompt then says to leave the card where it is rather
        /// than naming a column the board may not have.
        /// </summary>
        public static string DoneColumn(BoardStore.Burn burn, IReadOnlyList<BoardStore.Column> columns)
        {
            foreach (long id in BoardStore.IdsOf(burn?.DoneColumnIds))
            {
                string name = ColumnName(columns, id);

                if (name != null)
                    return name;
            }

            return null;
        }

        static string ColumnName(IReadOnlyList<BoardStore.Column> columns, long columnId)
        {
            if (columns == null)
                return null;

            foreach (BoardStore.Column column in columns)
                if (column.Id == columnId)
                    return column.Name;

            return null;
        }
    }
}
