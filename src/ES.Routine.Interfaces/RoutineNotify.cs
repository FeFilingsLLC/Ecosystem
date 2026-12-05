namespace ES.Routine.Interfaces
{
    /// <summary>
    /// The NAMES of the Notify handler's protocol, kept in the one place every sender can see.
    ///
    /// ⚠️ WHY THEY ARE HERE AND NOT ON THE HANDLER. Three things send through that handler, and none of them
    /// may reference its type:
    ///
    ///   * a Guard — a step that stops a run is the LAST step that runs, so it cannot leave the telling to a
    ///     later Notify step and must do its own (see GuardTaskHandler);
    ///   * the notify-targets roster, which offers the same names to a console;
    ///   * the RUNNER, since 2026-10-09 — the one place every FAILURE passes through
    ///     (<c>Routine.notifyonfail</c>), and the only one that can see a step fail and never come back.
    ///
    /// The runner finds a handler by its command id and speaks its tape, the way it does for every step; naming
    /// the keys once, here, is what keeps all three senders in step with the handler that reads them.
    /// </summary>
    public static class RoutineNotify
    {
        /// <summary>The Notify handler's command id — what the runner looks it up by, as data and not as a type.</summary>
        public const string COMMAND_ID = "Notify";

        /// <summary>The sub-command that sends. Read from the command string, not from the tape.</summary>
        public const string SEND_ARG = "Send";

        /// <summary>Who to tell: a target NAME, never an address.</summary>
        public const string TARGET_PARAM = "NotifyTarget";

        /// <summary>What to tell them.</summary>
        public const string MESSAGE_PARAM = "Message";
    }
}