using ES.Routine.Interfaces;
using ES.Routine.TaskHandlers.Git;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// Git: the working-tree half the routine manager never had.
    ///
    /// ⚠️ The rule worth more than the rest, and the one nearly every test below is about in some form:
    /// <b>a repository that holds somebody's work is never touched.</b> The subtle case is the tree that is
    /// CLEAN to <c>git status</c> and still holds work — commits the remote has never seen. A housekeeping
    /// step that fast-forwards "every clean repository" destroys exactly those, so <c>ahead</c> is its own
    /// verdict here and these tests pin that.
    ///
    /// The parser tests need nothing. The handler tests build real repositories in the system temp
    /// directory out of nothing, because the behaviour being pinned — a fetch, a fast-forward, a refusal —
    /// is git's, not ours, and a mock of git would only prove that the mock agrees with itself.
    /// </summary>
    [Collection("routine")]
    public class GitTaskHandlerTests
    {
        static readonly GitTaskHandler Handler = new GitTaskHandler();

        #region Fixtures
        static Configuration Tape(params string[] pairs)
        {
            Configuration config = new Configuration();

            for (int i = 0; i + 1 < pairs.Length; i += 2)
                config.Pairs.Add(new ConfigPair() { Key = pairs[i], Value = pairs[i + 1] });

            return config;
        }

        /// <summary>The tape value as a handler would read it: the NEWEST pair for the key.</summary>
        static string Value(Configuration config, string key)
        {
            string found = string.Empty;

            foreach (ConfigPair pair in config.Pairs)
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    found = pair.Value;

            return found;
        }

        static string NewWorkspace()
        {
            string folder = Path.Combine(Path.GetTempPath(), "git-handler-tests-" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(folder);

            return folder;
        }

        /// <summary>
        /// Run git the way a test needs to — isolated from whatever config the box happens to carry, so a
        /// developer's credential helper or askpass cannot make one of these pass or hang.
        /// </summary>
        static void Git(string workingDirectory, params string[] args)
        {
            // ⚠️ ProcessStartInfo splits the argument STRING on spaces, so anything with a space in it —
            // a commit message, a path — has to be quoted here or git sees three arguments.
            string joined = string.Join(" ", System.Linq.Enumerable.Select(args,
                a => a.Contains(" ") ? "\"" + a + "\"" : a));

            ProcessStartInfo info = new ProcessStartInfo("git", joined);

            info.WorkingDirectory = workingDirectory;
            info.UseShellExecute = false;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            info.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            info.EnvironmentVariables["GIT_CONFIG_GLOBAL"] = "/dev/null";
            info.EnvironmentVariables["GIT_CONFIG_SYSTEM"] = "/dev/null";

            using (Process process = Process.Start(info)!)
            {
                string stdout = process.StandardOutput.ReadToEnd();
                string stderr = process.StandardError.ReadToEnd();

                process.WaitForExit();

                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"git {string.Join(" ", args)} failed ({process.ExitCode}): {stderr}{stdout}");
            }
        }

        static void Commit(string repo, string message)
        {
            Git(repo, "-c", "user.email=test@example.invalid", "-c", "user.name=Test", "commit", "-q", "-m", message);
        }

        /// <summary>
        /// A workspace with a bare "origin" and one clone of it — the shape the handler is pointed at in the
        /// wild. Returns root, origin path, and the clone under test.
        /// </summary>
        static (string Root, string Origin, string Work) MakeOriginAndClone()
        {
            string root = NewWorkspace();

            string origin = Path.Combine(root, "origin.git");
            Directory.CreateDirectory(origin);
            Git(origin, "init", "-q", "--bare", "-b", "main");

            string seed = Path.Combine(root, "seed");
            Git(root, "clone", "-q", origin, seed);
            File.WriteAllText(Path.Combine(seed, "a.txt"), "one\n");
            Git(seed, "add", "-A");
            Commit(seed, "first");
            Git(seed, "push", "-q", "-u", "origin", "main");

            string work = Path.Combine(root, "work");
            Git(root, "clone", "-q", origin, work);

            return (root, origin, work);
        }

        // ---- per-run worktrees ---------------------------------------------------------

        [Fact]
        public void A_worktree_checkout_leaves_the_shared_repository_alone()
        {
            var (root, origin, work) = MakeOriginAndClone();

            try
            {
                Configuration config = Tape(
                    "Repo", work,
                    "RepoRoot", root,
                    "Branch", "agent/issue-999",
                    "StartPoint", "origin/main",
                    "Worktree", "Yes",
                    "RunId", "run-abc-123",
                    "Force", "Yes");

                Assert.True(Handler.ExecuteTask("Git Checkout", config), Value(config, "RunMessage"));

                string worktreePath = Value(config, "RepoPath");
                Assert.Contains(Path.Combine(".worktrees", "run-abc-123"), worktreePath);
                Assert.True(Directory.Exists(worktreePath));

                // The primary checkout stays on main and clean; the worktree holds the branch.
                Assert.Equal("main", GitOutput(work, "rev-parse", "--abbrev-ref", "HEAD"));
                Assert.Equal("agent/issue-999", GitOutput(worktreePath, "rev-parse", "--abbrev-ref", "HEAD"));
                Assert.Equal(string.Empty, GitOutput(work, "status", "--porcelain"));

                File.WriteAllText(Path.Combine(worktreePath, "worktree-only.txt"), "isolated\n");

                Configuration changes = Tape("Repo", worktreePath, "RepoRoot", root);
                Assert.True(Handler.ExecuteTask("Git ChangedPaths", changes), Value(changes, "RunMessage"));
                Assert.Contains("worktree-only.txt", Value(changes, "ChangedPaths"));
                Assert.Equal(string.Empty, GitOutput(work, "status", "--porcelain"));

                Configuration remove = Tape("Repo", work, "RepoRoot", root, "WorktreePath", worktreePath);
                Assert.True(Handler.ExecuteTask("Git WorktreeRemove", remove), Value(remove, "RunMessage"));
                Assert.False(Directory.Exists(worktreePath));
            }
            finally
            {
                Destroy(root);
            }
        }

        static string GitOutput(string workingDirectory, params string[] args)
        {
            ProcessStartInfo info = new ProcessStartInfo("git");
            foreach (string arg in args)
                info.ArgumentList.Add(arg);

            info.WorkingDirectory = workingDirectory;
            info.UseShellExecute = false;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            info.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            info.EnvironmentVariables["GIT_CONFIG_GLOBAL"] = "/dev/null";
            info.EnvironmentVariables["GIT_CONFIG_SYSTEM"] = "/dev/null";

            using (Process process = Process.Start(info)!)
            {
                string stdout = process.StandardOutput.ReadToEnd();
                string stderr = process.StandardError.ReadToEnd();
                process.WaitForExit();
                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"git {string.Join(" ", args)} failed: {stderr}");
                return stdout.Trim();
            }
        }

        static void Destroy(string root)
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception)
            {
                // A temp directory that will not delete is not a test failure.
            }
        }
        #endregion

        // ---- the parser: what a repository's state MEANS --------------------------------

        const string CLEAN_LEVEL =
            "# branch.oid 1111111111111111111111111111111111111111\n"
            + "# branch.head main\n"
            + "# branch.upstream origin/main\n"
            + "# branch.ab +0 -0\n";

        [Fact]
        public void A_level_clean_repository_is_safe_to_take_the_remote()
        {
            GitRepoState state = GitRepoState.Parse("SB", "/x/SB", CLEAN_LEVEL);

            Assert.Equal(GitRepoState.VERDICT_CLEAN, state.Verdict);
            Assert.False(state.HoldsWork);
            Assert.True(state.SafeToFastForward);
        }

        [Fact]
        public void Unpushed_commits_are_NEVER_safe_to_take_the_remote()
        {
            // ⚠️ THE test. git status calls this tree clean; a housekeeping fast-forward would delete work
            // that has never been pushed, and it would look like housekeeping doing its job.
            string porcelain =
                "# branch.oid 1111111111111111111111111111111111111111\n"
                + "# branch.head main\n"
                + "# branch.upstream origin/main\n"
                + "# branch.ab +3 -0\n";

            GitRepoState state = GitRepoState.Parse("CyborgAge", "/x/CyborgAge", porcelain);

            Assert.Equal(GitRepoState.VERDICT_AHEAD, state.Verdict);
            Assert.False(state.HasChanges);
            Assert.True(state.HoldsWork);
            Assert.False(state.SafeToFastForward);
        }

        [Fact]
        public void Changed_paths_are_not_safe_to_take_the_remote()
        {
            string porcelain = CLEAN_LEVEL
                + "1 .M N... 100644 100644 100644 aaaa bbbb src/Program.cs\n"
                + "? notes.txt\n";

            GitRepoState state = GitRepoState.Parse("SB", "/x/SB", porcelain);

            Assert.Equal(GitRepoState.VERDICT_CHANGED, state.Verdict);
            Assert.Equal(2, state.ChangedCount);
            Assert.False(state.SafeToFastForward);
            Assert.Contains("notes.txt", state.Describe());
        }

        [Fact]
        public void Changes_and_unpushed_commits_together_read_as_both()
        {
            string porcelain =
                "# branch.oid 1111111111111111111111111111111111111111\n"
                + "# branch.head main\n"
                + "# branch.upstream origin/main\n"
                + "# branch.ab +2 -0\n"
                + "1 .M N... 100644 100644 100644 aaaa bbbb src/Program.cs\n";

            GitRepoState state = GitRepoState.Parse("SB", "/x/SB", porcelain);

            Assert.Equal(GitRepoState.VERDICT_CHANGED_AHEAD, state.Verdict);
            Assert.False(state.SafeToFastForward);
        }

        [Fact]
        public void A_merge_left_half_done_counts_as_changed()
        {
            // ⚠️ No special case is needed for a rebase or a merge in progress: git reports its unmerged
            // entries as changed paths, so such a repository is "changed" and escalates rather than being
            // reset. That is the safe direction, and it is also the cheap one.
            string porcelain =
                "# branch.oid 1111111111111111111111111111111111111111\n"
                + "# branch.head main\n"
                + "# branch.upstream origin/main\n"
                + "# branch.ab +0 -4\n"
                + "u UU N... 100644 100644 100644 100644 aaaa bbbb cccc src/conflicted.cs\n";

            GitRepoState state = GitRepoState.Parse("SB", "/x/SB", porcelain);

            Assert.Equal(GitRepoState.VERDICT_CHANGED, state.Verdict);
            Assert.False(state.SafeToFastForward);
            Assert.Contains("conflict: src/conflicted.cs", state.Describe());
        }

        [Fact]
        public void A_repository_tracking_no_upstream_is_its_own_answer()
        {
            GitRepoState state = GitRepoState.Parse("scratch", "/x/scratch",
                "# branch.oid 1111111111111111111111111111111111111111\n# branch.head feature/x\n");

            Assert.Equal(GitRepoState.VERDICT_NO_UPSTREAM, state.Verdict);
            Assert.False(state.SafeToFastForward);
        }

        [Fact]
        public void A_rename_is_reported_with_its_path()
        {
            string porcelain =
                "# branch.oid 1111111111111111111111111111111111111111\n"
                + "# branch.head main\n"
                + "# branch.upstream origin/main\n"
                + "# branch.ab +0 -0\n"
                + "2 R. N... 100644 100644 100644 aaaa bbbb R100 new-name.cs\told-name.cs\n";

            GitRepoState state = GitRepoState.Parse("SB", "/x/SB", porcelain);

            Assert.Equal(1, state.ChangedCount);
            Assert.Contains("new-name.cs", state.Describe());
        }

        // ---- the declaration the console draws from ------------------------------------

        [Fact]
        public void Every_parameter_carries_a_description()
        {
            // ⚠️ The declaration IS the console's contract: a parameter without a description is a field
            // somebody has to guess at. The estate has already paid for that once.
            foreach (KeyValuePair<string, IList<TaskParameter>> entry in Handler.ParametersForCliArg)
            {
                Assert.NotEmpty(entry.Value);

                foreach (TaskParameter parameter in entry.Value)
                {
                    Assert.False(string.IsNullOrWhiteSpace(parameter.Name), $"{entry.Key}: a parameter with no name");
                    Assert.False(string.IsNullOrWhiteSpace(parameter.Description),
                                 $"{entry.Key}: {parameter.Name} has no description");
                }
            }
        }

        [Fact]
        public void The_available_methods_are_the_ones_declared()
        {
            Assert.Equal(new List<string>() { "Status", "Sync", "Reset", "History", "SyncMain", "Checkout", "Commit", "Push", "ChangedPaths", "WorktreeRemove" }, Handler.AvailableCliArgs);
            Assert.Equal("Git", Handler.TaskCommandId);

            foreach (string method in Handler.AvailableCliArgs)
                Assert.True(Handler.ParametersForCliArg.ContainsKey(method), method);
        }

        // ---- Sync: the mechanical half, and the branch it creates ----------------------

        [Fact]
        public void Sync_fast_forwards_a_repository_that_is_behind()
        {
            (string root, _, string work) = MakeOriginAndClone();

            try
            {
                // Someone else moves the remote on.
                string other = Path.Combine(root, "other");
                Git(root, "clone", "-q", Path.Combine(root, "origin.git"), other);
                File.WriteAllText(Path.Combine(other, "a.txt"), "two\n");
                Git(other, "add", "-A");
                Commit(other, "second");
                Git(other, "push", "-q", "origin", "main");

                Configuration config = Tape("Repos", work, "RepoRoot", root);

                Assert.True(Handler.ExecuteTask("Git Sync", config));
                Assert.Contains("work", Value(config, "ReposPulled"));
                Assert.Equal(string.Empty, Value(config, "ReposNeedingDecision"));
                Assert.Equal("two\n", File.ReadAllText(Path.Combine(work, "a.txt")));
            }
            finally
            {
                Destroy(root);
            }
        }

        [Fact]
        public void Sync_leaves_unpushed_commits_exactly_where_they_are()
        {
            // ⚠️ The live version of the trap: a clean tree holding a commit the remote has never seen.
            (string root, _, string work) = MakeOriginAndClone();

            try
            {
                File.WriteAllText(Path.Combine(work, "b.txt"), "local work\n");
                Git(work, "add", "-A");
                Commit(work, "never pushed");

                string before = File.ReadAllText(Path.Combine(work, "b.txt"));

                Configuration config = Tape("Repos", work, "RepoRoot", root);

                Assert.True(Handler.ExecuteTask("Git Sync", config));

                Assert.Equal(string.Empty, Value(config, "ReposPulled"));
                Assert.Contains("work", Value(config, "ReposNeedingDecision"));
                Assert.Contains("work", Value(config, "ReposAhead"));

                // ⚠️ The commit survived, proven by the FILE it carries: b.txt is tracked and it is not in
                // the upstream, so a fast-forward would have deleted it. Reading it back is the assertion.
                Assert.Equal(before, File.ReadAllText(Path.Combine(work, "b.txt")));
            }
            finally
            {
                Destroy(root);
            }
        }

        [Fact]
        public void Sync_leaves_a_repository_with_changes_alone_and_names_it()
        {
            (string root, _, string work) = MakeOriginAndClone();

            try
            {
                File.WriteAllText(Path.Combine(work, "scratch.txt"), "not committed\n");

                Configuration config = Tape("Repos", work, "RepoRoot", root);

                Assert.True(Handler.ExecuteTask("Git Sync", config));

                Assert.Contains("work", Value(config, "ReposDirty"));
                Assert.Contains("work", Value(config, "ReposNeedingDecision"));
                Assert.True(File.Exists(Path.Combine(work, "scratch.txt")), "a dirty repository must not be touched");
            }
            finally
            {
                Destroy(root);
            }
        }

        [Fact]
        public void Sync_skips_the_rest_of_the_run_when_nothing_needs_a_decision()
        {
            // ⚠️ This is the mechanism that lets ONE routine be both halves: the mechanical fast-forward runs
            // every morning, and the agent step after it exists only on the mornings a repository needs a
            // decision. If this returns false, every run pays for a model call that rediscovers "all fine".
            (string root, _, string work) = MakeOriginAndClone();

            try
            {
                Configuration config = Tape("Repos", work, "RepoRoot", root);

                Assert.True(Handler.ExecuteTask("Git Sync", config));

                Assert.True(Handler.TryGetSkip("Git Sync", config, out string note));
                Assert.Contains("Nothing needed a decision", note);
                Assert.Contains("1 repository/ies", note);
            }
            finally
            {
                Destroy(root);
            }
        }

        [Fact]
        public void Sync_does_not_skip_the_run_when_a_repository_needs_a_decision()
        {
            (string root, _, string work) = MakeOriginAndClone();

            try
            {
                File.WriteAllText(Path.Combine(work, "scratch.txt"), "work\n");

                Configuration config = Tape("Repos", work, "RepoRoot", root);

                Assert.True(Handler.ExecuteTask("Git Sync", config));
                Assert.False(Handler.TryGetSkip("Git Sync", config, out string note));
                Assert.Equal(string.Empty, note);
            }
            finally
            {
                Destroy(root);
            }
        }

        [Fact]
        public void A_command_that_is_not_Sync_never_ends_the_run()
        {
            // A Status that found work has done its job; it must not decide the run is over.
            Configuration config = Tape("ReposNeedingDecision", string.Empty, "SyncNote", "nothing happened");

            Assert.False(Handler.TryGetSkip("Git Status", config, out _));
            Assert.False(Handler.TryGetSkip("Git Reset", config, out _));
        }

        [Fact]
        public void A_tape_with_no_verdict_at_all_is_not_a_skip()
        {
            Assert.False(Handler.TryGetSkip("Git Sync", Tape("RepoRoot", "/x"), out _));
        }

        // ---- Status: read-only, and honest about it ------------------------------------

        [Fact]
        public void Status_reports_changes_without_touching_them()
        {
            (string root, _, string work) = MakeOriginAndClone();

            try
            {
                File.WriteAllText(Path.Combine(work, "a.txt"), "edited\n");

                Configuration config = Tape("Repos", work, "RepoRoot", root);

                Assert.True(Handler.ExecuteTask("Git Status", config));

                Assert.Contains("work", Value(config, "ReposDirty"));
                Assert.Equal("1", Value(config, "RepoCount"));
                Assert.Contains("changed", Value(config, "RepoReport"));

                // ⚠️ A Status that found work is a Status that WORKED — and it changed nothing.
                Assert.Equal("edited\n", File.ReadAllText(Path.Combine(work, "a.txt")));
            }
            finally
            {
                Destroy(root);
            }
        }

        [Fact]
        public void Status_on_a_level_repository_reports_nothing_dirty()
        {
            (string root, _, string work) = MakeOriginAndClone();

            try
            {
                Configuration config = Tape("Repos", work, "RepoRoot", root);

                Assert.True(Handler.ExecuteTask("Git Status", config));

                Assert.Equal(string.Empty, Value(config, "ReposDirty"));
                Assert.Equal(string.Empty, Value(config, "ReposAhead"));
                Assert.Contains("clean", Value(config, "RepoReport"));
            }
            finally
            {
                Destroy(root);
            }
        }

        // ---- History: the old handler's capability, without its API key -----------------

        [Fact]
        public void History_reads_the_newest_commits_from_the_local_clone()
        {
            // ⚠️ This is the test that catches the handler's own space-splitting trap: the pretty format
            // used to carry spaces, and ProcessStartInfo tears an argument string into pieces at every one —
            // git then reads the stray words as revisions. Only reading a real subject back shows that.
            (string root, _, string work) = MakeOriginAndClone();

            try
            {
                File.WriteAllText(Path.Combine(work, "c.txt"), "third\n");
                Git(work, "add", "-A");
                Commit(work, "a message with spaces in it");

                Configuration config = Tape("Repo", work, "RepoRoot", root, "HistoryCount", "1");

                Assert.True(Handler.ExecuteTask("Git History", config));

                string history = Value(config, "HistoryOutput");

                Assert.Contains("a message with spaces in it", history);
                Assert.Contains("|", history);
            }
            finally
            {
                Destroy(root);
            }
        }

        // ---- Reset: the destructive verb, on purpose and by switch ----------------------

        [Fact]
        public void Reset_refuses_a_repository_that_holds_work()
        {
            (string root, _, string work) = MakeOriginAndClone();

            try
            {
                File.WriteAllText(Path.Combine(work, "a.txt"), "precious\n");

                Configuration config = Tape("Repos", work, "RepoRoot", root);

                Assert.False(Handler.ExecuteTask("Git Reset", config));

                Assert.Contains("Force", Value(config, "RunMessage"));
                Assert.Equal("precious\n", File.ReadAllText(Path.Combine(work, "a.txt")));

                // And a refusal must never be reported as a skip: it is a failure to answer for.
                Assert.False(Handler.TryGetSkip("Git Reset", config, out _));
            }
            finally
            {
                Destroy(root);
            }
        }

        [Fact]
        public void Reset_refuses_a_repository_whose_only_work_is_unpushed_commits()
        {
            // ⚠️ THE trap for the destructive verb, and the reason Reset's guard is "holds work" rather than
            // "has changed files": git status calls this tree CLEAN. A guard that only asked about changed
            // files would discard commits that were never pushed, and would look tidy doing it.
            (string root, _, string work) = MakeOriginAndClone();

            try
            {
                File.WriteAllText(Path.Combine(work, "b.txt"), "unpublished\n");
                Git(work, "add", "-A");
                Commit(work, "never pushed");

                Configuration config = Tape("Repos", work, "RepoRoot", root);

                Assert.False(Handler.ExecuteTask("Git Reset", config));
                Assert.Contains("Force", Value(config, "RunMessage"));

                // The commit — and the file it carries — is still there.
                Assert.True(File.Exists(Path.Combine(work, "b.txt")));
            }
            finally
            {
                Destroy(root);
            }
        }

        [Fact]
        public void Reset_with_Force_discards_and_takes_the_upstream()
        {
            (string root, _, string work) = MakeOriginAndClone();

            try
            {
                File.WriteAllText(Path.Combine(work, "a.txt"), "discard me\n");

                Configuration config = Tape("Repos", work, "RepoRoot", root, "Force", "Yes");

                Assert.True(Handler.ExecuteTask("Git Reset", config));

                Assert.Contains("work", Value(config, "ReposReset"));
                Assert.Equal("one\n", File.ReadAllText(Path.Combine(work, "a.txt")));
            }
            finally
            {
                Destroy(root);
            }
        }

        [Fact]
        public void Reset_names_untracked_files_it_left_behind()
        {
            // ⚠️ A reset does not remove untracked files, and a person who asked for a discard and still sees
            // one is owed the reason.
            (string root, _, string work) = MakeOriginAndClone();

            try
            {
                File.WriteAllText(Path.Combine(work, "leftover.txt"), "still here\n");

                Configuration config = Tape("Repos", work, "RepoRoot", root, "Force", "Yes");

                Assert.True(Handler.ExecuteTask("Git Reset", config));

                Assert.Contains("leftover.txt", Value(config, "RepoReport"));
                Assert.True(File.Exists(Path.Combine(work, "leftover.txt")));
            }
            finally
            {
                Destroy(root);
            }
        }

        // ---- the routine's own mistakes -------------------------------------------------

        [Fact]
        public void Absolute_paths_do_not_need_the_default_root_to_exist()
        {
            // ⚠️ A step naming absolute paths is self-sufficient. Refusing it because a default root nobody
            // mentioned is missing would be a routine that cannot run for a reason it never asked about.
            (string root, _, string work) = MakeOriginAndClone();

            try
            {
                Configuration config = Tape("Repos", work, "RepoRoot", "/nonexistent/nowhere");

                Assert.True(Handler.ExecuteTask("Git Status", config));
                Assert.Equal("1", Value(config, "RepoCount"));
            }
            finally
            {
                Destroy(root);
            }
        }

        [Fact]
        public void A_repository_that_does_not_exist_is_a_defect_not_an_empty_result()
        {
            Configuration config = Tape("Repos", "NoSuchRepo", "RepoRoot", "/nonexistent/nowhere");

            Assert.False(Handler.ExecuteTask("Git Status", config));
            Assert.Contains("NoSuchRepo", Value(config, "RunMessage"));
        }

        [Fact]
        public void An_unknown_method_names_the_ones_that_exist()
        {
            Configuration config = Tape("RepoRoot", "/x");

            Assert.False(Handler.ExecuteTask("Git Publish", config));

            string reason = Value(config, "RunMessage");

            Assert.Contains("Status", reason);
            Assert.Contains("Sync", reason);
        }
    }
}
