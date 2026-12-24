using System;

namespace ES.Routine.Manager
{
    /// <summary>
    /// The concurrency rule for one routine's runs.
    ///
    /// ⚠️ A run that is WAITING on a fan-out child still occupies its routine's slot. Counting
    /// only RUNNING let a scheduled parent look idle on the next tick, so the same issue was
    /// dispatched again and again. The rule lives here as a pure helper so the bug is pinned by a test.
    /// </summary>
    public static class RoutineRunPolicy
    {
        /// <summary>
        /// True when a routine may start another run. Default behaviour is one at a time;
        /// AllowConcurrent raises the ceiling to MaxConcurrent.
        /// </summary>
        public static bool AllowsAnotherRun(int activeRuns, int maxConcurrent, bool allowConcurrent)
        {
            int limit = Math.Max(1, maxConcurrent);

            if (activeRuns >= limit)
                return false;

            if (!allowConcurrent && activeRuns > 0)
                return false;

            return true;
        }
    }
}
