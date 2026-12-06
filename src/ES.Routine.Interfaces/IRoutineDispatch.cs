using Fe.Proto.Config;
using System.Collections.Generic;

namespace ES.Routine.Interfaces
{
    /// <summary>
    /// One routine this step wants started once the step has succeeded.
    /// </summary>
    public class RoutineDispatchRequest
    {
        /// <summary>
        /// The routine to start, by NAME and then by id. A name is what an operator can
        /// read in a config value; the runner resolves it and refuses loudly when there is
        /// no such routine, because a route that goes nowhere is a defect rather than a
        /// no-op.
        /// </summary>
        public string Routine { get; set; }

        /// <summary>
        /// What the new run is given. Deliberately only what the step named: the point of
        /// naming them is that an agent downstream sees its own payload and nothing else.
        /// </summary>
        public Configuration Payload { get; set; }

        /// <summary>One line for the run's history, saying where it went and why.</summary>
        public string Reason { get; set; }
    }

    /// <summary>
    /// Implemented by a task handler that passes work on instead of doing it — the step
    /// that reads a decision and starts the routine that acts on it.
    ///
    /// Separate from <see cref="IRoutineTaskHandler"/>, like <see cref="IRoutinePause"/>,
    /// so a handler that does its own work needs no change. A handler cannot start another
    /// routine itself: handlers are loaded into the runner and this project must not know
    /// about the manager, so they declare the intent and the runner performs it.
    ///
    /// <b>A step that dispatches ends its run.</b> The decision has been made and the work
    /// now belongs to the routine that was started; carrying on would do the other
    /// routine's job as well. One rule, no flag.
    /// </summary>
    public interface IRoutineDispatch
    {
        /// <summary>
        /// Read the same parameters <c>ExecuteTask</c> just read and say what to start.
        ///
        /// Like <see cref="IRoutinePause.TryGetResumeAt"/> this must be a <b>pure function</b>
        /// of the command string and the values: handler instances come from a class
        /// registry and may be shared between runs.
        /// </summary>
        /// <returns>False when this step routes nowhere.</returns>
        bool TryGetDispatches(string taskCommandString, Configuration config, out IList<RoutineDispatchRequest> dispatches);
    }
}