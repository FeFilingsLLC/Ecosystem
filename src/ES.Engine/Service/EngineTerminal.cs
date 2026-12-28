using Fe.Core;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ES.Engine.Service
{
    /// <summary>
    /// Terminal execution for an agent: the engine runs a command on this host and returns
    /// what it said.
    ///
    /// This is a TOOL rather than a skill script, and that is the whole point. The skill
    /// script ceiling (SKILLSCRIPTTIMEOUTSECONDS) exists because scripts are spawned per call
    /// and killed as a budget; a build takes longer than that and is not a script's job. Here
    /// the command is bounded by the run's own deadline instead, and every rule below lives in
    /// ENGINE CODE the model cannot step around — a policy inside a script the model invokes is
    /// a policy the model can argue with.
    ///
    /// ⚠️ <b>What this is and is not.</b> An engine running a command as its own user can do
    /// anything that user can do. The rules here stop a model's MISTAKE — an `rm -rf /`, a push
    /// to the branch that deploys to production, a secret echoed into a session. They are not a
    /// security boundary against a hostile model, and the honest boundary is elsewhere: the
    /// secret files' permissions, and the day this runs as a user that does not hold them.
    /// </summary>
    internal static class EngineTerminal
    {
        #region Constants

        public const string COMMAND_PARAM = "command";
        public const string CWD_PARAM = "cwd";
        public const string INPUT_PARAM = "input";

        /// <summary>
        /// Start the command and return at once with a job handle, instead of waiting for it. The
        /// reason to ask for this is that the work outlives the run — a build, a deploy, a long scan.
        /// </summary>
        public const string BACKGROUND_PARAM = "background";

        /// <summary>
        /// The grant that lets an agent push to a branch which DEPLOYS (`main` / `master`).
        ///
        /// ⚠️ It is a grant of its own rather than a mode of <see cref="RUN_COMMAND_TOOL"/>, because it is
        /// a different amount of power: running a command is not publishing to production, and an agent
        /// that should be able to build is not thereby an agent that should be able to ship. Ticked per
        /// agent like every other exception to the empty-tool-list default — so "only the CTO may push to
        /// main" is expressible, and every other agent keeps the blanket refusal.
        ///
        /// ⚠️ A FORCE PUSH is refused for everyone, this grant included: rewriting history someone else
        /// may already have is a worse power than pushing, and no agent has a reason to need it.
        /// </summary>
        public const string MAIN_PUSH_GRANT = "terminal_push_main";

        /// <summary>Where a command may run. Overridable with TERMINALROOTS (comma separated).</summary>
        const string ROOTS_SETTING = "TERMINALROOTS";

        /// <summary>How long one command may run. Overridable with TERMINALTIMEOUTSECONDS.</summary>
        const string TIMEOUT_SETTING = "TERMINALTIMEOUTSECONDS";

        const int DEFAULT_TIMEOUT_SECONDS = 300;

        /// <summary>
        /// Where git's askpass helper lives, e.g. ~/.secrets/git-askpass.sh.
        ///
        /// A shell with no credentials cannot fetch, which leaves an agent that can read a
        /// repository unable to update it — and a plan built on a stale checkout is worse than no
        /// plan at all. Only the PATH is wired in: the helper reads the token out of a 0600 file at
        /// call time, so no value enters this environment or a session transcript, the same rule the
        /// skill secrets follow. Unset (the default) leaves git behaving exactly as it did before
        /// this existed.
        /// </summary>
        const string GIT_ASKPASS_SETTING = "GITASKPASS";

        /// <summary>
        /// What the model is handed. A build's output is thousands of lines and a run pays for
        /// tokens, so the middle is what gets dropped and the caller is told how to see more.
        /// </summary>
        const int MAX_OUTPUT_LINES = 400;

        const int MAX_OUTPUT_CHARS = 32000;

        /// <summary>
        /// The environment a command gets. NOTHING is copied by default: a child of this process
        /// would otherwise inherit ES_SKILL_SECRETS and every token in the service environment,
        /// and the first thing an agent does with a shell is run `env`.
        /// </summary>
        static readonly string[] ENVIRONMENT_ALLOW_LIST =
        {
            "PATH", "HOME", "LANG", "LC_ALL", "TERM", "TMPDIR",
            "DOTNET_ROOT", "NUGET_PACKAGES", "JAVA_HOME"
        };

        /// <summary>
        /// Names that never travel, whatever a configuration says. Belt and braces on top of the
        /// allow-list, because the allow-list is a list someone will edit.
        /// </summary>
        static readonly Regex SECRET_LOOKING_NAME =
            new Regex(@"(TOKEN|SECRET|PASSWORD|PASSWD|CREDENTIAL|_KEY$|^KEY$|_PAT$|^PAT$)",
                      RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Shapes refused outright. Short on purpose: a long deny-list is theatre, and every entry
        /// here has to be something no reasonable step needs to do on a working host.
        /// </summary>
        static readonly (Regex Pattern, string Why)[] REFUSED =
        {
            (new Regex(@"\bsudo\b|\bsu\s+-", RegexOptions.IgnoreCase), "privilege escalation is not something an agent gets"),
            (new Regex(@"\bmkfs\b|\bdd\b[^\n]*of=/dev/", RegexOptions.IgnoreCase), "that writes to raw devices"),
            (new Regex(@"\b(shutdown|reboot|halt|poweroff)\b", RegexOptions.IgnoreCase), "that takes the host down"),
            (new Regex(@"\b:\(\)\s*\{", RegexOptions.IgnoreCase), "that is a fork bomb"),
            (new Regex(@"\bsystemctl\s+(stop|restart|disable|mask|kill)\b[^\n]*\b(esengine|esroutine|llmproxy|escentral)\b",
                       RegexOptions.IgnoreCase), "that stops part of the harness itself")
        };

        /// <summary>Branch names that must never be pushed to. One of these repositories deploys
        /// to production on any push to main, so this is the rule that matters most here.</summary>
        static readonly string[] PROTECTED_BRANCHES = { "main", "master" };

        #endregion

        #region Running

        internal static bool RunCommand(Configuration inputs, bool allowMainPush, out string output)
        {
            output = string.Empty;

            string command = ReadValue(inputs, COMMAND_PARAM);

            if (string.IsNullOrWhiteSpace(command))
            {
                output = $"'{COMMAND_PARAM}' is required: give the command line to run.";

                return false;
            }

            string refusal = Refuse(command, allowMainPush);

            if (refusal != null)
            {
                Logging.Warn($"Refused a terminal command: {refusal} | {Summarise(command)}");

                output = $"Refused: {refusal}. Command: {Summarise(command)}";

                return false;
            }

            string workingDirectory;

            if (!TryResolveWorkingDirectory(ReadValue(inputs, CWD_PARAM), out workingDirectory, out string cwdError))
            {
                output = cwdError;

                return false;
            }

            // Same policy, same environment, same refusal — the only difference is who is watching.
            // A background job exists because a build can outlive the run that started it, which the
            // foreground path cannot do: it is bounded by the run's own deadline.
            if (IsTrue(ReadValue(inputs, BACKGROUND_PARAM)))
                return RunBackground(command, workingDirectory, out output);

            return Execute(command, workingDirectory, ReadValue(inputs, INPUT_PARAM), out output);
        }

        /// <summary>
        /// Start the command detached and hand back a handle, instead of waiting for it.
        ///
        /// ⚠️ Three things it deliberately does NOT do: it does not wait, it does not bound itself by
        /// the run's deadline (that is the point), and it does not read the output into the answer —
        /// the output goes to a file the caller can read, and only a bounded tail is ever returned.
        /// What bounds it is <see cref="EngineJobs"/>: a job count and a hard lifetime, enforced by
        /// the same coreutils `timeout` the foreground path uses, so it is the process GROUP that
        /// dies at the cap rather than a shell leaving children behind.
        /// </summary>
        private static bool RunBackground(string command, string workingDirectory, out string output)
        {
            output = string.Empty;

            int timeoutSeconds = EngineJobs.LifetimeSeconds();
            string scriptPath = Path.Combine(Path.GetTempPath(), $"es-job-{Guid.NewGuid():N}.sh");

            try
            {
                // The job's own output, and the reason the start info is "detached": nothing here
                // will pump a pipe, so the script redirects itself. `exec` replaces the shell, so
                // everything the command prints — and everything its children print — lands in the
                // file even if the command is only what starts the real work.
                string logPath = Path.Combine(EngineJobs.Directory(), $"job-{Guid.NewGuid():N}.log");

                File.WriteAllText(scriptPath, $"exec >>'{logPath}' 2>&1\n{command}\n");

                ProcessStartInfo start = BuildStartInfo(workingDirectory, null, timeoutSeconds, scriptPath, true);

                // The caller owns the log path, and hands it to the script AND to the registry, so the
                // handle a caller is given names the file the command is actually writing.
                bool started = EngineJobs.Start(start, scriptPath, logPath, command, workingDirectory, out output);

                if (!started)
                    TryDeleteScript(scriptPath);

                return started;
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to start a background command", exc);

                TryDeleteScript(scriptPath);

                output = $"Could not start a background command: {exc.Message}";

                return false;
            }
        }

        /// <summary>
        /// Remove a job's script file when it never started — a started job's file is cleaned up by
        /// <see cref="EngineJobs"/> when the process exits (bash still has to read it).
        /// </summary>
        private static void TryDeleteScript(string scriptPath)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(scriptPath) && File.Exists(scriptPath))
                    File.Delete(scriptPath);
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to remove a background job's script file: {exc.Message}");
            }
        }

        private static bool IsTrue(string value)
        {
            return !string.IsNullOrWhiteSpace(value)
                   && string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        }

        private static bool Execute(string command, string workingDirectory, string standardInput, out string output)
        {
            output = string.Empty;

            int timeoutSeconds = ReadSetting(TIMEOUT_SETTING, DEFAULT_TIMEOUT_SECONDS);
            string scriptPath = Path.Combine(Path.GetTempPath(), $"es-terminal-{Guid.NewGuid():N}.sh");

            try
            {
                return ExecuteScript(command, workingDirectory, standardInput, timeoutSeconds, scriptPath, out output);
            }
            finally
            {
                // A command that leaves its own script behind in /tmp is litter, and litter an
                // agent can accumulate without limit.
                try
                {
                    if (File.Exists(scriptPath))
                        File.Delete(scriptPath);
                }
                catch (Exception exc)
                {
                    Logging.Warn($"Failed to remove a terminal script file: {exc.Message}");
                }
            }
        }

        /// <summary>
        /// Build the process the command runs as. Shared by the foreground and background paths, so
        /// the environment policy cannot drift between them: a background job is the SAME command in
        /// the SAME environment, only watched by someone else.
        ///
        /// ⚠️ The command travels in a FILE, not in an argument.
        ///
        /// netstandard2.0 has no ArgumentList, so the only way to pass arguments is a string that the
        /// runtime re-parses — and it consumed the quotes around the command, so `echo
        /// hello-from-terminal` reached bash as a syntax error: the first real run failed on the
        /// simplest possible command. A file has no quoting to get wrong, and a multi-line command
        /// then works for free.
        /// </summary>
        private static ProcessStartInfo BuildStartInfo(string workingDirectory, string standardInput,
            int timeoutSeconds, string scriptPath, bool detached)
        {
            // coreutils `timeout` does two things this needs and .NET here cannot: it runs the
            // command in its own process group, and on expiry it signals the GROUP rather than
            // just the shell — so a build's compiler children die with it instead of holding
            // the working directory afterwards. Killing the wrong group would take this engine
            // down, which is the other reason not to do it by hand.
            string runner = new[] { "/usr/bin/timeout", "/bin/timeout" }.FirstOrDefault(File.Exists);

            ProcessStartInfo start = new ProcessStartInfo()
            {
                FileName = runner ?? "/bin/bash",
                // Only our own generated path is ever interpolated, so nothing a model wrote is
                // parsed as an argument. Not a login shell either: a login shell sources profile
                // files, which is another way for the environment to arrive carrying things this
                // deliberately withheld.
                Arguments = runner == null
                    ? $"\"{scriptPath}\""
                    : $"--signal=TERM --kill-after=5 {timeoutSeconds} \"/bin/bash\" \"{scriptPath}\"",
                WorkingDirectory = workingDirectory,

                // A detached job writes its own output through the script (an `exec` redirect), so
                // there is nobody here to pump a pipe — and a pipe nobody reads would block the job
                // the moment it printed more than a buffer's worth.
                RedirectStandardOutput = !detached,
                RedirectStandardError = !detached,
                RedirectStandardInput = !detached && !string.IsNullOrEmpty(standardInput),
                UseShellExecute = false,
                CreateNoWindow = true
            };

            start.Environment.Clear();

            foreach (string name in ENVIRONMENT_ALLOW_LIST)
            {
                string value = Environment.GetEnvironmentVariable(name);

                if (!string.IsNullOrEmpty(value) && !SECRET_LOOKING_NAME.IsMatch(name))
                    start.Environment[name] = value;
            }

            // Say so plainly rather than letting a build fail for a reason nobody can see.
            start.Environment["ES_TERMINAL"] = "1";

            AddGitAskPass(start.Environment, ESEngineImpl.ConfigurationValue(GIT_ASKPASS_SETTING, string.Empty));

            return start;
        }

        private static bool ExecuteScript(string command, string workingDirectory, string standardInput,
            int timeoutSeconds, string scriptPath, out string output)
        {
            output = string.Empty;

            File.WriteAllText(scriptPath, command);

            ProcessStartInfo start = BuildStartInfo(workingDirectory, standardInput, timeoutSeconds, scriptPath, false);

            var stopwatch = Stopwatch.StartNew();

            using (Process process = new Process() { StartInfo = start })
            {
                try
                {
                    process.Start();
                }
                catch (Exception exc)
                {
                    output = $"Could not start a shell: {exc.Message}";

                    return false;
                }

                Task<string> standardOut = process.StandardOutput.ReadToEndAsync();
                Task<string> standardError = process.StandardError.ReadToEndAsync();

                if (!string.IsNullOrEmpty(standardInput))
                {
                    try
                    {
                        process.StandardInput.Write(standardInput);
                        process.StandardInput.Close();
                    }
                    catch (Exception exc)
                    {
                        Logging.Warn($"Failed to write stdin to a terminal command: {exc.Message}");
                    }
                }

                // A backstop past the runner's own expiry: if even `timeout` has not returned,
                // something is uninterruptible, and the call still has to end.
                bool finished = process.WaitForExit((timeoutSeconds + 15) * 1000);

                if (!finished)
                {
                    try
                    {
                        process.Kill();
                    }
                    catch (Exception exc)
                    {
                        Logging.Warn($"Failed to kill a terminal command that outlived its timeout: {exc.Message}");
                    }

                    process.WaitForExit(10000);
                }

                stopwatch.Stop();

                string outText = SafeResult(standardOut);
                string errorText = SafeResult(standardError);

                StringBuilder builder = new StringBuilder();

                // 124 is coreutils' own word for "the command was killed at the timeout"; 137 is
                // a SIGKILL, which is what --kill-after produces when TERM was ignored.
                bool timedOut = !finished || process.ExitCode == 124 || process.ExitCode == 137;

                builder.AppendLine(timedOut
                    ? $"TIMED OUT after {timeoutSeconds}s and was killed — with its whole process group — in {workingDirectory}"
                    : $"exit {process.ExitCode} — {stopwatch.Elapsed.TotalSeconds:0.#}s in {workingDirectory}");

                builder.AppendLine(Trim(Redact(outText)));

                if (!string.IsNullOrWhiteSpace(errorText))
                    builder.AppendLine("stderr:").AppendLine(Trim(Redact(errorText)));

                output = Bound(builder.ToString());

                return !timedOut && process.ExitCode == 0;
            }
        }

        #endregion

        #region Policy

        /// <summary>
        /// Why this command is refused, or null. Checked before anything is started.
        ///
        /// ⚠️ Internal rather than private so the rules can be pinned without a live shell: the refusals
        /// are the part that must hold, and <c>allowMainPush</c> makes the branch rule a function of two
        /// arguments that a test can call both ways.
        /// </summary>
        internal static string Refuse(string command, bool allowMainPush)
        {
            foreach ((Regex pattern, string why) in REFUSED)
            {
                if (pattern.IsMatch(command))
                    return why;
            }

            return RefusePushToProtectedBranch(command, allowMainPush);
        }

        /// <summary>
        /// The branch rule, enforced where commands actually run.
        ///
        /// It is not enough to write "push a branch, never main" in a skill: an agent holding a
        /// shell can type `git push origin main` directly, and a rule that only exists on the
        /// polite path is decoration.
        ///
        /// ⚠️ This is the one rule here that is **per agent**. <paramref name="allowMainPush"/> is the
        /// caller's <see cref="MAIN_PUSH_GRANT"/>, resolved from the agent's own tool list: the CTO may
        /// publish, and everyone else is refused exactly as before. A force push is refused regardless —
        /// the grant is permission to ship a commit, not to rewrite one.
        /// </summary>
        private static string RefusePushToProtectedBranch(string command, bool allowMainPush)
        {
            if (!Regex.IsMatch(command, @"\bgit\b[^\n|;&]*\bpush\b", RegexOptions.IgnoreCase))
                return null;

            if (Regex.IsMatch(command, @"\s--force\b|\s-f\b", RegexOptions.IgnoreCase))
                return "a force push rewrites history someone else may already have — that is refused for "
                       + "every agent, whatever grants it holds";

            // Token-wise, not substring: `my-main-fix` is a perfectly good branch name and a
            // substring test would refuse it.
            foreach (string token in command.Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = token.Trim('"', '\'');

                int colon = candidate.LastIndexOf(':');
                if (colon >= 0)
                    candidate = candidate.Substring(colon + 1);

                if (candidate.StartsWith("refs/heads/", StringComparison.OrdinalIgnoreCase))
                    candidate = candidate.Substring("refs/heads/".Length);

                if (PROTECTED_BRANCHES.Any(b => string.Equals(b, candidate, StringComparison.OrdinalIgnoreCase)))
                {
                    if (allowMainPush)
                        continue;

                    return $"pushing to [{candidate}] is refused: a push to that branch DEPLOYS TO PRODUCTION in one of "
                           + $"these repositories. Push a named branch instead, and let a person merge it — or hold the "
                           + $"{MAIN_PUSH_GRANT} grant, which is what lets an agent publish deliberately.";
                }
            }

            return null;
        }

        /// <summary>
        /// Where the command runs. Only inside the roots this host declares, so a command cannot
        /// wander into /etc or the service directory by naming it, and a relative path resolves
        /// against the first root.
        /// </summary>
        /// <summary>The roots a command — or a file operation — may touch.</summary>
        internal static List<string> Roots() => AllowedRoots();

        /// <summary>
        /// Resolve a path inside the roots, by the same rules the shell uses, so `~`, a relative path and
        /// an absolute one mean the same thing to both. The path need NOT exist: a tool that creates a
        /// file has to resolve it before it is there.
        /// </summary>
        internal static bool TryResolveWithinRoots(string requested, out string resolved, out string error) =>
            TryResolveWorkingDirectory(requested, out resolved, out error);

        /// <summary>
        /// The same resolution as <see cref="TryResolveWithinRoots"/>, kept separate because the shell
        /// also uses it to pick a starting directory.
        /// </summary>
        private static bool TryResolveWorkingDirectory(string requested, out string resolved, out string error)
        {
            resolved = string.Empty;
            error = string.Empty;

            List<string> roots = AllowedRoots();

            if (roots.Count == 0)
            {
                error = $"No terminal roots are configured ({ROOTS_SETTING}) and the default roots do not exist.";

                return false;
            }

            if (string.IsNullOrWhiteSpace(requested))
            {
                resolved = roots[0];

                return true;
            }

            string candidate = ExpandHome(requested.Trim(),
                Environment.GetEnvironmentVariable("HOME")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

            if (!Path.IsPathRooted(candidate))
                candidate = Path.Combine(roots[0], candidate);

            // Resolve first, then compare: a symlink or a `..` must not be able to land outside.
            try
            {
                candidate = Path.GetFullPath(candidate);
            }
            catch (Exception exc)
            {
                error = $"That directory cannot be resolved: {exc.Message}";

                return false;
            }

            foreach (string root in roots)
            {
                if (candidate == root || candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    resolved = candidate;

                    return true;
                }
            }

            error = $"Refused: [{requested}] is outside the directories an agent may work in "
                    + $"({string.Join(", ", roots)}). Name a path inside one of those, or omit '{CWD_PARAM}'.";

            return false;
        }

        /// <summary>
        /// Expand a leading <c>~</c> to the home directory.
        ///
        /// `~` is not a rooted path on Unix, so it used to be appended to the first root and became
        /// `~/repos/~/repos/FeFilings/SB` — a real run hit exactly that, and "the
        /// checkout" is how anyone would name it. `HOME` is read rather than assumed because this
        /// host's service user is not always the one that owns the roots.
        /// </summary>
        internal static string ExpandHome(string path, string home)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(home))
                return path ?? string.Empty;

            if (path == "~")
                return home;

            return path.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(home, path.Substring(2)) : path;
        }

        private static List<string> AllowedRoots()
        {
            List<string> roots = new List<string>();

            string configured = ESEngineImpl.ConfigurationValue(ROOTS_SETTING, string.Empty);

            if (!string.IsNullOrWhiteSpace(configured))
            {
                foreach (string root in configured.Split(','))
                {
                    if (!string.IsNullOrWhiteSpace(root))
                        roots.Add(Path.GetFullPath(Environment.ExpandEnvironmentVariables(root.Trim().Replace("~", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))));
                }

                return roots.Where(Directory.Exists).ToList();
            }

            // Order matters: callers take roots[0] as the default working directory (`TryResolveWorkingDirectory`)
            // and generated images are written under it (`EngineImageGeneration`). That must stay `repos` — the
            // checkout — so `tools` goes between the defaults rather than before them.
            return ExistingRoots(
                DefaultRootCandidates(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
                Directory.Exists);
        }

        /// <summary>
        /// The roots an agent gets when TERMINALROOTS is not configured, IN ORDER.
        ///
        /// `repos` first because it is the default working directory and where a checkout lives;
        /// `tools` after it, for installed toolchains — an SDK does not belong beside the tree agents clone,
        /// worktree into and `git clean` through; `/tmp` last as scratch, which is wiped with the container.
        /// Pure: nothing here touches the filesystem, so a test can assert the order.
        /// </summary>
        internal static List<string> DefaultRootCandidates(string home)
        {
            return new List<string>
            {
                Path.Combine(home, "repos"),
                Path.Combine(home, "tools"),
                "/tmp"
            };
        }

        /// <summary>
        /// Keep the candidates that actually exist, expanded to full paths. A directory nobody has created yet
        /// is skipped rather than handed to an agent as a root it cannot enter.
        /// </summary>
        internal static List<string> ExistingRoots(List<string> candidates, Func<string, bool> directoryExists)
        {
            List<string> roots = new List<string>();

            foreach (string candidate in candidates)
            {
                if (directoryExists(candidate))
                    roots.Add(Path.GetFullPath(candidate));
            }

            return roots;
        }

        #endregion

        #region Output hygiene

        /// <summary>
        /// Remove any secret this engine holds from what is about to be handed to the model.
        ///
        /// ⚠️ This is a seatbelt, not a boundary. A command can base64 a token, or post it
        /// somewhere — a scrubber cannot stop that, and pretending otherwise would be the most
        /// dangerous thing in this file. What it DOES stop is the easy case: `cat
        /// ~/.secrets/skills/repo-workbench.env`, which no amount of environment scrubbing can
        /// prevent, because the model and the secrets are the same user.
        /// </summary>
        internal static string Redact(string text) =>
            Redact(text, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".secrets"));

        /// <summary>
        /// The same pass over an explicit secrets root, so the rule is testable without
        /// writing into the estate's real ~/.secrets.
        /// </summary>
        internal static string Redact(string text, string secretsRoot)
        {
            if (string.IsNullOrEmpty(text))
                return text;

            foreach (string secret in KnownSecrets(secretsRoot))
            {
                if (text.Contains(secret))
                    text = text.Replace(secret, "[redacted]");
            }

            return text;
        }

        private static IEnumerable<string> KnownSecrets() =>
            KnownSecrets(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".secrets"));

        private static IEnumerable<string> KnownSecrets(string secretsRoot)
        {
            List<string> secrets = new List<string>();

            try
            {
                // The two directories that matter are the root itself and its skills/ child,
                // both relative to the root rather than to HOME — which is what lets a test
                // point this at a temp tree instead of the estate's real secrets.
                string root = secretsRoot;

                List<string> files = new List<string>();

                foreach (string directory in new[] { root, Path.Combine(root, "skills") })
                {
                    if (Directory.Exists(directory))
                        files.AddRange(Directory.GetFiles(directory, "*.env"));
                }

                foreach (string file in files)
                {
                    foreach (string line in File.ReadAllLines(file))
                    {
                        int equals = line.IndexOf('=');

                        if (equals <= 0)
                            continue;

                        string value = line.Substring(equals + 1).Trim().Trim('"', '\'');

                        // Short values would redact ordinary text into nonsense.
                        if (value.Length >= 8)
                            secrets.Add(value);
                    }
                }

                // Key and certificate material is a FILE, not a KEY=value line, so the loop
                // above cannot see it: <secrets>/skills/<skill>/<name>, one directory per
                // skill. Redact its body lines individually — a 64-character base64 line is
                // what leaks if an agent cats a key, and the BEGIN/END markers are not
                // secret and stay legible so a transcript still shows WHAT was read.
                foreach (string directory in Directory.Exists(Path.Combine(root, "skills"))
                             ? Directory.GetDirectories(Path.Combine(root, "skills"))
                             : Array.Empty<string>())
                {
                    foreach (string file in Directory.GetFiles(directory))
                    {
                        if (file.EndsWith(".env", StringComparison.OrdinalIgnoreCase))
                            continue;

                        foreach (string line in File.ReadAllLines(file))
                        {
                            string body = line.Trim();

                            if (body.Length < 24 || body.StartsWith("-----", StringComparison.Ordinal))
                                continue;

                            secrets.Add(body);
                        }
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to read the secret values to redact from a terminal result: {exc.Message}");
            }

            return secrets;
        }

        private static string Bound(string text)
        {
            string[] lines = text.Split('\n');

            if (lines.Length > MAX_OUTPUT_LINES)
                text = string.Join("\n", lines.Take(MAX_OUTPUT_LINES))
                       + $"\n… {lines.Length - MAX_OUTPUT_LINES} more line(s): run the command again and pipe it "
                       + "through `tail`, or write the full output to a file and read the part you need.";

            if (text.Length > MAX_OUTPUT_CHARS)
                text = text.Substring(0, MAX_OUTPUT_CHARS)
                       + $"\n… truncated at {MAX_OUTPUT_CHARS} characters; narrow the command or redirect it to a file.";

            return text.TrimEnd();
        }

        private static string Trim(string text) =>
            text.Length > MAX_OUTPUT_CHARS ? text.Substring(0, MAX_OUTPUT_CHARS) + " … (trimmed)" : text;

        private static string SafeResult(Task<string> task)
        {
            try
            {
                return task.Wait(5000) ? task.Result : string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        #endregion

        #region Helpers

        private static string ReadValue(Configuration config, string key)
        {
            if (config == null)
                return string.Empty;

            foreach (ConfigPair pair in config.Pairs)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value;
            }

            return string.Empty;
        }

        /// <summary>The command, short enough for a log line.</summary>
        private static string Summarise(string command)
        {
            string flat = Regex.Replace(command ?? string.Empty, @"\s+", " ").Trim();

            return flat.Length <= 160 ? flat : flat.Substring(0, 160) + "…";
        }

        /// <summary>
        /// Give git a way to authenticate without this process ever holding the credential.
        ///
        /// GIT_ASKPASS_REQUIRE=force matters: without it git asks the terminal first, and with a
        /// redirected stdin there is no terminal to ask. GIT_TERMINAL_PROMPT=0 turns "hang forever
        /// waiting for a password nobody can type" into an error the agent can read and report.
        /// </summary>
        internal static void AddGitAskPass(IDictionary<string, string> environment, string askPassPath)
        {
            if (environment == null || string.IsNullOrWhiteSpace(askPassPath))
                return;

            string path = askPassPath.Trim();

            // A path that is not there would turn every git call into a confusing credential
            // failure, so leave git exactly as it was rather than half-configuring it.
            if (!File.Exists(path))
                return;

            environment["GIT_ASKPASS"] = path;
            environment["GIT_ASKPASS_REQUIRE"] = "force";
            environment["GIT_TERMINAL_PROMPT"] = "0";
        }

        private static int ReadSetting(string key, int fallback)
        {
            try
            {
                string raw = ESEngineImpl.ConfigurationValue(key, string.Empty);

                if (!string.IsNullOrWhiteSpace(raw) && int.TryParse(raw.Trim(), out int parsed) && parsed > 0)
                    return parsed;
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to read the [{key}] setting", exc);
            }

            return fallback;
        }

        #endregion
    }
}