using ES.Routine.GitHubAuth;
using ES.Routine.Interfaces;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace ES.Routine.TaskHandlers.Git
{
    /// <summary>
    /// Working-tree git for routines — the half the old handler never had.
    ///
    /// The handler this replaces was a GitHub METADATA reader: it called the commits API with an API key
    /// and put the JSON on the tape. It never touched a checkout, so no routine could fetch, reset or
    /// pull anything, and the key it wanted was a credential in a config file for a job a local clone can
    /// answer for free. This is a rebuild, not a patch.
    ///
    /// <code>
    /// Git Status   RepoRoot=~/repos/FeFilings
    /// Git Sync     RepoRoot=~/repos/FeFilings
    /// Git Reset    Repos=SB        Force=Yes
    /// Git History  Repo=SB         HistoryCount=5
    /// </code>
    ///
    /// ⚠️ <b>The rule the whole handler is built around: a repository that holds somebody's work is never
    /// touched.</b> <c>Sync</c> takes the remote only where taking it cannot lose anything — no changed
    /// paths AND no unpushed commits (see <see cref="GitRepoState.SafeToFastForward"/>). Everything else is
    /// NAMED and left alone, because the decision to keep or discard that work belongs to a person or an
    /// agent, not to a housekeeping step at 05:00. A repository left half-way through a merge or a rebase
    /// lands on the same side of that line for free: git reports its unmerged entries as changed paths.
    ///
    /// ⚠️ <b>The unpushed-commit case is the one that would have bitten.</b> A tree with commits the remote
    /// has never seen is CLEAN to <c>git status</c> — so a naive "clean, therefore reset to origin" step
    /// silently destroys exactly the work it was meant to protect. That is why <c>ahead</c> is its own
    /// verdict here rather than part of "clean".
    ///
    /// ⚠️ <b><c>Sync</c> ends the run itself when there is nothing to escalate</b> (it implements
    /// <see cref="IRoutineSkip"/>), which is what lets one routine be both halves: the mechanical
    /// fast-forward runs every morning, and the agent step after it only exists on the mornings a
    /// repository actually needs a decision. A run that pulled six repositories and escalated nothing is
    /// <c>skipped</c>, with a sentence saying what it pulled — not <c>done</c>, and not a model call
    /// rediscovering that everything was fine.
    ///
    /// ⚠️ Run as the routine manager's own user, so the credential it needs is that user's: on the engine host,
    /// <c>~/.secrets/git-askpass.sh</c>, named in this handler's config by PATH (a path is not a secret).
    /// <c>GIT_TERMINAL_PROMPT=0</c> is set on every call so a missing credential fails the step instead of
    /// hanging a run until somebody notices.
    /// </summary>
    public class GitTaskHandler : IRoutineTaskHandler, IRoutineSkip
    {
        #region Constants
        /// <summary>
        /// The first word of the command.
        ///
        /// ⚠️ It was <c>GitTaskHandler</c> (the class name, via <c>nameof</c>), which read as a leaked
        /// identifier in every routine that used it. It is <c>Git</c> now — safe to change only because
        /// the routine store was empty when this landed, and a step naming the old id would fail loudly
        /// with "No handler found for task" rather than quietly doing nothing.
        /// </summary>
        const string TASK_COMMAND_ID = "Git";

        const string STATUS_CLI_ARG = "Status";
        const string SYNC_CLI_ARG = "Sync";
        const string RESET_CLI_ARG = "Reset";
        const string HISTORY_CLI_ARG = "History";
        const string SYNC_MAIN_CLI_ARG = "SyncMain";
        const string CHECKOUT_CLI_ARG = "Checkout";
        const string COMMIT_CLI_ARG = "Commit";
        const string PUSH_CLI_ARG = "Push";
        const string CHANGED_CLI_ARG = "ChangedPaths";
        const string WORKTREE_REMOVE_CLI_ARG = "WorktreeRemove";

        const string REPO_ROOT_PARAM = "RepoRoot";
        const string REPOS_PARAM = "Repos";
        const string REPO_PARAM = "Repo";
        const string FORCE_PARAM = "Force";
        const string HISTORY_COUNT_PARAM = "HistoryCount";
        const string BRANCH_PARAM = "Branch";
        const string START_POINT_PARAM = "StartPoint";
        const string FETCH_REF_PARAM = "FetchRef";
        const string WORKTREE_PARAM = "Worktree";
        const string WORKTREE_ROOT_PARAM = "WorktreeRoot";
        const string WORKTREE_PATH_PARAM = "WorktreePath";
        const string REPO_PATH_PARAM = "RepoPath";
        const string MESSAGE_PARAM = "Message";
        const string GITHUB_REPO_PARAM = "GitHubRepo";

        const string REPOS_DIRTY_PARAM = "ReposDirty";
        const string REPOS_AHEAD_PARAM = "ReposAhead";
        const string REPOS_BEHIND_PARAM = "ReposBehind";
        const string REPOS_PULLED_PARAM = "ReposPulled";
        const string REPOS_RESET_PARAM = "ReposReset";
        const string REPOS_FAILED_PARAM = "ReposFailed";
        const string REPOS_DECISION_PARAM = "ReposNeedingDecision";
        const string REPO_REPORT_PARAM = "RepoReport";
        const string REPO_COUNT_PARAM = "RepoCount";
        const string SYNC_NOTE_PARAM = "SyncNote";
        const string HISTORY_OUTPUT_PARAM = "HistoryOutput";
        const string REPO_HEAD_PARAM = "RepoHead";
        const string BRANCH_NAME_PARAM = "BranchName";
        const string COMMIT_SHA_PARAM = "CommitSha";
        const string PUSHED_BRANCH_PARAM = "PushedBranch";
        const string CHANGED_PATHS_PARAM = "ChangedPaths";
        const string CHANGED_COUNT_PARAM = "ChangedCount";

        /// <summary>Where a handler leaves the reason for its own failure. The runner reads this when a
        /// step returns false, and only from the step that failed.</summary>
        const string RUN_MESSAGE_PARAM = "RunMessage";

        const string CFG_FILE_NAME = "GitTaskHandlerConfig.cfg";

        const string DEFAULT_REPO_ROOT = "repos/FeFilings";
        const int DEFAULT_TIMEOUT_SECONDS = 120;
        const int DEFAULT_HISTORY_COUNT = 10;
        #endregion

        #region Members
        Dictionary<string, IList<TaskParameter>> _parametersForCliArg = new Dictionary<string, IList<TaskParameter>>()
        {
            { STATUS_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.Optional(REPO_ROOT_PARAM, "The directory the repositories live in. Leave "
                        + "empty for the handler's configured default.", "repos/FeFilings"),
                    TaskParameter.Optional(REPOS_PARAM, "Which repositories to look at: names under the root, "
                        + "or absolute paths, comma-separated. Leave empty for every repository under the root.",
                        "SB,CyborgAge"),

                    TaskParameter.Out(REPOS_DIRTY_PARAM, "The repositories holding changes git reports as "
                        + "uncommitted — the ones that need a decision."),
                    TaskParameter.Out(REPOS_AHEAD_PARAM, "The repositories with commits the remote has never "
                        + "seen. Separate from the changed ones, and just as much somebody's work."),
                    TaskParameter.Out(REPOS_BEHIND_PARAM, "The repositories the remote is ahead of, as of the "
                        + "LAST fetch. Status does not fetch — Sync does."),
                    TaskParameter.Out(REPO_REPORT_PARAM, "One line per repository, for a digest or a message."),
                    TaskParameter.Out(REPO_COUNT_PARAM, "How many repositories were looked at.")
                }
            },
            { SYNC_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.Optional(REPO_ROOT_PARAM, "The directory the repositories live in. Leave "
                        + "empty for the handler's configured default.", "repos/FeFilings"),
                    TaskParameter.Optional(REPOS_PARAM, "Which repositories to sync: names under the root, or "
                        + "absolute paths, comma-separated. Leave empty for every repository under the root.",
                        "SB,CyborgAge"),

                    TaskParameter.Out(REPOS_PULLED_PARAM, "The repositories that were fast-forwarded to the "
                        + "remote, named with the commit they moved to."),
                    TaskParameter.Out(REPOS_DIRTY_PARAM, "The repositories LEFT ALONE because they hold "
                        + "uncommitted changes."),
                    TaskParameter.Out(REPOS_AHEAD_PARAM, "The repositories LEFT ALONE because they hold "
                        + "commits the remote has never seen."),
                    TaskParameter.Out(REPOS_FAILED_PARAM, "The repositories git could not read or fetch. A "
                        + "non-empty value here FAILS the run — an unreachable repository is a finding, not "
                        + "a quiet skip."),
                    TaskParameter.Out(REPOS_DECISION_PARAM, "Everything left alone that needs a person or an "
                        + "agent to decide: changes, unpushed commits, or both. ⚠️ When this is empty the "
                        + "rest of the run is SKIPPED, which is how a Sync step and an agent step share one "
                        + "routine."),
                    TaskParameter.Out(SYNC_NOTE_PARAM, "The sentence the run's history shows when Sync ends "
                        + "the run: what was pulled, and why nothing needed a decision."),
                    TaskParameter.Out(REPO_REPORT_PARAM, "One line per repository, for a digest or a message.")
                }
            },
            { RESET_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(REPOS_PARAM, "Which repositories to discard local changes in: names under "
                        + "the root, or absolute paths, comma-separated. ⚠️ Required, and deliberately not "
                        + "\"everything\": a discard is never all repositories by accident.", "SB"),
                    TaskParameter.Optional(FORCE_PARAM, "Yes to discard a repository that HOLDS WORK "
                        + "(uncommitted changes or unpushed commits). Without it such a repository is refused "
                        + "and named. This is the switch that makes the discard yours.", "No",
                        TaskParameterKind.Toggle),
                    TaskParameter.Optional(REPO_ROOT_PARAM, "The directory the repositories live in. Leave "
                        + "empty for the handler's configured default.", "repos/FeFilings"),

                    TaskParameter.Out(REPOS_RESET_PARAM, "The repositories discarded, named with the commit "
                        + "they were taken back to."),
                    TaskParameter.Out(REPOS_FAILED_PARAM, "The repositories refused or unreadable."),
                    TaskParameter.Out(REPO_REPORT_PARAM, "One line per repository, for a digest or a message "
                        + ". Note that untracked files SURVIVE a reset and are named here — removing those is "
                        + "git clean, which this handler deliberately does not do.")
                }
            },
            { HISTORY_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(REPO_PARAM, "The repository to read: a name under the root, or an "
                        + "absolute path.", "SB"),
                    TaskParameter.Optional(HISTORY_COUNT_PARAM, "How many commits to read.", "10",
                        TaskParameterKind.Number),
                    TaskParameter.Optional(REPO_ROOT_PARAM, "The directory the repositories live in. Leave "
                        + "empty for the handler's configured default.", "repos/FeFilings"),

                    TaskParameter.Out(HISTORY_OUTPUT_PARAM, "The commits, newest first, one per line as "
                        + "hash|date|subject — which is what a Change Watch can watch without a GitHub "
                        + "API key in a config file. (The separators carry no spaces on purpose: the "
                        + "argument string is space-split before git ever sees them.)")
                }
            },
            { SYNC_MAIN_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(REPO_PARAM, "The repository to bring to origin/main: a name under "
                        + "the root, or an absolute path.", "/home/agent/repos/Ecosystem"),
                    TaskParameter.Optional(REPO_ROOT_PARAM, "The directory the repositories live in. Leave "
                        + "empty for the handler's configured default.", "/home/agent/repos"),
                    TaskParameter.Optional(FORCE_PARAM, "Yes to discard local work and untracked files "
                        + "before checking out main. Without it a dirty repository is refused.", "No",
                        TaskParameterKind.Toggle),

                    TaskParameter.Out(REPO_HEAD_PARAM, "The commit main now points at."),
                    TaskParameter.Out(SYNC_NOTE_PARAM, "What SyncMain did.")
                }
            },
            { CHECKOUT_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(REPO_PARAM, "The repository to check out the branch in.", "/home/agent/repos/Ecosystem"),
                    TaskParameter.In(BRANCH_PARAM, "The branch to create or reset.", "agent/issue-56"),
                    TaskParameter.Optional(START_POINT_PARAM, "The starting revision. auto uses origin/<branch> when it exists, else origin/main.", "origin/main"),
                    TaskParameter.Optional(FETCH_REF_PARAM, "An extra ref to fetch from origin before checkout, e.g. pull/60/head.", ""),
                    TaskParameter.Optional(REPO_ROOT_PARAM, "The directory the repositories live in.", "/home/agent/repos"),
                    TaskParameter.Optional(WORKTREE_PARAM, "Yes to create an isolated git worktree for this run instead of checking out in the shared repository.", "No", TaskParameterKind.Toggle),
                    TaskParameter.Optional(WORKTREE_ROOT_PARAM, "Directory for per-run worktrees. Leave empty for <parent of repo>/.worktrees.", ""),
                    TaskParameter.Optional(FORCE_PARAM, "Yes to discard local work before checkout.", "No", TaskParameterKind.Toggle),

                    TaskParameter.Out(BRANCH_NAME_PARAM, "The branch checked out."),
                    TaskParameter.Out(REPO_HEAD_PARAM, "The commit the branch starts at."),
                    TaskParameter.Out(REPO_PATH_PARAM, "The working tree path: the worktree when Worktree=Yes, else the repository path.")
                }
            },
            { WORKTREE_REMOVE_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(REPO_PARAM, "The primary repository that owns the worktree.", "/home/agent/repos/Ecosystem"),
                    TaskParameter.In(WORKTREE_PATH_PARAM, "The per-run worktree path to remove.", "/home/agent/repos/.worktrees/run-id/Ecosystem"),
                    TaskParameter.Optional(REPO_ROOT_PARAM, "The directory the repositories live in.", "/home/agent/repos")
                }
            },
            { COMMIT_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(REPO_PARAM, "The repository to commit in.", "/home/agent/repos/Ecosystem"),
                    TaskParameter.In(MESSAGE_PARAM, "The commit message.", "fix: address issue #56"),
                    TaskParameter.Optional(REPO_ROOT_PARAM, "The directory the repositories live in.", "/home/agent/repos"),

                    TaskParameter.Out(COMMIT_SHA_PARAM, "The new commit SHA.")
                }
            },
            { PUSH_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(REPO_PARAM, "The repository to push from.", "/home/agent/repos/Ecosystem"),
                    TaskParameter.In(BRANCH_PARAM, "The branch to push to origin.", "agent/issue-56"),
                    TaskParameter.Optional(GITHUB_REPO_PARAM, "The owner/repo slug to push to; empty uses the configured GitHubSlug.", "FeFilingsLLC/Ecosystem"),
                    TaskParameter.Optional(REPO_ROOT_PARAM, "The directory the repositories live in.", "/home/agent/repos"),

                    TaskParameter.Out(PUSHED_BRANCH_PARAM, "The branch pushed to origin.")
                }
            },
            { CHANGED_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(REPO_PARAM, "The repository to inspect.", "/home/agent/repos/Ecosystem"),
                    TaskParameter.Optional(REPO_ROOT_PARAM, "The directory the repositories live in.", "/home/agent/repos"),

                    TaskParameter.Out(CHANGED_PATHS_PARAM, "Changed paths, one per line."),
                    TaskParameter.Out(CHANGED_COUNT_PARAM, "How many changed paths there are.")
                }
            }
        };
        #endregion

        #region Properties
        public string TaskCommandId
        {
            get { return TASK_COMMAND_ID; }
        }

        public IList<string> AvailableCliArgs
        {
            get { return new List<string>() { STATUS_CLI_ARG, SYNC_CLI_ARG, RESET_CLI_ARG, HISTORY_CLI_ARG, SYNC_MAIN_CLI_ARG, CHECKOUT_CLI_ARG, COMMIT_CLI_ARG, PUSH_CLI_ARG, CHANGED_CLI_ARG, WORKTREE_REMOVE_CLI_ARG }; }
        }

        public IDictionary<string, IList<TaskParameter>> ParametersForCliArg
        {
            get { return _parametersForCliArg; }
        }
        #endregion

        #region Task
        public bool ExecuteTask(string taskCommandString, Configuration config)
        {
            if (string.IsNullOrEmpty(taskCommandString))
            {
                Logging.Error("Task command string is null or empty for " + TASK_COMMAND_ID + ".");

                return false;
            }

            try
            {
                string method = Method(taskCommandString);

                switch (method.ToUpperInvariant())
                {
                    case "STATUS":
                        return DoStatus(config);
                    case "SYNC":
                        return DoSync(config);
                    case "RESET":
                        return DoReset(config);
                    case "HISTORY":
                        return DoHistory(config);
                    case "SYNCMAIN":
                        return DoSyncMain(config);
                    case "CHECKOUT":
                        return DoCheckout(config);
                    case "COMMIT":
                        return DoCommit(config);
                    case "PUSH":
                        return DoPush(config);
                    case "CHANGEDPATHS":
                        return DoChangedPaths(config);
                    case "WORKTREEREMOVE":
                        return DoWorktreeRemove(config);
                    default:
                        return Fail(config, "Unknown task command [" + method + "] for " + TASK_COMMAND_ID
                                            + ". This handler implements: " + string.Join(", ", AvailableCliArgs) + ".");
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to execute " + TASK_COMMAND_ID + " task command " + taskCommandString, exc);

                return false;
            }
        }
        #endregion

        #region Verbs
        /// <summary>
        /// What the repositories look like, touching nothing — the safe read an owner can point at any hour.
        ///
        /// ⚠️ It does NOT fetch. "Behind" is therefore as of the last fetch, and the parameter descriptions
        /// say so: a Status that quietly reached the network would be a read with a side effect and a
        /// timeout to explain, and Sync is the step that is allowed to do that.
        /// </summary>
        private bool DoStatus(Configuration config)
        {
            List<GitRepo> repos;

            if (!TryResolveRepos(config, out repos, out string error))
                return Fail(config, error);

            List<string> dirty = new List<string>();
            List<string> ahead = new List<string>();
            List<string> behind = new List<string>();
            List<string> report = new List<string>();

            foreach (GitRepo repo in repos)
            {
                GitRepoState state = ReadState(repo);

                report.Add(state.Describe());

                if (state.HasChanges)
                    dirty.Add(state.Name);

                if (state.HasUnpushedCommits)
                    ahead.Add(state.Name);

                if (state.Behind > 0)
                    behind.Add(state.Name);
            }

            SetTapeValue(config, REPOS_DIRTY_PARAM, string.Join(", ", dirty));
            SetTapeValue(config, REPOS_AHEAD_PARAM, string.Join(", ", ahead));
            SetTapeValue(config, REPOS_BEHIND_PARAM, string.Join(", ", behind));
            SetTapeValue(config, REPO_REPORT_PARAM, string.Join("\n", report));
            SetTapeValue(config, REPO_COUNT_PARAM, repos.Count.ToString());

            Logging.Info(TASK_COMMAND_ID + " " + STATUS_CLI_ARG + ": " + repos.Count + " repository/ies read — "
                         + dirty.Count + " changed, " + ahead.Count + " with unpushed commits, "
                         + behind.Count + " behind as of the last fetch.");

            // A Status that finds work is a Status that worked. It changes nothing, so it cannot fail on
            // what it found.
            return true;
        }

        /// <summary>
        /// Take the remote wherever taking it cannot lose anything, and NAME everything else.
        ///
        /// This is the mechanical half of a repository housekeeping routine. It fetches, fast-forwards the
        /// repositories that are safe, and leaves every repository holding work exactly as it found it —
        /// then, if nothing needs a decision, ends the run itself so the agent step after it never starts.
        /// </summary>
        private bool DoSync(Configuration config)
        {
            List<GitRepo> repos;

            if (!TryResolveRepos(config, out repos, out string error))
                return Fail(config, error);

            if (!TryLoadConfig(out GitConfig cfg))
            {
                // Not a failure: a missing config has defaults, and a handler that refuses to work without
                // a file nobody wrote yet is a handler nobody can use. Say so, then carry on.
                Logging.Warn(TASK_COMMAND_ID + " " + SYNC_CLI_ARG + ": no config file; using defaults.");
            }

            List<string> pulled = new List<string>();
            List<string> dirty = new List<string>();
            List<string> ahead = new List<string>();
            List<string> failed = new List<string>();
            List<string> decision = new List<string>();
            List<string> report = new List<string>();

            foreach (GitRepo repo in repos)
            {
                string fetchOutput;
                string fetchError;
                int fetchExit;

                if (!TryGit(repo.Path, "fetch --prune", cfg, out fetchOutput, out fetchError, out fetchExit)
                    || fetchExit != 0)
                {
                    // ⚠️ A repository nobody could reach is a FINDING, not a quiet skip: it is exactly the
                    // case where "we synced everything" would be a lie told by a green report.
                    failed.Add(repo.Name);
                    report.Add(repo.Name + ": FETCH FAILED — " + Trim(fetchError, 160));

                    Logging.Error(TASK_COMMAND_ID + " " + SYNC_CLI_ARG + ": fetch failed for " + repo.Path
                                  + " — " + Trim(fetchError, 300));

                    continue;
                }

                GitRepoState state = ReadState(repo);

                if (!state.Readable)
                {
                    failed.Add(repo.Name);
                    report.Add(state.Describe());

                    continue;
                }

                if (state.HasChanges)
                    dirty.Add(state.Name);

                if (state.HasUnpushedCommits)
                    ahead.Add(state.Name);

                // ⚠️ ONE gate, and it is the same rule the parser states in words: take the remote only where
                // taking it cannot lose anything. A tree with changed paths, a tree whose only work is
                // unpushed commits, and a tree tracking no upstream all land here — named and left exactly as
                // they were. Reading the rule from one place is what keeps the report and the guard from
                // drifting apart.
                if (!state.SafeToFastForward)
                {
                    decision.Add(state.Name);
                    report.Add(state.Describe());

                    Logging.Warn(TASK_COMMAND_ID + " " + SYNC_CLI_ARG + ": " + repo.Name
                                 + " holds work (" + state.Verdict + ") — left exactly as it was.");

                    continue;
                }

                string mergeOutput;
                string mergeError;
                int mergeExit;

                if (!TryGit(repo.Path, "merge --ff-only @{u}", cfg, out mergeOutput, out mergeError, out mergeExit)
                    || mergeExit != 0)
                {
                    // ⚠️ Not discarded and not forced: a fast-forward that cannot happen (a diverged
                    // branch) is a decision, and the work stays where it is.
                    decision.Add(state.Name);
                    report.Add(repo.Name + ": could not fast-forward — " + Trim(mergeError, 160));
                    report.Add(state.Describe());

                    Logging.Warn(TASK_COMMAND_ID + " " + SYNC_CLI_ARG + ": " + repo.Name
                                 + " could not fast-forward (" + Trim(mergeError, 200) + ") — left alone.");

                    continue;
                }

                if (state.Behind > 0)
                {
                    string at = Trim(mergeOutput, 120);

                    pulled.Add(repo.Name + " (" + at + ")");
                    report.Add(repo.Name + ": pulled " + state.Behind + " commit(s) — " + at);

                    Logging.Info(TASK_COMMAND_ID + " " + SYNC_CLI_ARG + ": pulled " + state.Behind
                                 + " commit(s) into " + repo.Name + ".");
                }
                else
                {
                    report.Add(state.Describe());
                }
            }

            SetTapeValue(config, REPOS_PULLED_PARAM, string.Join(", ", pulled));
            SetTapeValue(config, REPOS_DIRTY_PARAM, string.Join(", ", dirty));
            SetTapeValue(config, REPOS_AHEAD_PARAM, string.Join(", ", ahead));
            SetTapeValue(config, REPOS_FAILED_PARAM, string.Join(", ", failed));
            SetTapeValue(config, REPOS_DECISION_PARAM, string.Join(", ", decision));
            SetTapeValue(config, REPO_REPORT_PARAM, string.Join("\n", report));

            string note = "Synced " + repos.Count + " repository/ies: " + pulled.Count + " fast-forwarded, "
                          + (repos.Count - pulled.Count) + " already level or otherwise untouched, "
                          + decision.Count + " left for a decision";

            if (decision.Count > 0)
                note += " (" + string.Join(", ", decision) + ")";

            note += ". " + (failed.Count == 0 ? "Every repository was reachable."
                                              : failed.Count + " could NOT be read or fetched.");

            SetTapeValue(config, SYNC_NOTE_PARAM, note);

            if (failed.Count > 0)
            {
                // The reason travels under RunMessage, which is where the runner looks for it.
                return Fail(config, "Could not read or fetch: " + string.Join(", ", failed)
                                    + ". Nothing was changed in those repositories.");
            }

            Logging.Info(TASK_COMMAND_ID + " " + SYNC_CLI_ARG + ": " + note);

            return true;
        }

        /// <summary>
        /// Discard local work and take the remote — the deliberate, one-repository-at-a-time verb.
        ///
        /// ⚠️ A repository HOLDING WORK is refused unless <c>Force=Yes</c>, and the refusal names it. That
        /// is the whole design of this verb: the dangerous action is available, deliberately, by name and
        /// by switch, and never as a side effect of housekeeping.
        ///
        /// ⚠️ Untracked files SURVIVE (<c>git reset --hard</c> does not remove them) and are named in the
        /// report, because a person who asked for a discard and still sees a file is owed the reason.
        /// </summary>
        private bool DoReset(Configuration config)
        {
            List<GitRepo> repos;

            if (!TryResolveRepos(config, out repos, out string error))
                return Fail(config, error);

            if (!TryLoadConfig(out GitConfig cfg))
                Logging.Warn(TASK_COMMAND_ID + " " + RESET_CLI_ARG + ": no config file; using defaults.");

            bool force = IsYes(ReadValue(config, FORCE_PARAM));

            List<string> reset = new List<string>();
            List<string> refused = new List<string>();
            List<string> failed = new List<string>();
            List<string> report = new List<string>();

            foreach (GitRepo repo in repos)
            {
                GitRepoState state = ReadState(repo);

                if (!state.Readable)
                {
                    failed.Add(repo.Name);
                    report.Add(state.Describe());

                    continue;
                }

                if (state.HoldsWork && !force)
                {
                    refused.Add(repo.Name);
                    report.Add(repo.Name + ": REFUSED — holds work (" + state.Verdict
                               + "). Pass " + FORCE_PARAM + "=Yes to discard it deliberately.");

                    Logging.Warn(TASK_COMMAND_ID + " " + RESET_CLI_ARG + ": refusing to discard " + repo.Name
                                 + " (" + state.Verdict + ") without " + FORCE_PARAM + "=Yes.");

                    continue;
                }

                if (string.IsNullOrEmpty(state.Upstream))
                {
                    failed.Add(repo.Name);
                    report.Add(repo.Name + ": no upstream to reset to");

                    continue;
                }

                string fetchOutput;
                string fetchError;
                int fetchExit;

                if (!TryGit(repo.Path, "fetch --prune", cfg, out fetchOutput, out fetchError, out fetchExit)
                    || fetchExit != 0)
                {
                    failed.Add(repo.Name);
                    report.Add(repo.Name + ": FETCH FAILED — " + Trim(fetchError, 160));

                    continue;
                }

                string resetOutput;
                string resetError;
                int resetExit;

                if (!TryGit(repo.Path, "reset --hard @{u}", cfg, out resetOutput, out resetError, out resetExit)
                    || resetExit != 0)
                {
                    failed.Add(repo.Name);
                    report.Add(repo.Name + ": RESET FAILED — " + Trim(resetError, 160));

                    continue;
                }

                List<string> leftover = UntrackedFiles(repo, cfg);

                reset.Add(repo.Name);

                report.Add(repo.Name + ": discarded and taken back to " + Trim(resetOutput, 120)
                           + (leftover.Count == 0
                              ? string.Empty
                              : " — ⚠️ " + leftover.Count + " untracked file(s) SURVIVED a reset by design: "
                                + string.Join(", ", leftover)));

                Logging.Info(TASK_COMMAND_ID + " " + RESET_CLI_ARG + ": discarded local work in " + repo.Name
                             + " and reset to its upstream.");
            }

            // Refused and failed are both "not reset", and the parameter says so — but they are different
            // facts and the report keeps them apart.
            List<string> notReset = new List<string>(failed);
            notReset.AddRange(refused);

            SetTapeValue(config, REPOS_RESET_PARAM, string.Join(", ", reset));
            SetTapeValue(config, REPOS_FAILED_PARAM, string.Join(", ", notReset));
            SetTapeValue(config, REPO_REPORT_PARAM, string.Join("\n", report));

            if (refused.Count > 0 && !force)
            {
                return Fail(config, "Refused to discard " + string.Join(", ", refused)
                                    + " — those repositories hold work. Re-run with " + FORCE_PARAM
                                    + "=Yes if discarding it is what you mean.");
            }

            if (failed.Count > 0)
                return Fail(config, "Could not reset: " + string.Join(", ", failed) + ".");

            return true;
        }

        private bool DoSyncMain(Configuration config)
        {
            string named = (ReadValue(config, REPO_PARAM) ?? string.Empty).Trim();

            if (named.Length == 0)
                return Fail(config, $"{REPO_PARAM} is required and was empty — name the repository to sync to main.");

            if (!TryResolveOne(named, ReadValue(config, REPO_ROOT_PARAM), out GitRepo repo, out string error))
                return Fail(config, error);

            GitConfig cfg;

            if (!TryLoadConfig(out cfg))
                cfg = new GitConfig();

            GitRepoState state = ReadState(repo);

            if (!state.Readable)
                return Fail(config, repo.Name + " could not be read: " + state.Verdict);

            bool force = IsYes(ReadValue(config, FORCE_PARAM));

            if (state.HoldsWork && !force)
                return Fail(config, "Refused to discard " + repo.Name + " — it holds work (" + state.Verdict
                                    + "). Pass " + FORCE_PARAM + "=Yes to discard it deliberately.");

            string[][] commands =
            {
                new[] { "fetch --prune", "FETCH" },
                new[] { "checkout --force main", "CHECKOUT" },
                new[] { "reset --hard origin/main", "RESET" },
                new[] { "clean -fd", "CLEAN" }
            };

            foreach (string[] command in commands)
            {
                string output, gitError;
                int exit;

                if (!TryGit(repo.Path, command[0], cfg, out output, out gitError, out exit) || exit != 0)
                {
                    string detail = Trim(string.IsNullOrWhiteSpace(gitError) ? output : gitError, 240);

                    return Fail(config, repo.Name + ": " + command[1] + " FAILED — " + detail);
                }
            }

            string headOutput, headError;
            int headExit;

            if (!TryGit(repo.Path, "rev-parse --short HEAD", cfg, out headOutput, out headError, out headExit)
                || headExit != 0)
            {
                return Fail(config, repo.Name + ": could not read HEAD — " + Trim(headError, 200));
            }

            string head = headOutput.Trim();
            string note = repo.Name + " synced to origin/main at " + head;

            SetTapeValue(config, REPO_HEAD_PARAM, head);
            SetTapeValue(config, SYNC_NOTE_PARAM, note);

            Logging.Info(TASK_COMMAND_ID + " " + SYNC_MAIN_CLI_ARG + ": " + note);

            return true;
        }

        private bool DoCheckout(Configuration config)
        {
            string named = Substitute(config, ReadValue(config, REPO_PARAM));
            string branch = Substitute(config, ReadValue(config, BRANCH_PARAM));

            if (named.Length == 0)
                return Fail(config, $"{REPO_PARAM} is required and was empty.");

            if (!IsValidBranch(branch))
                return Fail(config, $"Branch [{branch}] is not a valid branch name.");

            if (!TryResolveOne(named, Substitute(config, ReadValue(config, REPO_ROOT_PARAM)), out GitRepo repo, out string error))
                return Fail(config, error);

            GitConfig cfg;
            if (!TryLoadConfig(out cfg))
                cfg = new GitConfig();

            GitRepoState state = ReadState(repo);
            if (!state.Readable)
                return Fail(config, repo.Name + " could not be read: " + state.Verdict);

            if (state.HoldsWork && !IsYes(ReadValue(config, FORCE_PARAM)))
                return Fail(config, "Refused to switch " + repo.Name + " — it holds work (" + state.Verdict
                                    + "). Pass " + FORCE_PARAM + "=Yes to discard it deliberately.");

            string startPoint = Substitute(config, ReadValue(config, START_POINT_PARAM));
            if (startPoint.Length == 0)
                startPoint = "origin/main";

            string fetchOut, fetchErr;
            int fetchExit;
            if (!TryGitArgs(repo.Path, cfg, null, new[] { "fetch", "--prune" }, out fetchOut, out fetchErr, out fetchExit) || fetchExit != 0)
                return Fail(config, repo.Name + ": FETCH FAILED — " + Trim(string.IsNullOrWhiteSpace(fetchErr) ? fetchOut : fetchErr, 240));

            string fetchRef = Substitute(config, ReadValue(config, FETCH_REF_PARAM));
            if (fetchRef.Length > 0)
            {
                if (!TryGitArgs(repo.Path, cfg, null, new[] { "fetch", "origin", fetchRef }, out fetchOut, out fetchErr, out fetchExit) || fetchExit != 0)
                    return Fail(config, repo.Name + ": FETCH REF FAILED — " + Trim(string.IsNullOrWhiteSpace(fetchErr) ? fetchOut : fetchErr, 240));
            }

            if (string.Equals(startPoint, "auto", StringComparison.OrdinalIgnoreCase))
            {
                string probeOut, probeErr;
                int probeExit;
                if (TryGitArgs(repo.Path, cfg, null, new[] { "rev-parse", "--verify", "--quiet", "refs/remotes/origin/" + branch }, out probeOut, out probeErr, out probeExit)
                    && probeExit == 0 && probeOut.Trim().Length > 0)
                    startPoint = "origin/" + branch;
                else
                    startPoint = "origin/main";
            }

            string checkOut = string.Empty, checkErr = string.Empty;
            int checkExit = 0;
            string repoPath = repo.Path;

            if (IsYes(ReadValue(config, WORKTREE_PARAM)))
            {
                string worktreeRoot = Substitute(config, ReadValue(config, WORKTREE_ROOT_PARAM)).Trim();
                if (worktreeRoot.Length == 0)
                {
                    string parent = Path.GetDirectoryName(repo.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    worktreeRoot = Path.Combine(string.IsNullOrEmpty(parent) ? repo.Path : parent, ".worktrees");
                }

                string runId = (ReadValue(config, "RunId") ?? string.Empty).Trim();
                if (runId.Length == 0)
                    runId = Guid.NewGuid().ToString("N");

                System.Text.StringBuilder safeRun = new System.Text.StringBuilder();
                foreach (char ch in runId)
                    safeRun.Append(char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '_');

                string worktreePath = Path.Combine(worktreeRoot, safeRun.ToString(), repo.Name);

                try
                {
                    Directory.CreateDirectory(worktreeRoot);
                }
                catch (Exception exc)
                {
                    return Fail(config, repo.Name + ": could not create worktree root " + worktreeRoot + " — " + exc.Message);
                }

                // Best-effort prune of worktrees whose directory was removed outside git.
                TryGitArgs(repo.Path, cfg, null, new[] { "worktree", "prune" }, out _, out _, out _);

                if (!TryGitArgs(repo.Path, cfg, null,
                        new[] { "worktree", "add", "--force", "-B", branch, worktreePath, startPoint },
                        out checkOut, out checkErr, out checkExit) || checkExit != 0)
                {
                    return Fail(config, repo.Name + ": WORKTREE CHECKOUT FAILED — "
                                        + Trim(string.IsNullOrWhiteSpace(checkErr) ? checkOut : checkErr, 240));
                }

                repoPath = worktreePath;
            }
            else if (!TryGitArgs(repo.Path, cfg, null, new[] { "checkout", "-B", branch, startPoint }, out checkOut, out checkErr, out checkExit) || checkExit != 0)
                return Fail(config, repo.Name + ": CHECKOUT FAILED — " + Trim(string.IsNullOrWhiteSpace(checkErr) ? checkOut : checkErr, 240));

            string headOut, headErr;
            int headExit;
            if (!TryGitArgs(repoPath, cfg, null, new[] { "rev-parse", "--short", "HEAD" }, out headOut, out headErr, out headExit) || headExit != 0)
                return Fail(config, repo.Name + ": could not read HEAD — " + Trim(headErr, 200));

            SetTapeValue(config, BRANCH_NAME_PARAM, branch);
            SetTapeValue(config, REPO_HEAD_PARAM, headOut.Trim());
            SetTapeValue(config, REPO_PATH_PARAM, repoPath);
            Logging.Info(TASK_COMMAND_ID + " " + CHECKOUT_CLI_ARG + ": " + repo.Name + " on " + branch + " at " + headOut.Trim()
                         + (string.Equals(repoPath, repo.Path, StringComparison.Ordinal) ? string.Empty : " (worktree " + repoPath + ")"));
            return true;
        }

        private bool DoWorktreeRemove(Configuration config)
        {
            string named = Substitute(config, ReadValue(config, REPO_PARAM));
            string worktreePath = Substitute(config, ReadValue(config, WORKTREE_PATH_PARAM)).Trim();

            if (named.Length == 0)
                return Fail(config, $"{REPO_PARAM} is required and was empty.");

            if (worktreePath.Length == 0)
                return Fail(config, $"{WORKTREE_PATH_PARAM} is required and was empty.");

            if (!TryResolveOne(named, Substitute(config, ReadValue(config, REPO_ROOT_PARAM)), out GitRepo repo, out string error))
                return Fail(config, error);

            GitConfig cfg;
            if (!TryLoadConfig(out cfg))
                cfg = new GitConfig();

            if (!Directory.Exists(worktreePath))
            {
                TryGitArgs(repo.Path, cfg, null, new[] { "worktree", "prune" }, out _, out _, out _);
                Logging.Info(TASK_COMMAND_ID + " " + WORKTREE_REMOVE_CLI_ARG + ": " + worktreePath + " already gone");
                return true;
            }

            if (!TryGitArgs(repo.Path, cfg, null, new[] { "worktree", "remove", "--force", worktreePath },
                    out string removeOut, out string removeErr, out int removeExit) || removeExit != 0)
            {
                return Fail(config, repo.Name + ": WORKTREE REMOVE FAILED — "
                                    + Trim(string.IsNullOrWhiteSpace(removeErr) ? removeOut : removeErr, 240));
            }

            try
            {
                if (Directory.Exists(worktreePath) && Directory.GetFileSystemEntries(worktreePath).Length == 0)
                    Directory.Delete(worktreePath);
            }
            catch (Exception exc)
            {
                Logging.Warn(TASK_COMMAND_ID + " " + WORKTREE_REMOVE_CLI_ARG + ": could not remove empty directory " + worktreePath + " — " + exc.Message);
            }

            Logging.Info(TASK_COMMAND_ID + " " + WORKTREE_REMOVE_CLI_ARG + ": removed " + worktreePath);
            return true;
        }

        private bool DoCommit(Configuration config)
        {
            string named = Substitute(config, ReadValue(config, REPO_PARAM));
            string message = Substitute(config, ReadValue(config, MESSAGE_PARAM));

            if (named.Length == 0)
                return Fail(config, $"{REPO_PARAM} is required and was empty.");

            if (string.IsNullOrWhiteSpace(message))
                return Fail(config, $"{MESSAGE_PARAM} is required and was empty.");

            if (!TryResolveOne(named, Substitute(config, ReadValue(config, REPO_ROOT_PARAM)), out GitRepo repo, out string error))
                return Fail(config, error);

            GitConfig cfg;
            if (!TryLoadConfig(out cfg))
                cfg = new GitConfig();

            string addOut, addErr;
            int addExit;
            if (!TryGitArgs(repo.Path, cfg, null, new[] { "add", "-A" }, out addOut, out addErr, out addExit) || addExit != 0)
                return Fail(config, repo.Name + ": ADD FAILED — " + Trim(string.IsNullOrWhiteSpace(addErr) ? addOut : addErr, 240));

            string diffOut, diffErr;
            int diffExit;
            if (!TryGitArgs(repo.Path, cfg, null, new[] { "diff", "--cached", "--quiet" }, out diffOut, out diffErr, out diffExit))
                return Fail(config, repo.Name + ": could not inspect staged changes — " + Trim(diffErr, 200));

            if (diffExit == 0)
                return Fail(config, repo.Name + ": no changes to commit.");

            if (diffExit != 1)
                return Fail(config, repo.Name + ": git diff --cached --quiet exited " + diffExit + " — " + Trim(diffErr, 200));

            string commitOut, commitErr;
            int commitExit;
            if (!TryGitArgs(repo.Path, cfg, null,
                    new[]
                    {
                        "-c", "user.name=EcosystemLander",
                        "-c", "user.email=ecosystemlander@users.noreply.github.com",
                        "commit", "-m", message
                    }, out commitOut, out commitErr, out commitExit) || commitExit != 0)
                return Fail(config, repo.Name + ": COMMIT FAILED — " + Trim(string.IsNullOrWhiteSpace(commitErr) ? commitOut : commitErr, 300));

            string shaOut, shaErr;
            int shaExit;
            if (!TryGitArgs(repo.Path, cfg, null, new[] { "rev-parse", "--short", "HEAD" }, out shaOut, out shaErr, out shaExit) || shaExit != 0)
                return Fail(config, repo.Name + ": could not read commit SHA — " + Trim(shaErr, 200));

            SetTapeValue(config, COMMIT_SHA_PARAM, shaOut.Trim());
            Logging.Info(TASK_COMMAND_ID + " " + COMMIT_CLI_ARG + ": " + repo.Name + " committed " + shaOut.Trim());
            return true;
        }

        private bool DoPush(Configuration config)
        {
            string named = Substitute(config, ReadValue(config, REPO_PARAM));
            string branch = Substitute(config, ReadValue(config, BRANCH_PARAM));

            if (named.Length == 0)
                return Fail(config, $"{REPO_PARAM} is required and was empty.");

            if (!IsValidBranch(branch))
                return Fail(config, $"Branch [{branch}] is not a valid branch name.");

            if (!TryResolveOne(named, Substitute(config, ReadValue(config, REPO_ROOT_PARAM)), out GitRepo repo, out string error))
                return Fail(config, error);

            GitConfig cfg;
            if (!TryLoadConfig(out cfg))
                cfg = new GitConfig();

            string slug = Substitute(config, ReadValue(config, GITHUB_REPO_PARAM));
            if (slug.Length == 0)
                slug = cfg.GitHubSlug;

            if (!IsValidSlug(slug))
                return Fail(config, $"GitHub repository slug [{slug}] is not valid; set GitHubRepo or GitHubSlug.");

            if (string.IsNullOrWhiteSpace(cfg.AppMetadataPath) || string.IsNullOrWhiteSpace(cfg.AppPrivateKeyPath))
                return Fail(config, "Git Push needs GitHub App metadata and private key configured (GitTaskHandlerConfig.cfg).");

            string token;
            try
            {
                token = GitHubAppAuth.GetInstallationToken(cfg.AppMetadataPath, cfg.AppPrivateKeyPath);
            }
            catch (Exception exc)
            {
                return Fail(config, "Could not mint a GitHub App token for push: " + exc.Message);
            }

            string askpass = Path.Combine(Path.GetTempPath(), "git-askpass-" + Guid.NewGuid().ToString("N") + ".sh");

            try
            {
                File.WriteAllText(askpass,
                    "#!/bin/sh\n"
                    + "case \"$1\" in\n"
                    + "  *Username*|*username*) echo x-access-token ;;\n"
                    + "  *) echo \"$ECOSYSTEM_GIT_TOKEN\" ;;\n"
                    + "esac\n");
                File.SetUnixFileMode(askpass, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

                var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "GIT_ASKPASS", askpass },
                    { "GIT_TERMINAL_PROMPT", "0" },
                    { "ECOSYSTEM_GIT_TOKEN", token }
                };

                string pushOut, pushErr;
                int pushExit;
                string url = "https://github.com/" + slug + ".git";
                if (!TryGitArgs(repo.Path, cfg, env,
                        new[] { "push", url, "HEAD:refs/heads/" + branch }, out pushOut, out pushErr, out pushExit)
                    || pushExit != 0)
                {
                    return Fail(config, repo.Name + ": PUSH FAILED — " + Trim(string.IsNullOrWhiteSpace(pushErr) ? pushOut : pushErr, 300));
                }

                SetTapeValue(config, PUSHED_BRANCH_PARAM, branch);
                Logging.Info(TASK_COMMAND_ID + " " + PUSH_CLI_ARG + ": pushed " + branch + " to " + slug);
                return true;
            }
            finally
            {
                try { if (File.Exists(askpass)) File.Delete(askpass); } catch { }
            }
        }

        private bool DoChangedPaths(Configuration config)
        {
            string named = Substitute(config, ReadValue(config, REPO_PARAM));

            if (named.Length == 0)
                return Fail(config, $"{REPO_PARAM} is required and was empty.");

            if (!TryResolveOne(named, Substitute(config, ReadValue(config, REPO_ROOT_PARAM)), out GitRepo repo, out string error))
                return Fail(config, error);

            GitConfig cfg;
            if (!TryLoadConfig(out cfg))
                cfg = new GitConfig();

            string output, gitError;
            int exit;
            if (!TryGitArgs(repo.Path, cfg, null, new[] { "status", "--porcelain", "--untracked-files=all" }, out output, out gitError, out exit) || exit != 0)
                return Fail(config, repo.Name + ": could not read changed paths — " + Trim(gitError, 240));

            List<string> paths = new List<string>();
            foreach (string line in output.Split('\n'))
            {
                if (line.Length < 4)
                    continue;
                string path = line.Substring(3).Trim();
                if (path.Contains(" -> "))
                    path = path.Split(new[] { " -> " }, StringSplitOptions.None)[1];
                if (path.StartsWith("\"") && path.EndsWith("\""))
                    path = path.Substring(1, path.Length - 2);
                if (path.Length > 0)
                    paths.Add(path);
            }

            SetTapeValue(config, CHANGED_PATHS_PARAM, string.Join("\n", paths));
            SetTapeValue(config, CHANGED_COUNT_PARAM, paths.Count.ToString());
            Logging.Info(TASK_COMMAND_ID + " " + CHANGED_CLI_ARG + ": " + paths.Count + " changed path(s)");
            return true;
        }

        private static string Substitute(Configuration config, string value)
            => RoutineTape.Substitute(value ?? string.Empty, config, TASK_COMMAND_ID);

        private static bool IsValidBranch(string branch)
        {
            if (string.IsNullOrWhiteSpace(branch) || branch.Contains("..") || branch.StartsWith("/") || branch.EndsWith("/")
                || branch.Contains("//") || branch.Contains(" ") || branch.Contains("~") || branch.Contains("^")
                || branch.Contains(":") || branch.Contains("?") || branch.Contains("*") || branch.Contains("["))
                return false;

            foreach (char ch in branch)
                if (!(char.IsLetterOrDigit(ch) || ch == '/' || ch == '-' || ch == '_' || ch == '.'))
                    return false;

            return true;
        }

        private static bool IsValidSlug(string slug)
        {
            int slash = (slug ?? string.Empty).IndexOf('/');
            return slash > 0 && slash < slug.Length - 1 && slug.IndexOf('/', slash + 1) < 0
                   && slug.IndexOf(' ') < 0;
        }

        private bool TryGitArgs(string repoPath, GitConfig cfg, IDictionary<string, string> env,
                                IReadOnlyList<string> arguments, out string output, out string error, out int exitCode)
        {
            output = string.Empty;
            error = string.Empty;
            exitCode = -1;
            int timeoutSeconds = cfg != null && cfg.TimeoutSeconds > 0 ? cfg.TimeoutSeconds : DEFAULT_TIMEOUT_SECONDS;

            try
            {
                ProcessStartInfo info = new ProcessStartInfo("git");
                info.WorkingDirectory = repoPath;
                info.UseShellExecute = false;
                info.RedirectStandardOutput = true;
                info.RedirectStandardError = true;
                info.CreateNoWindow = true;

                foreach (string arg in arguments)
                    info.ArgumentList.Add(arg);

                info.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
                if (cfg != null && !string.IsNullOrEmpty(cfg.AskPassPath))
                    info.EnvironmentVariables["GIT_ASKPASS"] = cfg.AskPassPath;
                if (env != null)
                    foreach (KeyValuePair<string, string> pair in env)
                        info.EnvironmentVariables[pair.Key] = pair.Value;

                using (Process process = new Process())
                {
                    process.StartInfo = info;
                    process.Start();
                    Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                    Task<string> stderr = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(timeoutSeconds * 1000))
                    {
                        try { process.Kill(); } catch { }
                        error = "git " + string.Join(" ", arguments) + " timed out after " + timeoutSeconds + "s";
                        return false;
                    }
                    process.WaitForExit();
                    output = stdout.Result;
                    error = stderr.Result;
                    exitCode = process.ExitCode;
                    return true;
                }
            }
            catch (Exception exc)
            {
                error = exc.Message;
                Logging.Error("Could not run git " + string.Join(" ", arguments) + " in " + repoPath, exc);
                return false;
            }
        }

        /// <summary>The newest commits, read from the LOCAL clone.
        ///
        /// This is what the old handler's <c>History</c> verb was for — "watch the newest commit" — without
        /// the GitHub API key it needed: the repositories are on this box, so a local <c>git log</c> answers
        /// the same question for free, offline, and without a credential in a config file.
        /// </summary>
        private bool DoHistory(Configuration config)
        {
            string named = (ReadValue(config, REPO_PARAM) ?? string.Empty).Trim();

            if (named.Length == 0)
                return Fail(config, REPO_PARAM + " is empty — name the repository to read.");

            if (!TryLoadConfig(out GitConfig cfg))
                Logging.Warn(TASK_COMMAND_ID + " " + HISTORY_CLI_ARG + ": no config file; using defaults.");

            GitRepo repo;

            if (!TryResolveOne(named, ReadValue(config, REPO_ROOT_PARAM), out repo, out string error))
                return Fail(config, error);

            int count = DEFAULT_HISTORY_COUNT;
            int parsed;

            if (int.TryParse((ReadValue(config, HISTORY_COUNT_PARAM) ?? string.Empty).Trim(), out parsed) && parsed > 0)
                count = parsed;

            string output;
            string gitError;
            int exit;

            // ⚠️ NO SPACES anywhere in this argument. ProcessStartInfo hands git a single argument STRING and
            // splits it on spaces, so a pretty-format written for readability ("%H | %ad | %s") arrives as
            // `--pretty=format:%H`, `|`, `%ad`, `|`, `%s` — and git reads the stray words as revisions. The
            // format is pinned tight for that reason, and the handler's own test reads a commit back.
            if (!TryGit(repo.Path, "log -n " + count + " --date=short --pretty=format:%H|%ad|%s",
                        cfg, out output, out gitError, out exit) || exit != 0)
            {
                return Fail(config, "Could not read the history of " + repo.Name + ": " + Trim(gitError, 200));
            }

            SetTapeValue(config, HISTORY_OUTPUT_PARAM, output.Trim());

            Logging.Info(TASK_COMMAND_ID + " " + HISTORY_CLI_ARG + ": read " + count + " commit(s) from " + repo.Name + ".");

            return true;
        }
        #endregion

        #region Skipping
        /// <summary>
        /// Did Sync find nothing that needs a decision? Then the rest of the run is not worth doing.
        ///
        /// ⚠️ Read from the TAPE, never remembered in a field: handler instances come from a class registry
        /// and may be shared between runs, so a handler that remembers what it decided can end somebody
        /// else's run. The tape also makes the decision and the reason for it the same fact.
        ///
        /// ⚠️ A repository that could not be read or fetched never lands here — <c>Sync</c> fails the run
        /// for that instead, so a skip can only ever mean "everything was reachable and nothing needed you".
        /// </summary>
        public bool TryGetSkip(string taskCommandString, Configuration config, out string note)
        {
            note = string.Empty;

            if (config == null)
                return false;

            if (!string.Equals(Method(taskCommandString), SYNC_CLI_ARG, StringComparison.OrdinalIgnoreCase))
                return false;

            string decision;

            if (!TryReadTapeValue(config, REPOS_DECISION_PARAM, out decision))
                return false;

            if (!string.IsNullOrWhiteSpace(decision))
                return false;

            string note2;

            if (!TryReadTapeValue(config, SYNC_NOTE_PARAM, out note2))
                return false;

            note = "Nothing needed a decision. " + note2;

            return true;
        }
        #endregion

        #region Repositories
        /// <summary>One repository to work on: what it is called, and where it is.</summary>
        class GitRepo
        {
            public string Name;
            public string Path;
        }

        /// <summary>
        /// Which repositories the step means.
        ///
        /// ⚠️ A name that does not resolve is a DEFECT in the routine, not an empty result: a typo that
        /// silently synced nothing would report success for ever, which is the failure this estate keeps
        /// paying for. It fails, naming what it looked for and where.
        /// </summary>
        private bool TryResolveRepos(Configuration config, out List<GitRepo> repos, out string error)
        {
            repos = new List<GitRepo>();
            error = null;

            string named = (ReadValue(config, REPOS_PARAM) ?? string.Empty).Trim();
            string rootValue = (ReadValue(config, REPO_ROOT_PARAM) ?? string.Empty).Trim();
            string root = null;

            if (named.Length > 0)
            {
                List<string> missing = new List<string>();

                foreach (string entry in named.Split(','))
                {
                    string name = entry.Trim();

                    if (name.Length == 0)
                        continue;

                    GitRepo repo;

                    if (!TryResolveOne(name, rootValue, out repo, out string oneError))
                    {
                        missing.Add(name + " (" + oneError + ")");

                        continue;
                    }

                    repos.Add(repo);
                }

                if (missing.Count > 0)
                {
                    error = "These do not resolve to a repository: " + string.Join("; ", missing)
                            + ". Looked for them under [" + (root ?? rootValue) + "].";

                    return false;
                }

                return repos.Count > 0;
            }

            // ⚠️ The root is only demanded when it is actually NEEDED. A step naming absolute paths is
            // self-sufficient: refusing it because a default root nobody mentioned does not exist would be
            // a routine that cannot run for a reason it never asked about. (TryResolveOne resolves the root
            // lazily for the same reason.)
            if (!TryResolveRoot(rootValue, out root, out error))
                return false;

            List<string> names = new List<string>();

            foreach (string candidate in Directory.GetDirectories(root))
            {
                // A .git DIRECTORY is a normal clone; a .git FILE is a worktree or a submodule. Both are
                // repositories somebody may be working in, so both count.
                if (Directory.Exists(System.IO.Path.Combine(candidate, ".git"))
                    || File.Exists(System.IO.Path.Combine(candidate, ".git")))
                {
                    names.Add(candidate);
                }
            }

            names.Sort(StringComparer.OrdinalIgnoreCase);

            foreach (string candidate in names)
                repos.Add(new GitRepo() { Name = System.IO.Path.GetFileName(candidate), Path = candidate });

            if (repos.Count == 0)
            {
                error = "No git repositories under [" + root + "] — nothing to do, which is not a result "
                        + "this step can report as success. Check the path.";

                return false;
            }

            return true;
        }

        private bool TryResolveOne(string name, string rootValue, out GitRepo repo, out string error)
        {
            repo = null;
            error = null;

            string path = name;

            if (!LooksLikePath(name))
            {
                string root;

                if (!TryResolveRoot(rootValue, out root, out error))
                    return false;

                path = System.IO.Path.Combine(root, name);
            }
            else
            {
                path = Expand(path);
            }

            if (!Directory.Exists(path))
            {
                error = "no directory at " + path;

                return false;
            }

            if (!Directory.Exists(System.IO.Path.Combine(path, ".git"))
                && !File.Exists(System.IO.Path.Combine(path, ".git")))
            {
                error = path + " is not a git repository";

                return false;
            }

            repo = new GitRepo() { Name = System.IO.Path.GetFileName(path.TrimEnd('/')), Path = path };

            return true;
        }

        private bool TryResolveRoot(string rootValue, out string root, out string error)
        {
            root = rootValue;
            error = null;

            if (string.IsNullOrEmpty(root))
            {
                GitConfig cfg;

                if (TryLoadConfig(out cfg) && !string.IsNullOrEmpty(cfg.RepoRoot))
                    root = cfg.RepoRoot;
                else
                    root = System.IO.Path.Combine(HomeFolder(), DEFAULT_REPO_ROOT);
            }

            root = Expand(root);

            if (!Directory.Exists(root))
            {
                error = "No directory at [" + root + "].";

                return false;
            }

            return true;
        }

        private static bool LooksLikePath(string value)
        {
            return value.StartsWith("/", StringComparison.Ordinal)
                || value.StartsWith("~", StringComparison.Ordinal)
                || value.Contains("/");
        }

        /// <summary>Expand a leading ~ against the service user's home — the routine manager's own user.</summary>
        private static string Expand(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            if (path.Equals("~", StringComparison.Ordinal))
                return HomeFolder();

            if (path.StartsWith("~/", StringComparison.Ordinal))
                return System.IO.Path.Combine(HomeFolder(), path.Substring(2));

            return path;
        }

        private static string HomeFolder()
        {
            string home = Environment.GetEnvironmentVariable("HOME");

            if (!string.IsNullOrEmpty(home))
                return home;

            return Path.GetTempPath();
        }
        #endregion

        #region Git
        private GitRepoState ReadState(GitRepo repo)
        {
            GitConfig cfg;

            if (!TryLoadConfig(out cfg))
                cfg = new GitConfig();

            string output;
            string error;
            int exit;

            if (!TryGit(repo.Path, "status --porcelain=v2 --branch", cfg, out output, out error, out exit)
                || exit != 0)
            {
                GitRepoState broken = new GitRepoState() { Name = repo.Name, Path = repo.Path };

                broken.Readable = false;
                broken.Error = Trim(error, 200);

                return broken;
            }

            return GitRepoState.Parse(repo.Name, repo.Path, output);
        }

        /// <summary>
        /// Run one git command. Returns false only when the process could not run or timed out — a non-zero
        /// EXIT is git's own answer and travels back in <paramref name="exitCode"/> for the caller to judge.
        ///
        /// ⚠️ <c>GIT_TERMINAL_PROMPT=0</c> always: a fetch that wants a credential it does not have must
        /// fail this step, loudly, instead of parking a run on a prompt nobody can answer.
        /// </summary>
        private bool TryGit(string repoPath, string arguments, GitConfig cfg,
                            out string output, out string error, out int exitCode)
        {
            output = string.Empty;
            error = string.Empty;
            exitCode = -1;

            int timeoutSeconds = cfg != null && cfg.TimeoutSeconds > 0 ? cfg.TimeoutSeconds : DEFAULT_TIMEOUT_SECONDS;

            try
            {
                ProcessStartInfo info = new ProcessStartInfo("git", arguments);

                info.WorkingDirectory = repoPath;
                info.UseShellExecute = false;
                info.RedirectStandardOutput = true;
                info.RedirectStandardError = true;
                info.CreateNoWindow = true;

                info.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";

                // A PATH, not a secret: the askpass script holds the credential, and it stays where the
                // other credentials live rather than in a routine's stored parameters.
                if (cfg != null && !string.IsNullOrEmpty(cfg.AskPassPath))
                    info.EnvironmentVariables["GIT_ASKPASS"] = cfg.AskPassPath;

                StringBuilder stdout = new StringBuilder();
                StringBuilder stderr = new StringBuilder();

                using (Process process = new Process())
                {
                    process.StartInfo = info;
                    process.OutputDataReceived += delegate (object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null)
                            stdout.AppendLine(e.Data);
                    };
                    process.ErrorDataReceived += delegate (object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null)
                            stderr.AppendLine(e.Data);
                    };

                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();

                    if (!process.WaitForExit(timeoutSeconds * 1000))
                    {
                        try
                        {
                            process.Kill();
                        }
                        catch (Exception)
                        {
                            // The kill is best effort; the timeout is the finding.
                        }

                        error = "git " + arguments + " timed out after " + timeoutSeconds + "s";

                        return false;
                    }

                    // Flush the asynchronous readers before reading what they built.
                    process.WaitForExit();

                    output = stdout.ToString();
                    error = stderr.ToString();
                    exitCode = process.ExitCode;

                    return true;
                }
            }
            catch (Exception exc)
            {
                error = exc.Message;

                Logging.Error("Could not run git " + arguments + " in " + repoPath, exc);

                return false;
            }
        }

        private List<string> UntrackedFiles(GitRepo repo, GitConfig cfg)
        {
            List<string> files = new List<string>();

            string output;
            string error;
            int exit;

            if (!TryGit(repo.Path, "ls-files --others --exclude-standard", cfg, out output, out error, out exit)
                || exit != 0)
            {
                return files;
            }

            foreach (string line in output.Split('\n'))
            {
                string trimmed = line.Trim();

                if (trimmed.Length > 0 && files.Count < GitRepoState.SAMPLE_LIMIT)
                    files.Add(trimmed);
            }

            return files;
        }
        #endregion

        #region Config
        /// <summary>The handler's own settings. ⚠️ Read afresh for each call and never kept in a field:
        /// handler instances may be shared between runs, so anything remembered is a value that can belong
        /// to somebody else's run.</summary>
        class GitConfig
        {
            public string RepoRoot = string.Empty;
            public string AskPassPath = string.Empty;
            public string AppMetadataPath = string.Empty;
            public string AppPrivateKeyPath = string.Empty;
            public string GitHubSlug = "FeFilingsLLC/Ecosystem";
            public int TimeoutSeconds = DEFAULT_TIMEOUT_SECONDS;
        }

        /// <summary>
        /// Read <c>GitTaskHandlerConfig.cfg</c> from the app data directory, the way every other handler's
        /// config is read.
        ///
        /// ⚠️ Unknown keys are IGNORED rather than refused: this file used to hold an <c>ApiKey</c> for the
        /// GitHub API, and an owner upgrading has that file on disk already. A handler that refused to run
        /// because of a key it no longer needs would be a deploy that breaks on the config it wrote itself.
        /// </summary>
        private bool TryLoadConfig(out GitConfig cfg)
        {
            cfg = new GitConfig();

            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                if (fs == null)
                    return false;

                string fullPath = System.IO.Path.Combine(fs.LocalAppData, CFG_FILE_NAME);

                if (!File.Exists(fullPath))
                    return false;

                Configuration stored = Configuration.Parser.ParseJson(File.ReadAllText(fullPath));

                foreach (ConfigPair pair in stored.Pairs)
                {
                    if (string.Equals(pair.Key, "RepoRoot", StringComparison.OrdinalIgnoreCase))
                        cfg.RepoRoot = pair.Value;
                    else if (string.Equals(pair.Key, "AskPassPath", StringComparison.OrdinalIgnoreCase))
                        cfg.AskPassPath = pair.Value;
                    else if (string.Equals(pair.Key, "AppMetadataPath", StringComparison.OrdinalIgnoreCase))
                        cfg.AppMetadataPath = pair.Value;
                    else if (string.Equals(pair.Key, "AppPrivateKeyPath", StringComparison.OrdinalIgnoreCase))
                        cfg.AppPrivateKeyPath = pair.Value;
                    else if (string.Equals(pair.Key, "GitHubSlug", StringComparison.OrdinalIgnoreCase))
                        cfg.GitHubSlug = pair.Value;
                    else if (string.Equals(pair.Key, "TimeoutSeconds", StringComparison.OrdinalIgnoreCase))
                    {
                        int parsed;

                        if (int.TryParse(pair.Value, out parsed) && parsed > 0)
                            cfg.TimeoutSeconds = parsed;
                    }
                }

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to load config for " + TASK_COMMAND_ID, exc);

                return false;
            }
        }
        #endregion

        #region Tape
        /// <summary>The method a command names — "Git Sync" is the method "Sync".</summary>
        private static string Method(string taskCommandString)
        {
            string[] parts = (taskCommandString ?? string.Empty)
                .Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            return parts.Length > 1 ? parts[1] : string.Empty;
        }

        /// <summary>
        /// ⚠️ The tape carries every earlier step's PARAMETERS as well as their outputs, so a key can appear
        /// more than once and this takes the LAST one: the newest value is the current step's own parameter,
        /// which is the one the step was written with.
        /// </summary>
        private static string ReadValue(Configuration config, string key)
        {
            if (config == null || config.Pairs == null)
                return string.Empty;

            string found = string.Empty;

            foreach (ConfigPair pair in config.Pairs)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    found = pair.Value;
            }

            return found;
        }

        private static bool TryReadTapeValue(Configuration config, string key, out string value)
        {
            value = string.Empty;
            bool found = false;

            if (config == null || config.Pairs == null)
                return false;

            foreach (ConfigPair pair in config.Pairs)
            {
                if (!string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    continue;

                value = pair.Value ?? string.Empty;
                found = true;
            }

            return found;
        }

        /// <summary>Write an output, updating the newest pair for the key in place so a run's outputs do not
        /// accumulate duplicates of themselves.</summary>
        private static void SetTapeValue(Configuration config, string key, string value)
        {
            if (config == null || config.Pairs == null)
                return;

            ConfigPair latest = null;

            foreach (ConfigPair pair in config.Pairs)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    latest = pair;
            }

            if (latest != null)
            {
                latest.Value = value;

                return;
            }

            config.Pairs.Add(new ConfigPair() { Key = key, Value = value });
        }

        /// <summary>A defect in the routine: the reason goes where the runner looks, and the run fails.</summary>
        private static bool Fail(Configuration config, string reason)
        {
            SetTapeValue(config, RUN_MESSAGE_PARAM, reason);

            Logging.Warn(TASK_COMMAND_ID + ": " + reason);

            return false;
        }

        private static bool IsYes(string value)
        {
            string trimmed = (value ?? string.Empty).Trim();

            return trimmed.Equals("Yes", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("True", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("1", StringComparison.Ordinal);
        }

        private static string Trim(string value, int length)
        {
            string text = (value ?? string.Empty).Trim().Replace('\n', ' ').Replace('\r', ' ');

            return text.Length <= length ? text : text.Substring(0, length) + "…";
        }
        #endregion
    }
}
