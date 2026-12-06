using System;

namespace ES.Engine.Service
{
    /// <summary>
    /// The no-progress guard: stop a run whose model keeps producing the SAME turn.
    ///
    /// ⚠️ Why this exists. Every other ceiling in the engine assumes the model is doing *something* —
    /// the step limit bounds how much, the wall clock bounds how long, the consecutive-failure guard
    /// catches a call that fails. None of them catch a model that keeps making the same call and getting
    /// the same answer, or keeps repeating the same sentence, because each individual turn looks like
    /// work. A weak or aggressively greedy model does exactly this, and without a guard the run grinds
    /// to the step limit or the wall clock reporting nothing useful.
    ///
    /// Seen live on 2026-10-08, `Qwen3.6-35B-A3B` (a MoE serving on the inference host) running Software I, II
    /// and III. The work each agent did was correct; the loop then failed to end on its own. One agent
    /// re-issued the identical `git status` 40+ times (same command, same output, no progress); the other
    /// two repeated their final sentence verbatim — the model does not emit the `Success` marker that is
    /// the loop's only clean exit, so the engine kept re-prompting a model that had already finished. The
    /// owner had to stop all three by hand.
    ///
    /// ⚠️ The signal is the TURN, not the call. A model iterating on a build invokes the SAME command
    /// again and again and that is the work — so the fingerprint is *what was asked for AND what came
    /// back*. A build loop fails the same way but returns a different error each time; a stuck loop
    /// returns the identical result. Distinguishing them by the call alone would stop the loop this
    /// estate relies on most.
    ///
    /// Strictly a value rule and a string fingerprint — no model, no engine, no clock — so it is tested
    /// by running it, not by hoping a run hits it.
    /// </summary>
    internal static class AgentProgress
    {
        /// <summary>
        /// How many turns in a row may be identical before the run is stopped. Three, matching
        /// <c>MAX_EMPTY_TURNS</c> for the same reason: one is a hiccup, three is a pattern. A larger
        /// number gives a looping model more turns to burn; a smaller one would fire on an unlucky
        /// repeat the model recovers from.
        /// </summary>
        public const int DEFAULT_REPEATED_TURNS = 3;

        /// <summary>
        /// The widest cycle the guard looks for, in turns.
        ///
        /// ⚠️ WHY THIS EXISTS BESIDE <see cref="DEFAULT_REPEATED_TURNS"/>. That rule counts IDENTICAL turns in a
        /// ROW, so it cannot see an ALTERNATION: A,B,A,B has no three in a row however many times it goes round,
        /// and an alternating model is exactly as stuck as a repeating one. Seen live on 2026-10-09 —
        /// `kb-verifier` ran `git log …` and `git diff …` about eighty times (212 events, six distinct commands)
        /// and only the step limit ended it.
        ///
        /// It is the SAME rule at two widths: the same block of N turns, repeated
        /// <see cref="REPEATS_REQUIRED"/> times over. N=1 is the rule that already existed (A,A,A), N=2 the
        /// alternation (A,B,A,B,A,B), N=3 the same three wide. Kept small on purpose — a wider window costs
        /// turns to notice and catches nothing a model actually does.
        /// </summary>
        public const int MAX_CYCLE_LENGTH = 3;

        /// <summary>
        /// How many times a block must come round before the run is stopped. Three, matching the single-turn
        /// rule this generalises: one repetition is a hiccup, three is a pattern.
        /// </summary>
        public const int REPEATS_REQUIRED = 3;

        /// <summary>How many turns of history the widest cycle needs — what a caller must keep to be judged.</summary>
        public const int CYCLE_HISTORY = MAX_CYCLE_LENGTH * REPEATS_REQUIRED;

        /// <summary>
        /// The length of the repeating cycle the run has fallen into, or 0 when it has not.
        ///
        /// True when the LAST <see cref="REPEATS_REQUIRED"/> blocks of that length are all equal to the first —
        /// oldest to newest — which is what "the same turns, over and over" means at any width. Width 1 is left
        /// to <see cref="Advance"/> so that the common case keeps its own reason.
        ///
        /// A pure rule over strings, so it is tested by running it rather than by waiting for a model to loop.
        /// </summary>
        public static int RepeatedCycle(System.Collections.Generic.IReadOnlyList<string> recent)
        {
            if (recent == null)
                return 0;

            for (int length = 2; length <= MAX_CYCLE_LENGTH; length++)
            {
                int span = length * REPEATS_REQUIRED;

                if (recent.Count < span)
                    continue;

                int start = recent.Count - span;
                bool same = true;

                for (int i = 0; i < span; i++)
                {
                    if (!string.Equals(recent[start + i], recent[start + (i % length)], StringComparison.Ordinal))
                    {
                        same = false;

                        break;
                    }
                }

                if (same)
                    return length;
            }

            return 0;
        }

        /// <summary>
        /// Why the run stopped when a BLOCK of turns came round again — which turns, and that this is a ceiling
        /// doing its job. <paramref name="labels"/> names them (tool names, or "reply").
        /// </summary>
        public static string CycleStopReason(int cycleLength, string labels)
        {
            string what = string.IsNullOrWhiteSpace(labels) ? "turn(s)" : labels;

            return $"the model repeated the same block of {cycleLength} turn(s) — {what} — "
                   + $"{REPEATS_REQUIRED} times over, with the same result every time: nothing has changed and "
                   + "the run is making no progress. This is a ceiling doing its job, not a fault: the model is "
                   + "looping, and a larger step limit would only let it loop longer.";
        }

        /// <summary>
        /// How many turns in a row may carry words and NO tool call before the run is closed with the last
        /// answer. Two: one is a model narrating or thinking out loud, two in a row means it has nothing left
        /// to do and is not going to reach for a tool.
        /// </summary>
        public const int DEFAULT_SPOKEN_TURNS = 2;

        /// <summary>
        /// Whether a run of spoken turns should be closed. A no-progress rule, not a keyword test: it counts
        /// turns that did nothing rather than reading the text for a word.
        ///
        /// ⚠️ Why this exists beside <see cref="DEFAULT_REPEATED_TURNS"/>. A spoken turn is not progress, so
        /// the loop re-prompts — and until this rule the only guards that could end such a run were the
        /// exact-text repeat check and the step ceiling. A model that answers "done" and then REPHRASES it
        /// every turn never trips the exact check, because the history is resent unchanged and the wording
        /// drifts: seen on a hosted reasoning model, which spent every turn after the work was finished saying
        /// that it was finished, up to the 40-step ceiling.
        /// </summary>
        public static bool SpokenTurnEndsRun(int spokenTurnsInARow) =>
            spokenTurnsInARow >= DEFAULT_SPOKEN_TURNS;

        /// <summary>Why the run was closed, in the owner's terms — including that `finish` was never called.</summary>
        public static string SpokenTurnStopReason(int spokenTurns) =>
            $"{spokenTurns} turns in a row carried no tool call — the model answered and did not call "
            + $"{EngineTerminator.FINISH_TOOL}. The last answer is the result; re-asking would only spend the "
            + "rest of the budget on the same sentence.";

        /// <summary>
        /// A stable fingerprint of one turn: what the model asked for (a tool call, or the words it
        /// said) and what came back. Two turns with the same fingerprint changed nothing.
        ///
        /// Normalised only for line endings and surrounding whitespace, so a trailing newline is not
        /// mistaken for progress. Everything else is compared exactly, deliberately: this rule decides
        /// whether to END a run, and a fuzzy match would end one that was working.
        /// </summary>
        public static string Signature(string action, string observed)
        {
            return Normalize(action) + "\u001f" + Normalize(observed);
        }

        /// <summary>
        /// The run length this turn makes, given how many identical turns came before it. 1 for a turn
        /// that differs from the last, otherwise prior + 1. A prior of 0 (nothing seen yet) starts at 1.
        /// </summary>
        public static int Advance(int priorRun, string previousSignature, string signature)
        {
            return priorRun > 0 && string.Equals(previousSignature, signature, StringComparison.Ordinal)
                ? priorRun + 1
                : 1;
        }

        /// <summary>
        /// Why the run stopped, in the owner's terms: WHICH loop, and that this is a ceiling doing its
        /// job rather than a fault. <paramref name="toolName"/> names the tool when the repeated turn was
        /// a tool call; null (or empty) means the model repeated a spoken reply.
        /// </summary>
        public static string StopReason(int repeats, string toolName)
        {
            string what = string.IsNullOrWhiteSpace(toolName)
                ? "reply"
                : $"call to '{toolName}'";

            return $"the model repeated the same {what}, with the same result, {repeats} turn(s) in a row — "
                   + "nothing has changed and the run is making no progress. This is a ceiling doing its "
                   + "job, not a fault: the model is looping, and a larger step limit would only let it "
                   + $"loop longer. If the work was in fact done, the model did not end the run with the "
                   + $"{EngineTerminator.FINISH_TOOL} tool, which is the only clean exit a run has.";
        }

        static string Normalize(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            return text.Replace("\r\n", "\n").Trim();
        }
    }
}
