using Fe.Proto.Config;
using System.Collections.Generic;

namespace ES.Routine.Interfaces
{
    /// <summary>
    /// Implemented by a task handler that starts OTHER RUNS and then WAITS for them — the step that repeats
    /// the same work once per item.
    ///
    /// ⚠️ This is not <see cref="IRoutineDispatch"/>, and the difference is the whole reason it exists.
    /// A dispatch says <i>"the work is now someone else's, my run is over"</i> (see <c>Route To</c>). A fan-out
    /// says <i>"start these, and keep me alive until they are done"</i> — because something after this step has
    /// to read what they produced, which is how a routine ends up with one digest instead of N runs nobody
    /// aggregates.
    ///
    /// What the runner does with one:
    ///
    /// <list type="number">
    /// <item>starts each requested run, giving it the request's payload <b>and nothing else of the parent's</b>
    /// — the same rule a dispatch follows, so a child sees its own values;</item>
    /// <item>adds the link to each child's payload (<see cref="FanOutTape.PARENT_RUN_KEY"/>,
    /// <see cref="FanOutTape.PARENT_ITEM_KEY"/>) and records the child run ids on the parent's tape under
    /// <see cref="FanOutTape.RUN_IDS_KEY"/>;</item>
    /// <item>parks the parent (the handler also implements <see cref="IRoutinePause"/>, which is what parks it),
    /// then <b>sweeps</b>: once every child has finished, it writes their results onto the parent's tape
    /// (<see cref="FanOutTape.RESULTS_KEY"/>) and wakes it — or fails it, if the step said
    /// <c>EachOnFailure=Stop</c> and a child did not finish cleanly.</item>
    /// </list>
    ///
    /// ⚠️ The sweep re-reads the persisted runs, so it survives a manager restart and does not depend on being
    /// told which child finished when. A child that cannot be found is reported as MISSING rather than waited
    /// for forever, and a child that FAILED is named in the results — never a silent hole.
    /// </summary>
    public interface IRoutineFanOut
    {
        /// <summary>
        /// Read the same parameters <c>ExecuteTask</c> just read and say what to start, one request per item.
        ///
        /// Like the other extension points this must be a <b>pure function</b> of the command string and the
        /// values: handler instances come from a class registry and may be shared between runs.
        /// </summary>
        /// <returns>False when this step is not a fan-out.</returns>
        bool TryGetChildren(string taskCommandString, Configuration config, out IList<RoutineDispatchRequest> children);
    }
}