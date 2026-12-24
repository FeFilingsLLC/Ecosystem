using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ES.Central.Ui
{
    /// <summary>
    /// One routine, as a list sees it. Enough to decide whether to open it.
    ///
    /// <paramref name="Draft"/> is the manager's marker, not a guess: a routine written by an agent is a draft
    /// until the owner enables it, and a disabled routine the owner once ran is NOT a draft. The page keeps the
    /// two apart because they need different verbs — a draft is waiting for a decision, a disabled routine is not.
    /// <paramref name="Author"/> is audit only (who typed it), never a permission.
    /// </summary>
    /// ⚠️ <paramref name="Groups"/> are the MANAGER's group names (AddToGroup/RemoveFromGroup), not a
    /// convention the page invented. A routine may be in several, and a routine in none is simply ungrouped —
    /// which is every routine written before grouping existed, and must keep rendering as it always has.
    public sealed record RoutineRow(string Id, string Name, string Description, bool Enabled,
                                    string TriggerMode, bool LastRunSuccess, List<string> LastRunMessages,
                                    int TaskCount, string Cron, string NextRun, bool Draft = false,
                                    string Author = "", List<string> Groups = null);

    /// <summary>
    /// One group, as the manager stores it: a name and the routines filed under it.
    /// </summary>
    public sealed record RoutineGroupRow(string Name, List<string> RoutineIds);

    /// <summary>One step of a routine. The parameters are shown as the engine stores them.</summary>
    public sealed record RoutineTaskRow(string TaskId, string Command);

    /// <summary>
    /// What the compiler made of a spec.
    ///
    /// <paramref name="Steps"/> is the compiled wiring — command and the parameter names it will carry — which is
    /// the only honest way to show "what would be stored" without the page re-implementing the compiler.
    /// </summary>
    public sealed record SpecResult(bool Ok, bool Saved, bool Created, string Id, string Timing,
                                    List<string> Errors, List<string> Warnings, List<string> Steps);

    /// <summary>One run. <paramref name="State"/> is the engine's own word: queued, running, waiting, done,
    /// failed or cancelled.</summary>
    public sealed record RoutineRunRow(string RunId, string RoutineId, string State, string Origin,
                                       string Created, string Started, string Finished, int StepIndex,
                                       List<string> Messages);

    /// <summary>
    /// One run, with everything the service kept: the message timeline the loop wrote (the last one is the
    /// reason it stopped), and the tape — the values that passed between steps, which is where the inputs a
    /// failed step actually saw live. <paramref name="Tape"/> is (key, value) in the order they were written.
    /// </summary>
    public sealed record RoutineRunDetailRow(string RunId, string RoutineId, string State, string Origin,
                                             string Created, string Started, string Finished, int StepIndex,
                                             List<string> Messages, List<(string Key, string Value)> Tape);

    /// <summary>
    /// The manager's own service-log lines for one run, or an honest note about why there are none.
    /// <paramref name="Found"/> false means the log could not answer — it must not be shown as "nothing logged".
    /// </summary>
    public sealed record RoutineRunLogRow(bool Found, List<string> Lines, string Note);

    /// <summary>
    /// A routine being edited.
    ///
    /// ⚠️ A CLASS WITH SETTABLE PROPERTIES, not a record: the editor mutates it in place and appends blank task
    /// rows, and init-only properties refuse both. Records are for rows a page only reads.
    /// </summary>
    public sealed class RoutineDraft
    {
        /// <summary>Empty for a routine that does not exist yet.</summary>
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public string TriggerMode { get; set; } = "schedule";
        public bool AllowConcurrent { get; set; }
        public string Cron { get; set; } = "";

        /// <summary>Runs allowed in flight at once when <see cref="AllowConcurrent"/> is set; 0 means 1.</summary>
        public int MaxConcurrent { get; set; }

        /// <summary>
        /// Who to tell when a run FAILS — a target name from NotifyConfig.cfg, empty for nobody.
        ///
        /// ⚠️ CARRIED BY THE DRAFT EVEN THOUGH THE EDITOR DOES NOT EDIT IT YET. The manager replaces the whole
        /// definition on update, so a draft that dropped this field would silently switch a routine's failure
        /// notifications off. Same for MaxConcurrent.
        /// </summary>
        public string NotifyOnFail { get; set; } = "";

        /// <summary>
        /// The schedule's own bookkeeping and the last run's verdict.
        ///
        /// ⚠️ CARRIED, NOT EDITED. The manager replaces the definition on update, so a draft without these clears
        /// the next-run time (the scheduler then has nothing to fire) and resets the "last run failed" state the
        /// list shows. Found by the round-trip test, not by reading the code.
        /// </summary>
        public bool Repeats { get; set; } = true;

        public string LastRunTime { get; set; } = "";
        public string NextRunTime { get; set; } = "";
        public bool LastRunSuccess { get; set; } = true;
        public List<string> LastRunMessages { get; set; } = new();

        /// <summary>
        /// The manager's draft marker and who wrote it.
        ///
        /// ⚠️ CARRIED, NOT EDITED — the same rule that keeps NotifyOnFail and MaxConcurrent. The manager replaces
        /// the whole definition on update, so a console save that omitted these would promote an agent's draft
        /// to "live" without anyone deciding to, and lose the record of who wrote it.
        /// </summary>
        public bool Draft { get; set; }

        public string Author { get; set; } = "";

        /// <summary>
        /// Which groups this routine is filed under, as the manager stores them.
        ///
        /// ⚠️ CARRIED BY THE DRAFT AND EDITED HERE, because the grouping is the one field a person is meant to
        /// change from the console. But a save writes the WHOLE routine: a draft that did not carry these
        /// would unfile the routine on every save, which is the same mistake NotifyOnFail and MaxConcurrent
        /// already taught this file.
        /// </summary>
        public List<string> Groups { get; set; } = new();

        public List<RoutineTaskDraft> Tasks { get; set; } = new();

        /// <summary>
        /// True for a routine that does not exist yet.
        ///
        /// ⚠️ A FLAG, NOT `Id == ""`. CreateRoutine refuses an empty id, so a new draft is given one before it is
        /// saved — and a computed IsNew then says "editing" for a routine that has never existed. That is exactly
        /// how the first version of this page ended up showing "Edit" on /routines/new.
        /// </summary>
        public bool IsNew { get; set; }
    }

    public sealed class RoutineTaskDraft
    {
        public string TaskId { get; set; } = "";
        public string Command { get; set; } = "";
        public List<RoutineParameter> Parameters { get; set; } = new();
    }

    public sealed class RoutineParameter
    {
        public string Key { get; set; } = "";
        public string Value { get; set; } = "";
    }

    /// <summary>
    /// Everything the routines pages ask of a host.
    ///
    /// ⚠️ TASKS AND RUNS ARE FETCHED SEPARATELY, mirroring the service. The engine's GetRoutine returns the
    /// definition; the runs live in a separate list. A host that bundled them would re-read the run list every
    /// time a name changed.
    ///
    /// ⚠️ The list carries the LAST RUN's verdict rather than leaving the page to work it out: the routine message
    /// has `lastrunsuccess` and `lastrunmessages` from the engine, and a page that re-derived them from the run
    /// list would disagree with the engine whenever the run list is truncated by its limit.
    /// </summary>
    public interface IRoutineHost
    {
        Task<List<RoutineRow>> ListAsync();

        Task<RoutineRow> GetAsync(string id);

        Task<List<RoutineTaskRow>> TasksAsync(string id);

        /// <summary>
        /// Where the manager this page is driving actually lives, host:port.
        ///
        /// ⚠️ It matters for the one diagnostic that is NOT the manager's own data: the service log. The journal
        /// on THIS box is only the right log if the manager runs here; on a remote manager the page must say it
        /// cannot read that box's journal rather than show a local log with none of its runs in it.
        /// </summary>
        string Endpoint { get; }

        /// <summary>Recent runs, newest first. The engine keeps the ordering.</summary>
        Task<List<RoutineRunRow>> RunsAsync(int limit = 50);

        /// <summary>
        /// One run with its messages and tape. ⚠️ Read on demand, not with the list: a tape carries whole
        /// command outputs, so a page that loaded fifty of them would spend seconds talking to the manager
        /// to render what fits on one screen.
        /// </summary>
        Task<RoutineRunDetailRow> GetRunAsync(string runId);

        /// <summary>
        /// The service's own log lines mentioning this run — best effort, read on demand. On a manager that
        /// runs on another box this cannot read that box's journal and says so.
        /// </summary>
        Task<RoutineRunLogRow> RunLogAsync(string runId);

        /// <summary>
        /// Forget a run's record. ⚠️ A run in flight is refused by the manager, not stopped — the refusal is
        /// passed through in the manager's own words so the page can say "cancel it first".
        /// </summary>
        Task DeleteRunAsync(string runId);

        /// <summary>
        /// Delete the routine itself. ⚠️ Its run records are NOT deleted: they are the history of work that really
        /// happened, and they age out with the manager's retention. A run in flight makes the manager refuse.
        /// </summary>
        Task DeleteRoutineAsync(string id);

        /// <summary>
        /// The group names the manager knows about, each with the routines filed under it.
        ///
        /// ⚠️ From the SERVICE, not derived from the list rows. A console that worked the names out of the
        /// routines it happened to have would offer a different set of groups to every page and invent a name
        /// for a routine whose group has no other member left.
        /// </summary>
        Task<List<RoutineGroupRow>> GroupsAsync();

        /// <summary>
        /// File a routine under the groups named, or take it out of the ones named. The manager owns the
        /// names; a page cannot invent one here and expect the next page to see it.
        /// </summary>
        Task SetGroupsAsync(string id, List<string> groups, bool remove);

        Task<List<string>> HandlersAsync();

        Task TriggerAsync(string id);

        Task WakeAsync(string runId);

        Task CancelAsync(string runId);

        Task SetEnabledAsync(string id, bool enabled);

        /// <summary>The routine as an editable draft; null when there is no such routine.</summary>
        Task<RoutineDraft> DraftAsync(string id);

        /// <summary>
        /// Compile a spec through the manager's own compiler, and optionally save it as a draft.
        ///
        /// ⚠️ Not a second parser on this side. The skill, the HTTP surface and every console page must produce
        /// the same stored routine from the same intent, and the only way to keep that true is for one compiler
        /// to serve all three.
        /// </summary>
        Task<SpecResult> CompileAsync(string spec, bool save);

        /// <summary>
        /// Create when <see cref="RoutineDraft.IsNew"/>, update otherwise.
        ///
        /// ⚠️ The whole routine is written, not a patch. The manager replaces the definition, so a draft that
        /// dropped a task would delete it — which is why the editor loads the draft from the service first rather
        /// than building one from the list row.
        /// </summary>
        Task SaveAsync(RoutineDraft draft);

        Task DeleteAsync(string id);

        /// <summary>
        /// How many of the recent runs failed — the number on the Routines tab.
        ///
        /// ⚠️ A COUNT, not a boolean. "Something failed" on a tab bar is a dot you learn to ignore; "3" is a number
        /// that has to be dealt with. Counted over the same limited window the page shows, so the badge cannot
        /// claim more than the page can explain.
        /// </summary>
        Task<int> FailedCountAsync(int limit = 50);
    }
}
