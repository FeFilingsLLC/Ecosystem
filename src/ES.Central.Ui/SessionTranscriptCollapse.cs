using System.Collections.Generic;

namespace ES.Central.Ui
{
    /// <summary>
    /// Which turns of a transcript are drawn folded (issue #103: a thread scrolls forever, so a whole turn can be
    /// closed rather than only the steps inside it). The component holds the state; these are its rules, pulled
    /// out so they can be read and tested on their own the way RoutineGroupCollapse's are for routine groups.
    ///
    /// ⚠️ THE STATE LIVES IN THE COMPONENT, NOT IN &lt;details open&gt;. A bound attribute is re-emitted on every
    /// re-render, which silently re-opens a turn the reader just folded — KbTree.razor:4-6 records that lesson,
    /// and here it would bite within seconds because Sessions.razor's 3-second timer re-renders the page while a
    /// run is live.
    ///
    /// ⚠️ WHY A KEYED DECISION RATHER THAN A SET OF CLOSED KEYS. The default differs per turn: the newest turn
    /// starts OPEN (it is the one being read) and earlier ones start closed, matching this component's existing
    /// disclosure bias at step level. One "closed" set cannot hold both directions, so each click records the
    /// state the reader asked for against the turn number, and an absent key means "take the default".
    ///
    /// ⚠️ THE KEY IS THE RAW turn.Turn, NEVER THE DISPLAYED NUMBER. SessionTranscript folds Turn = 0 up to
    /// "Turn 1" for the label, and a session recorded before the turn field existed keeps its unnumbered turn at
    /// 0 while a resumed one appends Turn = 1 events (ES.Engine SessionStore.Resume increments Turns 0 -> 1), so
    /// a continued legacy thread really does draw two heads both reading "Turn 1". Keying on the raw number keeps
    /// those apart; see KeyOf.
    /// </summary>
    public static class SessionTranscriptCollapse
    {
        /// <summary>Whether a turn nobody has clicked yet is drawn open: yes for the newest one.</summary>
        public static bool DefaultOpen(bool isLastTurn) => isLastTurn;

        /// <summary>
        /// The key a turn's decision is kept under — the turn's RAW number (turn.Turn), which for a legacy or
        /// pre-numbered event is 0, not the 1 it is labelled with.
        /// ⚠️ Not the displayed number: a legacy thread's turn 0 and a resumed thread's turn 1 both read
        /// "Turn 1" to the reader, so folding them here would give two turns one key and one body id.
        /// ⚠️ Not the TranscriptTurn object or its position in the list either: Engine.razor calls
        /// SessionTree.Build(_live) afresh on every streamed event, so a fresh object stands in for the same turn
        /// each time. Numbered keys survive that rebuild and the click survives with them.
        /// </summary>
        public static string KeyOf(int turn) => "t:" + turn.ToString(System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>The id the body gets, and the one aria-controls points at.</summary>
        public static string BodyIdOf(string key) => "turn-body-" + key;

        /// <summary>
        /// Whether a turn is drawn closed: the recorded decision if there is one, otherwise the default.
        /// </summary>
        /// <param name="decisions">What the reader has clicked, keyed by <see cref="KeyOf"/>.</param>
        /// <param name="isLastTurn">Whether this is the thread's newest turn.</param>
        /// <param name="turn">The turn's RAW number, the same value <see cref="KeyOf"/> takes.</param>
        public static bool IsCollapsed(IDictionary<string, bool> decisions, bool isLastTurn, int turn)
        {
            if (decisions != null && decisions.TryGetValue(KeyOf(turn), out bool collapsed))
                return collapsed;

            // Nothing recorded for this turn: newest open, earlier ones closed.
            return !DefaultOpen(isLastTurn);
        }

        /// <summary>
        /// Record what the reader asked for on one turn, so the next draw shows that instead of the default.
        /// </summary>
        public static void Decide(IDictionary<string, bool> decisions, string key, bool collapsed)
        {
            if (decisions == null || key == null)
                return;

            decisions[key] = collapsed;
        }
    }
}
