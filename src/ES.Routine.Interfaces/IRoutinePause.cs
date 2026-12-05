using Fe.Proto.Config;
using System;

namespace ES.Routine.Interfaces
{
    /// <summary>
    /// Implemented by a task handler whose work does not finish in one pass.
    ///
    /// A handler normally returns true when its step is done. A <c>Wait</c> step returns
    /// true having done nothing yet, and the run has to stop somewhere sensible and come
    /// back. After each successful step the runner asks the handler — if it implements
    /// this — whether the run should pause and when it should resume.
    ///
    /// This is deliberately separate from <see cref="IRoutineTaskHandler"/>: a handler
    /// that finishes immediately simply does not implement it, so nothing about the
    /// existing handlers changes.
    /// </summary>
    public interface IRoutinePause
    {
        /// <summary>
        /// Read the same parameters <c>ExecuteTask</c> just read and say when the run
        /// should start again.
        ///
        /// <b>This must be a pure function of the command string and the configuration.</b>
        /// Handlers are resolved from a class registry, so this instance may be shared
        /// across runs — remembering a decision in a field here would hand one run's
        /// horizon to another.
        /// </summary>
        /// <param name="taskCommandString">The step's command, e.g. "Wait For".</param>
        /// <param name="config">The values the step was given.</param>
        /// <param name="nowUtc">The current UTC time, so the handler does not read the clock twice.</param>
        /// <param name="resumeAtUtc">When the run should start again, in UTC.</param>
        /// <param name="note">One line for the run's history, saying why it parked.</param>
        /// <returns>False when this step does not ask for a pause.</returns>
        bool TryGetResumeAt(string taskCommandString, Configuration config, DateTime nowUtc, out DateTime resumeAtUtc, out string note);
    }
}