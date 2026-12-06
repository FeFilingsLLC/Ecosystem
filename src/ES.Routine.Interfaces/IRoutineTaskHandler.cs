using Fe.Proto.Config;
using System.Collections.Generic;

namespace ES.Routine.Interfaces
{
    /// <summary>
    /// One step of a routine: a command, the values it is given, and everything a person needs to know about
    /// those values.
    /// </summary>
    public interface IRoutineTaskHandler
    {
        #region Properties
        /// <summary>
        /// ID of the task command
        ///  This is the first arg in
        ///  the CLI command string
        /// </summary>
        string TaskCommandId { get; }

        /// <summary>
        /// Available second args for the
        ///  CLI command string
        /// </summary>
        IList<string> AvailableCliArgs { get; }

        /// <summary>
        /// Every parameter of every method, keyed by the second CLI arg — required inputs, optional inputs and
        /// outputs together, each carrying what KIND of value it takes and where its options come from.
        ///
        /// ⚠️ This replaces three parallel lists of bare names (`ParamsForCliArg`,
        /// `OptionalParamsForCliArg`, `OutputParamsForCliArg`). Those told a reader the NAME of a value and
        /// nothing else, so every fact about what to type lived in the handler's C#: the console could not say
        /// what a value should look like, could not offer the options it already knew about, and could not
        /// tell a closed set from an open-ended prompt. See <see cref="TaskParameter"/>.
        /// </summary>
        IDictionary<string, IList<TaskParameter>> ParametersForCliArg { get; }
        #endregion

        #region Methods
        /// <summary>
        /// Executes the task command string with the given parameters
        ///  and updates the configuration with any output parameters as needed
        /// </summary>
        bool ExecuteTask(string taskCommandString, Configuration config);
        #endregion
    }
}
