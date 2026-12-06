using ES.Routine.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ES.Routine.Manager
{
    /// <summary>
    /// One child run's outcome, in the terms the join needs.
    ///
    /// ⚠️ Plain values on purpose: the rules about a results block are the part that has to be right, and a rule
    /// that can only be exercised by standing up a run store is a rule that will not be tested.
    /// </summary>
    public class ChildOutcome
    {
        /// <summary>Which item of the list this child was for.</summary>
        public string Item { get; set; }

        /// <summary>The child's run state: <c>done</c>, <c>failed</c>, <c>skipped</c>, …</summary>
        public string State { get; set; }

        /// <summary>The run store no longer has this child — treated as finished, and named as missing.</summary>
        public bool Missing { get; set; }

        /// <summary>The child's own answer, from the key the parent named.</summary>
        public string Result { get; set; }

        /// <summary>The child's failure reason, where it left one.</summary>
        public string Reason { get; set; }

        /// <summary>Where the child left no reason of its own.</summary>
        public string Fallback { get; set; }

        /// <summary>Finished, and did the work.</summary>
        public bool Clean =>
            !Missing && string.Equals(State, RunStore.STATE_DONE, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Finished, and had nothing to do.
        ///
        /// ⚠️ A SKIP is not a failure: the child did the right thing, it just had nothing to do — and treating it
        /// as a failure would make `EachOnFailure=Stop` fire on a routine that is working correctly.
        /// </summary>
        public bool Skipped =>
            !Missing && string.Equals(State, RunStore.STATE_SKIPPED, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The pure half of the fan-out join: what a parent's results block says, and whether a failed child stops
    /// the routine.
    ///
    /// ⚠️ WHAT THIS EXISTS FOR: the block is the ONLY thing the parent ever sees about its children — they have
    /// their own runs and their own values. So it is the one place where a child can be lost without anyone
    /// noticing, and every rule here is about not doing that: a missing child is named as missing, an empty
    /// answer is named as empty, and a failure carries the child's own reason.
    /// </summary>
    public static class FanOutJoin
    {
        /// <summary>
        /// The results, one line per item: <c>item | state | value</c>.
        ///
        /// ⚠️ Built from the children every time and never appended to, so the join can run twice without
        /// producing two copies of anything — which is what makes a sweeping poll safe.
        /// </summary>
        public static string Build(IList<ChildOutcome> children, out int failed)
        {
            failed = 0;

            if (children == null || children.Count == 0)
                return string.Empty;

            StringBuilder block = new StringBuilder();

            for (int index = 0; index < children.Count; index++)
            {
                ChildOutcome child = children[index];

                if (child == null)
                    continue;

                if (!child.Clean && !child.Skipped)
                    failed++;

                if (block.Length > 0)
                    block.Append('\n');

                block.Append(OneLine(Item(child, index)))
                     .Append(FanOutTape.LINE_SEPARATOR)
                     .Append(OneLine(State(child)))
                     .Append(FanOutTape.LINE_SEPARATOR)
                     .Append(OneLine(Value(child)));
            }

            return block.ToString();
        }

        /// <summary>The item's name, or its position when the link did not survive.</summary>
        public static string Item(ChildOutcome child, int index) =>
            string.IsNullOrWhiteSpace(child.Item) ? $"item {index + 1}" : child.Item;

        /// <summary>What the child's state reads as.</summary>
        public static string State(ChildOutcome child) =>
            child.Missing ? "missing" : (string.IsNullOrWhiteSpace(child.State) ? "unknown" : child.State);

        /// <summary>
        /// What the child contributed, in words.
        ///
        /// ⚠️ Three cases worth three different sentences: an answer, an empty answer, and a failure with the
        /// child's own reason. A block that said "(no value)" for a failure would lose the reason, and a block
        /// that said nothing at all for an empty answer would look like a child that never ran.
        /// </summary>
        public static string Value(ChildOutcome child)
        {
            if (child.Missing)
                return $"{FanOutTape.MISSING_MARK} — the run store no longer has this child";

            if (child.Clean)
                return string.IsNullOrWhiteSpace(child.Result) ? FanOutTape.EMPTY_NOTE : child.Result.Trim();

            if (child.Skipped)
                return $"nothing to do — {(string.IsNullOrWhiteSpace(child.Reason) ? child.Fallback : child.Reason)}";

            return $"{FanOutTape.FAILED_MARK} — "
                   + (string.IsNullOrWhiteSpace(child.Reason) ? child.Fallback : child.Reason);
        }

        /// <summary>
        /// Does a child that did not finish cleanly stop the routine? Only when the step said
        /// <c>EachOnFailure=Stop</c> — and ⚠️ "did not finish cleanly" excludes a skip, which is a child doing
        /// the right thing with nothing to do.
        /// </summary>
        public static bool ShouldStop(string onFailure, int failed) =>
            failed > 0
            && string.Equals(onFailure, FanOutTape.ONFAILURE_STOP, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// One child is one line, so a value with newlines in it is shown in one line rather than silently
        /// splitting into two entries — which a reader splitting on lines would take for a second child.
        /// </summary>
        public static string OneLine(string value) =>
            (value ?? string.Empty).Replace("\r\n", " ⏎ ").Replace("\n", " ⏎ ").Replace("\r", " ⏎ ").Trim();

        /// <summary>The summary line a person reads in the parent's history.</summary>
        public static string Summary(IList<ChildOutcome> children, int failed)
        {
            int total = children == null ? 0 : children.Count;

            if (failed == 0)
                return $"All {total} child run(s) finished";

            List<string> named = new List<string>();

            for (int index = 0; index < children.Count; index++)
            {
                ChildOutcome child = children[index];

                if (child != null && !child.Clean && !child.Skipped)
                    named.Add(Item(child, index));
            }

            return $"{total - failed} of {total} child run(s) finished cleanly; {failed} did not: "
                   + string.Join(", ", named);
        }

        /// <summary>The count as a string, for the tape — invariant, so the value is the same in every culture.</summary>
        public static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);
    }
}