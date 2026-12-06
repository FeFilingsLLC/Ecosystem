using Fe.Proto.Config;
using System;
using System.Collections.Generic;

namespace ES.Routine.Manager
{
    /// <summary>
    /// The run's values — one pair per name, and the newest value is the one that counts.
    ///
    /// ⚠️ This used to be an append-only list: the runner copied each step's parameters onto the tape by
    /// ADDING them, so a name two steps shared appeared twice, and "what does this name mean here" depended
    /// on whether the handler read the first match or the last. `AgentRunHandler` takes the last, `Notify`,
    /// `Route` and `Wait` take the first — so a routine with two Notify steps sent the first one's message
    /// twice, and a two-step Guard self-test on 2026-10-01 read step 1's parameter in step 2 and passed a
    /// check it should have failed, reporting the run as done.
    ///
    /// ⚠️ Keeping ONE pair per name is what makes the tape explainable in a sentence, and the sentence is
    /// the point: **the tape is the run's current values.** A per-step log of everything every step ever
    /// declared is not something a person writing a routine can hold in their head, and it is not something
    /// a console can show.
    ///
    /// ⚠️ Public rather than internal on purpose: the test project is a separate assembly, and
    /// `InternalsVisibleTo` does not survive this repo's strong-naming (see the build notes). A pure helper
    /// whose rules must hold is better public than untested.
    /// </summary>
    public static class RunTape
    {
        /// <summary>
        /// The value the run currently holds for a name, or an empty string. Takes the NEWEST pair, so a
        /// tape that somehow carries duplicates (an old file, a handler writing its own name) still answers
        /// the way the rest of this class does.
        /// </summary>
        public static string Get(Configuration tape, string key)
        {
            TryGet(tape, key, out string value);

            return value;
        }

        /// <summary>The newest value for a name, and whether the tape holds that name at all.</summary>
        public static bool TryGet(Configuration tape, string key, out string value)
        {
            value = string.Empty;
            bool found = false;

            if (tape == null || tape.Pairs == null || string.IsNullOrWhiteSpace(key))
                return false;

            foreach (ConfigPair pair in tape.Pairs)
            {
                if (!string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    continue;

                value = pair.Value ?? string.Empty;
                found = true;
            }

            return found;
        }

        /// <summary>
        /// Set a name to a value: the existing pair is updated in place, or the name is appended when it is
        /// new. Never a second pair — see the class comment.
        /// </summary>
        public static void Put(Configuration tape, string key, string value)
        {
            if (tape == null || tape.Pairs == null || string.IsNullOrWhiteSpace(key))
                return;

            ConfigPair latest = null;

            foreach (ConfigPair pair in tape.Pairs)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    latest = pair;
            }

            if (latest != null)
            {
                latest.Value = value ?? string.Empty;

                return;
            }

            tape.Pairs.Add(new ConfigPair() { Key = key, Value = value ?? string.Empty });
        }

        /// <summary>
        /// Copy a step's parameters onto the tape — this is what the runner calls as it reaches each step.
        /// The step's own values win, and nothing is duplicated.
        /// </summary>
        public static void PutAll(Configuration tape, IEnumerable<ConfigPair> pairs)
        {
            if (tape == null || pairs == null)
                return;

            foreach (ConfigPair pair in pairs)
            {
                if (pair == null || string.IsNullOrWhiteSpace(pair.Key))
                    continue;

                Put(tape, pair.Key, pair.Value);
            }
        }

        /// <summary>
        /// Every name the tape holds, once each, in the order it first appeared. This is the list a person
        /// reading a failed run needs — and the list a console can offer as "values in scope".
        /// </summary>
        public static IList<string> Names(Configuration tape)
        {
            List<string> names = new List<string>();

            if (tape == null || tape.Pairs == null)
                return names;

            foreach (ConfigPair pair in tape.Pairs)
            {
                if (pair == null || string.IsNullOrWhiteSpace(pair.Key))
                    continue;

                bool seen = false;

                foreach (string name in names)
                {
                    if (string.Equals(name, pair.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        seen = true;

                        break;
                    }
                }

                if (!seen)
                    names.Add(pair.Key);
            }

            return names;
        }
    }
}
