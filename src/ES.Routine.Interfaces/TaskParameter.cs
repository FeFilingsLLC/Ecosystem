using System;

namespace ES.Routine.Interfaces
{
    /// <summary>Which way a value travels: something the author fills in, or something the step writes.</summary>
    public enum TaskParameterDirection
    {
        In,
        Out
    }

    /// <summary>
    /// What KIND of value an input takes, which is also what the console should draw for it.
    ///
    /// ⚠️ The whole point is the middle of this list: a value with a known set of answers is never drawn as a
    /// text box somebody can misspell. `AgentId=frontdesk` used to save cleanly and fail at 07:00 the next
    /// morning, in a run whose message did not mention the typo.
    /// </summary>
    public enum TaskParameterKind
    {
        /// <summary>Free text — a prompt, a message. The only kind that can be anything.</summary>
        Text,

        /// <summary>A value from a set the handler's config file holds, so the set can change without a redeploy.</summary>
        Choice,

        /// <summary>A value naming something that exists in the estate — an agent, a routine, a model, a skill.</summary>
        Reference,

        /// <summary>
        /// ⚠️ The name of ANOTHER value on the run's tape — the kind that makes a routine feel like magic to
        /// write and impossible to remember. The console can compute what is in scope at the step, so it is
        /// drawn as a list of names rather than typed from memory.
        /// </summary>
        Keys,

        /// <summary>A number.</summary>
        Number,

        /// <summary>A number of seconds/minutes/hours/days — a duration.</summary>
        Duration,

        /// <summary>A moment in time, ISO 8601. Drawn as a date-and-time control rather than typed from memory.</summary>
        DateTime,

        /// <summary>A yes/no.</summary>
        Toggle
    }

    /// <summary>
    /// One parameter of one method of one task handler: everything a person — or a console — needs to know
    /// about a value, travelling WITH the value's name.
    ///
    /// ⚠️ Before this, a handler declared three bare name lists (`ParamsForCliArg` and friends), and every
    /// fact about what those names expected lived in the handler's C#. So the editor could not say what a
    /// value should look like, could not offer the options it knew about, and could not tell a choice from an
    /// open-ended prompt. Roger, 2026-10-01: *"difficult to keep track of what variables mean what and
    /// remembering what to manually enter when creating routines."*
    /// </summary>
    public class TaskParameter
    {
        #region Properties
        /// <summary>The name as it appears on the tape and in the routine.</summary>
        public string Name { get; set; }

        public TaskParameterDirection Direction { get; set; } = TaskParameterDirection.In;

        public bool Required { get; set; }

        public TaskParameterKind Kind { get; set; } = TaskParameterKind.Text;

        /// <summary>
        /// Where the options come from, for <see cref="TaskParameterKind.Choice"/> and
        /// <see cref="TaskParameterKind.Reference"/>:
        ///
        ///  - a Choice names a section of the handler-values config file, which the owner can edit without a
        ///    redeploy (e.g. `guardforms`);
        ///  - a Reference names a roster in the estate: `agents`, `routines`, `models`, `connections`,
        ///    `skills`, `tools`, `notifyTargets`, `hosts`.
        /// </summary>
        public string Source { get; set; }

        /// <summary>The line a person reads under the field. Say what to put here, not what the code does.</summary>
        public string Description { get; set; }

        /// <summary>The placeholder — a real example, because an example is worth a sentence.</summary>
        public string Example { get; set; }
        #endregion

        #region Factories
        /// <summary>An input the author must give.</summary>
        public static TaskParameter In(string name, string description, string example = null,
                                       TaskParameterKind kind = TaskParameterKind.Text, string source = null) =>
            new TaskParameter()
            {
                Name = name,
                Direction = TaskParameterDirection.In,
                Required = true,
                Kind = kind,
                Source = source,
                Description = description,
                Example = example
            };

        /// <summary>An input the author may give, or leave out.</summary>
        public static TaskParameter Optional(string name, string description, string example = null,
                                            TaskParameterKind kind = TaskParameterKind.Text, string source = null) =>
            new TaskParameter()
            {
                Name = name,
                Direction = TaskParameterDirection.In,
                Required = false,
                Kind = kind,
                Source = source,
                Description = description,
                Example = example
            };

        /// <summary>Something the step writes, which a later step can then use.</summary>
        public static TaskParameter Out(string name, string description = null) =>
            new TaskParameter()
            {
                Name = name,
                Direction = TaskParameterDirection.Out,
                Required = false,
                Kind = TaskParameterKind.Text,
                Description = description
            };
        #endregion
    }
}
