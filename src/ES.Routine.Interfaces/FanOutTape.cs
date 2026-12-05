namespace ES.Routine.Interfaces
{
    /// <summary>
    /// The tape names a fan-out uses — the contract between the three parties that have to agree on them:
    /// the handler that asks for the children (<c>ForEach Over</c>), the runner that starts them and writes
    /// their results back, and the handler that reads the results (<c>Collect Into</c>).
    ///
    /// ⚠️ They live here, in the interfaces both sides already reference, because a private constant on either
    /// side would be a second copy of the same name — and two copies of a name drift.
    /// </summary>
    public static class FanOutTape
    {
        /// <summary>How many items the step asked for. The handler writes it; the runner does not guess.</summary>
        public const string COUNT_KEY = "EachCount";

        /// <summary>
        /// The child run ids the runner started, comma-separated, in ITEM ORDER — so the runner can ask
        /// "are my children finished" exactly, without scanning the store for runs that happen to mention
        /// this parent.
        ///
        /// ⚠️ One key, so a second fan-out step in the same routine overwrites it. That is safe: the join
        /// waits before the run continues, so the previous step's children have all finished before their
        /// ids stop being recorded.
        /// </summary>
        public const string RUN_IDS_KEY = "EachRunIds";

        /// <summary>
        /// The results, one line per item, written by the JOIN when every child has finished:
        /// <c>item | state | value</c>. ⚠️ One child is exactly one line: a value that contains newlines is
        /// escaped, so a reader can split on lines and trust it.
        ///
        /// ⚠️ This is on the PARENT's tape, which is how a following <c>Collect Into</c> can gather it —
        /// the children have their own tapes and the parent cannot read them.
        /// </summary>
        public const string RESULTS_KEY = "EachResults";

        /// <summary>How many children did not finish cleanly. Written by the join, so a <c>Guard</c> can
        /// turn "any child failed" into a failed run if the author wants that.</summary>
        public const string FAILED_COUNT_KEY = "EachFailedCount";

        /// <summary>The link the runner puts in each CHILD's payload: which run asked for it.</summary>
        public const string PARENT_RUN_KEY = "ParentRunId";

        /// <summary>The link the runner puts in each CHILD's payload: which item of the list it is.</summary>
        public const string PARENT_ITEM_KEY = "ParentItem";

        // ---- the step's parameters, which the runner reads off the parent's tape ----

        /// <summary>What to do when a child failed: carry on (the failures are in the results by name), or
        /// fail the parent before the following steps run.</summary>
        public const string ONFAILURE_PARAM = "EachOnFailure";

        public const string ONFAILURE_CONTINUE = "Continue";
        public const string ONFAILURE_STOP = "Stop";

        /// <summary>The name in the CHILD's tape that holds its answer — what the parent gathers.</summary>
        public const string RESULT_KEY_PARAM = "EachResultKey";

        /// <summary>The name each item is bound to in the child's payload.</summary>
        public const string CARRY_PARAM = "EachCarry";

        /// <summary>Item, state and value, in one line. The separator the join writes and readers split on.</summary>
        public const string LINE_SEPARATOR = " | ";

        /// <summary>The default name in a child's tape that holds its answer.</summary>
        public const string DEFAULT_RESULT_KEY = "Result";

        /// <summary>The default name each item is bound to in a child's payload.</summary>
        public const string DEFAULT_CARRY = "Item";

        /// <summary>A value in the results block that was empty, and a child that failed — said, never implied.</summary>
        public const string EMPTY_NOTE = "(no value)";
        public const string FAILED_MARK = "⚠️ FAILED";
        public const string MISSING_MARK = "⚠️ MISSING";
    }
}