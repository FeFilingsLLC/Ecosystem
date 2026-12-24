using ES.Routine.Manager;
using Xunit;

namespace ES.Routine.UnitTests
{
    [Collection("routine")]
    public class RoutineRunPolicyTests
    {
        [Fact]
        public void A_waiting_run_still_occupies_the_default_slot()
        {
            // ⚠️ The regression: intake parked in WAITING while its child ran, the next cron tick
            // counted zero RUNNING and launched another intake, and both launched implementers.
            Assert.False(RoutineRunPolicy.AllowsAnotherRun(1, 0, false));
        }

        [Fact]
        public void A_routine_with_no_active_runs_may_start()
        {
            Assert.True(RoutineRunPolicy.AllowsAnotherRun(0, 0, false));
        }

        [Fact]
        public void Allow_concurrent_uses_the_multiplicity_limit()
        {
            Assert.True(RoutineRunPolicy.AllowsAnotherRun(1, 2, true));
            Assert.False(RoutineRunPolicy.AllowsAnotherRun(2, 2, true));
        }

        [Fact]
        public void A_zero_or_negative_limit_still_means_one_at_a_time()
        {
            Assert.True(RoutineRunPolicy.AllowsAnotherRun(0, 0, true));
            Assert.False(RoutineRunPolicy.AllowsAnotherRun(1, 0, true));
            Assert.False(RoutineRunPolicy.AllowsAnotherRun(1, -3, true));
        }
    }
}
