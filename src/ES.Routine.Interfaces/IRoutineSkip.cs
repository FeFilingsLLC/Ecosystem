using Fe.Proto.Config;

namespace ES.Routine.Interfaces
{
    /// <summary>
    /// A step that can decide the REST OF THE RUN is not worth doing, and end it there.
    ///
    /// ⚠️ This is neither a failure nor a pause, and the difference is the whole point:
    ///
    /// <list type="bullet">
    /// <item><c>false</c> from <c>ExecuteTask</c> means the routine was WRONG, or the work failed.</item>
    /// <item><see cref="IRoutinePause"/> means come back later — the run is not finished.</item>
    /// <item>This means <b>there is nothing to do</b>, which is an answer.</item>
    /// </list>
    ///
    /// Every routine in this estate spends a full agent run discovering that nothing changed: KB verification
    /// on unchanged hosts, email triage on an empty inbox, deploy-watching with no new commits. That is a model
    /// call spent rediscovering a known state.
    ///
    /// ⚠️ And an early end has to be VISIBLE. The runner gives it its own run STATE and its own line in the
    /// run's history, because a routine that has quietly done nothing for a week is otherwise indistinguishable
    /// from one that is broken — and the owner reads the runs list, not the log.
    /// </summary>
    public interface IRoutineSkip
    {
        /// <summary>
        /// Should the run stop here?
        ///
        /// Called by the runner only after the step has run SUCCESSFULLY, so a step may decide on the values
        /// it just put on the tape. Return true to end the run; <paramref name="note"/> is the sentence a
        /// person will read in the run's history, so it has to say why.
        ///
        /// ⚠️ Read the decision from the CONFIGURATION, never from a field: handler instances come from a class
        /// registry and may be shared between runs, so a handler that remembers what it decided is a handler
        /// that can end somebody else's run.
        /// </summary>
        bool TryGetSkip(string taskCommandString, Configuration config, out string note);
    }
}