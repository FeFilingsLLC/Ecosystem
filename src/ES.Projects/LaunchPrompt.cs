using System;
using System.Collections.Generic;

namespace ES.Projects
{
    /// <summary>
    /// The prompt a launched card hands to the engine. Kept pure so the wording is testable:
    /// the board's history shows the prompt is the interface between a card and an agent.
    /// </summary>
    public static class LaunchPrompt
    {
        /// <summary>
        /// Where a card sits and where it should go when the work is done. Both are the BOARD's own column
        /// names, resolved by the caller: a prompt that invents a column name is a prompt that tells an
        /// agent to run a command the board will refuse.
        /// </summary>
        public sealed record CardContext(string ColumnName, string DoneColumnName);

        /// <summary>
        /// The skill that carries the board's CLI.
        ///
        /// ⚠️ A DELIVERY NAMES ITS OWN. The estate's skill is `estate-board`; a generic delivery renames it
        /// (EcoScratch ships `project-board`), so it is read from the environment rather than assumed.
        /// </summary>
        public static readonly string BoardSkillId = ResolveSkillId();

        static string ResolveSkillId()
        {
            string configured = Environment.GetEnvironmentVariable("BOARD_SKILL_ID");

            return string.IsNullOrWhiteSpace(configured) ? "estate-board" : configured.Trim();
        }

        /// <summary>
        /// One board command, in the shape <c>run_skill_script</c> actually carries: a JSON array of tokens.
        ///
        /// ⚠️ WHY NOT A STRING. A string `args` is split on whitespace by the engine, with no shell quoting,
        /// so `--column "Pending Review"` arrives as `"Pending` and `Review"` — and a column name with a space
        /// in it (which most boards have) can never be named. The array form is exact for spaces, for
        /// apostrophes in titles, and for anything else a card says.
        /// </summary>
        public static string Command(params string[] argv)
        {
            return "run_skill_script  skill \"" + BoardSkillId + "\"  script \"board.py\"  args ["
                   + string.Join(",", Array.ConvertAll(argv, JsonToken)) + "]";
        }

        /// <summary>
        /// A JSON string for one token, escaped by hand: the serializer's default encoder turns `<` and `>`
        /// into \u003C / \u003E, which is valid JSON but reads as noise in a prompt full of `<column>`.
        /// </summary>
        static string JsonToken(string token) =>
            "\"" + (token ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        /// <summary>The names a board gives the column a finished card belongs in, most specific first.</summary>
        static readonly string[] REVIEW_NAMES =
        {
            "pending review", "in review", "review", "done", "finished", "completed", "complete"
        };

        /// <summary>
        /// The board's own review column, or null when it has none. A single Launch has no chosen done
        /// column, so this is what it uses instead of the hardcoded "Pending Review" that used to be recited
        /// at boards whose columns are called something else entirely.
        /// </summary>
        public static string ReviewColumn(IReadOnlyList<BoardStore.Column> columns)
        {
            if (columns == null)
                return null;

            foreach (string wanted in REVIEW_NAMES)
            {
                foreach (BoardStore.Column column in columns)
                {
                    if (column.ArchivedAt == null
                        && string.Equals((column.Name ?? string.Empty).Trim(), wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        return column.Name.Trim();
                    }
                }
            }

            return null;
        }

        public static string Build(string boardSlug, long cardId, string mode, string agentId, CardContext context)
        {
            context = context ?? new CardContext("its column", null);

            string column = context.ColumnName;
            string done = context.DoneColumnName;

            string id = cardId.ToString();
            string read = Command("card", id, "--events", "20");

            string header =
                "You are agent `" + agentId + "`, working card #" + id + " on board \"" + boardSlug + "\"\n" +
                "from the Project Board.\n\n" +
                "Read it first — its description and notes ARE the brief:\n" +
                "  " + read + "\n\n";

            if (mode == "plan")
            {
                return header +
                    "This is a PLANNING run: do not implement the goal, and change no repository.\n\n" +
                    "Break it into small, self-contained cards in the column it sits in now (\"" + column + "\"):\n" +
                    "- a title that states the change, and a description saying what to change, where, why and\n" +
                    "  how the implementer will know it is right (DONE-WHEN);\n" +
                    "- start each description with \"Part of goal card #" + id + ".\";\n" +
                    "- say how hard each part is: --tier mechanical | standard | design (mechanical = the answer\n" +
                    "  is already in the card; standard = implement a written brief; design = the SHAPE is the\n" +
                    "  work and a wrong answer costs months). If you are unsure, it is the higher one;\n" +
                    "- leave the assignee off. The board routes a labelled card to an agent the owner trusts\n" +
                    "  with that class of work (" + Command("agents", "--detail") + " shows what each agent is);\n" +
                    "- one `create` per card, descriptions included in the call:\n" +
                    "  " + Command("create", "--board", boardSlug, "--column", column, "--title", "<title>",
                                       "--description", "<what/where/why/DONE-WHEN>", "--tier", "standard") + "\n\n" +
                    "Then add ONE note to #" + id + " naming the child cards and the plan, and call finish with\n" +
                    "the child ids.\n";
            }

            string move = done == null
                ? "- then leave it where it is: this board has no review column to move it to, so say that\n" +
                  "  in the note rather than moving it somewhere it does not belong;\n"
                : "- then move it: " + Command("move", id, done, "--position", "0") + "\n";

            return header +
                "Do the work, end to end, in the repository that owns it:\n" +
                "- work on a branch, never on main; build and test before you believe it; commit on the\n" +
                "  branch; push to origin but do not merge into main unless explicitly asked;\n" +
                "- add ONE note to #" + id + " with what changed, the evidence, and what is left;\n" +
                move +
                "\n" +
                "If the card is a GOAL with no concrete brief, do not guess at the code: create small cards in\n" +
                "\"" + column + "\" with a DONE-WHEN description and an assignee, note the plan on #" + id + ", and stop:\n" +
                "  " + Command("create", "--board", boardSlug, "--column", column, "--title", "<title>",
                                   "--description", "<what/where/why/DONE-WHEN>", "--assignee", "<agent>") + "\n\n" +
                "Every board command goes through the skill tool as shown; the engine hands the script your own\n" +
                "name, so the card history records you. Call finish with a short report when done or blocked.\n";
        }
    }
}
