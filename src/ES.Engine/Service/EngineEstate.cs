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
    /// An estate host other than this one, reached deliberately.
    ///
    /// This is the second half of the agent's hands. <see cref="EngineTerminal"/> gives it a shell on
    /// the box the harness runs on; this gives it a *named* host elsewhere on the home network,
    /// through the estate master key, with every rule in engine code.
    ///
    /// Why a separate tool rather than a `host` argument on run_command: granting a shell on the
    /// estate must be a deliberate act by the owner. run_command is held by more than one agent, and
    /// adding `host` to it would have widened all of them to the whole LAN at once — the same
    /// reasoning that keeps run_command out of the empty-tool-list default.
    ///
    /// P1 is PROBE MODE ONLY, and that is a design decision, not a stub:
    ///
    ///   * the command must be a **read-only verb from an allow-list** — there is no way to phrase
    ///     "restart nginx" in this mode, so an agent cannot reach a change it has not been given;
    ///   * **no shell metacharacters at all** (`;`, `|`, `>`, `$(`, backticks, quotes, newlines).
    ///     "Read-only until you append `&& rm -rf`" is the whole failure class this removes, and it
    ///     is cheaper to refuse those characters than to reason about them;
    ///   * a short list of secret-bearing paths is refused outright, because a probe can run
    ///     `sudo cat`, and `cat /etc/shadow` is a read that must not come back through a model.
    ///
    /// `exec` mode (arbitrary commands, snapshot-first, with the change protocol) is P2 of
    /// `plans/START_HERE_run_on_host_plan.md` and IS implemented: any command, but only on a host the
    /// owner has opened for writing, with an /etc snapshot taken immediately before, a refusal set for
    /// the exposed surface and the PKI, and a required `verify` when a service is touched. `patch_on_host`
    /// (P3) is the same discipline for one piece of text in one file.
    ///
    /// ⚠️ What this is not: a boundary against a hostile model. The key is root on the LAN and an
    /// agent that can run any approved read can still learn a great deal. The honest limits are the
    /// allow-list, the journal, and the owner's ability to delete one line from a host's
    /// authorized_keys and revoke everything instantly.
    /// </summary>
    internal static class EngineEstate
    {
        #region Constants

        public const string HOST_PARAM = "host";
        public const string COMMAND_PARAM = "command";
        public const string MODE_PARAM = "mode";
        public const string VERIFY_PARAM = "verify";
        public const string PATH_PARAM = "path";
        public const string OLD_PARAM = "old";
        public const string NEW_PARAM = "new";

        /// <summary>A file larger than this is not a config file, and the whole content travels
        /// through this tool twice (read, then write) — so it is refused rather than half-done.</summary>
        const int MAX_PATCH_BYTES = 2_000_000;

        public const string PROBE_MODE = "probe";
        public const string EXEC_MODE = "exec";

        /// <summary>Not a mode of `run_on_host`: the journal label for `patch_on_host`, which is a
        /// change like exec and must read as one in the log.</summary>
        public const string PATCH_MODE = "patch";

        /// <summary>
        /// The hosts an agent may name: `name=address` pairs, comma separated. A NAME, never an
        /// address, so the model cannot invent a target — and config rather than a fetched file,
        /// because an allow-list that depends on a network fetch fails open or fails closed at the
        /// worst possible moment. The names match the ids in the portal's devices.json.
        ///
        /// Empty by default: with no hosts declared, this tool can reach nothing at all.
        /// </summary>
        const string HOSTS_SETTING = "ESTATEHOSTS";

        const string TIMEOUT_SETTING = "ESTATETIMEOUTSECONDS";
        const int DEFAULT_TIMEOUT_SECONDS = 60;

        /// <summary>
        /// Hosts an agent may CHANGE, by name. Read-only reach is ESTATEHOSTS; this is the smaller
        /// list the owner has decided an agent may write to. Owner's call, 2026-09-29: the agent
        /// needs power to maintain the boxes, so this carries all four — and it is the single line
        /// to edit to take that power away from one of them.
        /// </summary>
        const string WRITE_HOSTS_SETTING = "ESTATEWRITEHOSTS";

        /// <summary>
        /// Hosts where an agent may also write the EXPOSED SURFACE: a vhost, and the reload that publishes it.
        ///
        /// ⚠️ A separate list from the write hosts on purpose. Deploying a service is the flow that needs it —
        /// the app binds loopback, Nginx fronts it, and the vhost is the difference between a service that
        /// exists and a service that is reachable — but on a box whose every port the internet can reach, the
        /// vhost IS the access control. So it is a second decision rather than part of the first one, and
        /// empty means nobody, the same as every other list here.
        /// </summary>
        const string DEPLOY_HOSTS_SETTING = "ESTATEDEPLOYHOSTS";

        const string EXEC_TIMEOUT_SETTING = "ESTATEEXECTIMEOUTSECONDS";
        const int DEFAULT_EXEC_TIMEOUT_SECONDS = 300;

        /// <summary>The snapshot that must exist before a change. Reused rather than reimplemented:
        /// the owner can run the same script by hand, and a restore is the same artefact either way.</summary>
        const string SNAPSHOT_SCRIPT = "~/ops/estate-snapshot/snapshot.sh";

        /// <summary>The key that makes an agent an identity on the estate. Owner decision,
        /// 2026-09-28: it lives on this host and nowhere else.</summary>
        const string KEY_PATH = "~/.ssh/id_rsa_master";

        /// <summary>
        /// The account an estate SSH call runs as. A SETTING, not a constant: this harness is deployed
        /// by more than one operator, and a compiled-in user name is one deployment's identity shipped to
        /// everyone. The default is the account the service itself runs under, which is right for a
        /// single-user install and is overridden where it is not.
        /// </summary>
        const string SSH_USER_SETTING = "ESTATESSHUSER";
        const int CONNECT_TIMEOUT_SECONDS = 8;

        const int MAX_OUTPUT_LINES = 200;
        const int MAX_OUTPUT_CHARS = 24000;

        /// <summary>
        /// A shell metacharacter, a quote, or a line break. Every one of these is refused: the
        /// command is passed to the remote as a script on stdin, and a script that cannot contain
        /// `;` or `|` or `$` cannot chain a second thought onto an approved first one.
        ///
        /// `?` is deliberately NOT in this set — a URL's query string needs it, and a
        /// single-character wildcard cannot chain anything. `*`, `[` and `]` ARE refused: a glob is
        /// how a read of one known file becomes a read of whatever happens to match.
        /// </summary>
        static readonly Regex SHELL_CHARACTERS = new Regex(@"[;&|<>`$(){}\[\]!*~\\""'#\n\r]", RegexOptions.Compiled);

        /// <summary>Reads that must not travel. Short on purpose — every entry here is a file whose
        /// contents are a credential, and the list is the difference between "the agent can look at
        /// the box" and "the agent can read the box's secrets into a transcript".</summary>
        static readonly (Regex Pattern, string Why)[] REFUSED_PATHS =
        {
            (new Regex(@"/etc/(g?shadow)", RegexOptions.IgnoreCase), "that file holds password hashes"),
            (new Regex(@"/\.ssh/id_|/\.ssh/.*_key|/\.ssh/identity", RegexOptions.IgnoreCase), "that is a private key"),
            (new Regex(@"/etc/ssl/private|\.pem\b|\.key\b|\.pfx\b|\.p12\b", RegexOptions.IgnoreCase), "that is private key material"),
            (new Regex(@"(^|/)\.secrets(/|\b)|/\.env\b|\.env$", RegexOptions.IgnoreCase), "that file holds credentials"),
            (new Regex(@"^/root\b|/root/", RegexOptions.IgnoreCase), "the root home directory is not a probe target")
        };

        /// <summary>
        /// The programs a probe may use. Everything here reads; none of them can change a box by
        /// itself, and the sub-verb rules below close the few that have a writing form.
        /// </summary>
        static readonly string[] PROBE_PROGRAMS =
        {
            "systemctl", "journalctl", "df", "du", "ls", "cat", "head", "tail", "wc",
            "ss", "ip", "uptime", "hostname", "uname", "free", "crontab", "nginx",
            "docker", "dpkg", "apt", "curl",

            // ⚠️ grep and friends, which the list went without and should not have. An agent that wants
            // three lines out of a file it has been refused the tool for does the only thing left and
            // `cat`s the whole thing — which it then carries in its context for the rest of the run. The
            // CTO did exactly that on orin-nano: refused `grep`, read an 11 KB page to find one row, and
            // paid for it in every step afterwards. These only read.
            "grep", "rg", "stat", "file"
        };

        /// <summary>Where the remote program's own sub-verb decides, the allowed ones.</summary>
        static readonly Dictionary<string, string[]> PROBE_SUBVERBS = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "systemctl", new[] { "is-active", "is-enabled", "is-failed", "status", "show", "cat",
                                   "list-units", "list-unit-files", "list-timers", "list-dependencies",
                                   "--failed", "--version" } },
            { "nginx",     new[] { "-t", "-T", "-v", "-V" } },
            { "docker",    new[] { "ps", "images", "inspect", "version", "info", "logs", "stats", "system", "--version" } },
            { "dpkg",      new[] { "-l", "--list", "-s", "--status", "-L", "--listfiles", "--get-selections" } },
            { "apt",       new[] { "list", "show", "policy" } },
            { "crontab",   new[] { "-l" } }
        };

        /// <summary>`sudo -n` is allowed for these, because the read genuinely needs it. Nothing
        /// else in a probe may escalate: an agent that needs root to change something needs P2.</summary>
        static readonly string[] SUDO_PROGRAMS = { "journalctl", "ss", "nginx", "ls", "cat", "head", "tail", "du", "docker", "grep", "rg" };

        /// <summary>
        /// What an agent may never do, whatever mode it is in. Refused in `exec` too, because the
        /// owner's line is about *which changes are his* rather than about read versus write:
        /// the exposed surface and the PKI are his, and a box that goes down is one he has to
        /// drive to.
        /// </summary>
        static readonly (Regex Pattern, string Why)[] REFUSED_EXEC =
        {
            // The exposed surface: Nginx on the front-door host is what the internet reaches.
            (new Regex(@"/etc/(nginx/)?ssl|/etc/letsencrypt|\.htpasswd", RegexOptions.IgnoreCase),
             "that is TLS/authentication material for the exposed surface"),
            (new Regex(@"/var/www/homelab|services\.json", RegexOptions.IgnoreCase),
             "the welcome page and its service list are part of the exposed surface"),
            (new Regex(@"fe-ca|/ops/ca|/ops/pki-publish|certificate-authority", RegexOptions.IgnoreCase),
             "that is the certificate authority — the owner's, not an agent's"),
            (new Regex(@"\b(ufw|iptables|ip6tables|nft)\b", RegexOptions.IgnoreCase),
             "firewall state decides what is reachable — that is an exposure decision, not maintenance"),

            // Opening a listener is the same decision as a vhost change.
            (new Regex(@"\b(nc|ncat|netcat)\b[^\n]*\s-l|\bsocat\b|\bhttp\.server\b|\bpython3?\s+-m\s+http", RegexOptions.IgnoreCase),
             "that opens a new listener, which is a decision about what is exposed"),
            (new Regex(@"\bdocker\s+(run|compose\s+up)\b", RegexOptions.IgnoreCase),
             "starting a container can open a listener; do it with the owner"),

            // The harness's own units, and taking the box down.
            (new Regex(@"\bsystemctl\s+(stop|restart|disable|mask|kill)\b[^\n]*\b(esengine|esroutine|llmproxy|escentral|estate-snapshot)\b", RegexOptions.IgnoreCase),
             "that stops part of the harness itself"),
            (new Regex(@"\b(shutdown|reboot|halt|poweroff)\b", RegexOptions.IgnoreCase),
             "that takes the host down, and the owner is not standing next to it"),
            (new Regex(@"\bmkfs\b|\bdd\b[^\n]*of=/dev/", RegexOptions.IgnoreCase),
             "that writes to raw devices"),
            (new Regex(@"\b:\s*\(\s*\)\s*\{", RegexOptions.IgnoreCase),
             "that is a fork bomb")
        };

        /// <summary>
        /// What an agent may do only on a host in <see cref="DEPLOY_HOSTS_SETTING"/>.
        ///
        /// These two were refused outright until deploying a service became agent work. A vhost is the
        /// exposed surface — on a box every port of which the internet can reach, it IS the access control —
        /// so the owner keeps the last word for every host that has not been named here. TLS material, the
        /// certificate authority, the firewall, the welcome page, the harness's own units and taking a host
        /// down stay refused everywhere, in both lists' shadow.
        /// </summary>
        static readonly (Regex Pattern, string Why)[] REFUSED_EXEC_UNLESS_DEPLOY =
        {
            (new Regex(@"/etc/nginx/(sites-available|sites-enabled)", RegexOptions.IgnoreCase),
             $"that is the exposed surface — a vhost is the access control of a box the internet can reach. Only "
             + $"a host named in {DEPLOY_HOSTS_SETTING} may be deployed to; propose it for the others"),
            (new Regex(@"\bnginx\b[^\n]*\b(reload|restart|stop|start)\b|\bsystemctl\s+(reload|restart|stop|start)\b[^\n]*\bnginx\b", RegexOptions.IgnoreCase),
             $"reloading Nginx is what publishes a vhost to the exposed surface, so it needs the same permission "
             + $"as writing one ({DEPLOY_HOSTS_SETTING})")
        };

        /// <summary>
        /// A command that changes a service has to say how it will be checked. The plan's rule —
        /// "an exec that changes a service is not complete until the named verify line has been
        /// run" — enforced at the point of the call rather than remembered afterwards.
        /// </summary>
        static readonly Regex CHANGES_A_SERVICE = new Regex(
            @"\bsystemctl\s+(start|stop|restart|reload|enable|disable|mask|unmask|daemon-reload)\b" +
            @"|\bservice\s+\S+\s+(start|stop|restart|reload)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        #endregion

        #region Entry point

        internal static bool RunOnHost(Configuration inputs, out string output)
        {
            output = string.Empty;

            string host = ReadValue(inputs, HOST_PARAM);
            string mode = ReadValue(inputs, MODE_PARAM);
            string command = ReadValue(inputs, COMMAND_PARAM);
            string verify = ReadValue(inputs, VERIFY_PARAM);

            if (string.IsNullOrWhiteSpace(host))
            {
                output = $"'{HOST_PARAM}' is required: name an estate host. Known hosts: {DeclaredHostNames()}";

                return false;
            }

            if (string.IsNullOrWhiteSpace(command))
            {
                output = $"'{COMMAND_PARAM}' is required: give the command to run on {host.Trim()}.";

                return false;
            }

            if (!TryResolveHost(host, out string name, out string address, out string hostError))
            {
                output = hostError;

                return false;
            }

            string wanted = string.IsNullOrWhiteSpace(mode) ? PROBE_MODE : mode.Trim();

            // `background: true` starts the work and hands back a job handle instead of waiting. Which
            // is worth it varies by mode — a long read, or a deploy that outlives a run — but the POLICY
            // does not: it is the same refusal, the same snapshot and the same verify either way.
            bool background = IsTrue(ReadValue(inputs, EngineTerminal.BACKGROUND_PARAM));

            if (string.Equals(wanted, EXEC_MODE, StringComparison.OrdinalIgnoreCase))
                return background
                    ? RunExecBackground(name, address, command, verify, out output)
                    : RunExec(name, address, command, verify, out output);

            if (!string.Equals(wanted, PROBE_MODE, StringComparison.OrdinalIgnoreCase))
            {
                output = $"Unknown mode '{wanted}'. This engine has '{PROBE_MODE}' (read-only, the default) and "
                         + $"'{EXEC_MODE}' (change a host the owner has opened to you, which needs a snapshot and, "
                         + "for a service, a `verify` command).";

                return false;
            }

            string refusal = Refuse(command);

            if (refusal != null)
            {
                LogCall(name, PROBE_MODE, command, -1, refusal);

                output = $"Refused: {refusal}. Command: {Summarise(command)}";

                return false;
            }

            if (background)
                return RunProbeBackground(name, address, command, out output);

            return Execute(name, address, command, PROBE_MODE,
                           ReadSetting(TIMEOUT_SETTING, DEFAULT_TIMEOUT_SECONDS), out output);
        }

        /// <summary>
        /// Change a host, in the one order that leaves a way back: snapshot, then change, then
        /// verify. Every step is checked here rather than left to the caller's memory, because the
        /// failure this protects against — a box changed with nothing to restore — is silent until
        /// it is too late to be cheap.
        /// </summary>
        private static bool RunExec(string name, string address, string command, string verify, out string output)
        {
            output = string.Empty;

            string refusal = RefuseExecRun(name, command, verify, out string snapshotNote);

            if (refusal != null)
            {
                output = refusal;

                return false;
            }

            StringBuilder builder = new StringBuilder();

            builder.AppendLine($"Snapshot taken first on {name}: {snapshotNote}");

            bool ok = Execute(name, address, command, EXEC_MODE,
                              ReadSetting(EXEC_TIMEOUT_SETTING, DEFAULT_EXEC_TIMEOUT_SECONDS), out string changeOutput);

            builder.AppendLine(changeOutput);

            if (!string.IsNullOrWhiteSpace(verify))
            {
                // The verify runs as a PROBE: it needs the snapshot tag not at all, and running it
                // through the read-only rules means the proof itself cannot become a second change.
                string verifyRefusal = Refuse(verify);

                if (verifyRefusal != null)
                {
                    builder.AppendLine($"verify not run — refused: {verifyRefusal}");

                    LogCall(name, EXEC_MODE, $"{command}  [verify refused]", -1, verifyRefusal);
                }
                else
                {
                    bool verified = Execute(name, address, verify, PROBE_MODE,
                                            ReadSetting(TIMEOUT_SETTING, DEFAULT_TIMEOUT_SECONDS), out string verifyOutput);

                    builder.AppendLine($"verify `{Summarise(verify)}` — {(verified ? "PASSED" : "FAILED")}:");
                    builder.AppendLine(verifyOutput);

                    LogCall(name, EXEC_MODE, $"{command}  [verify: {verify}]", verified ? 0 : 1,
                            verified ? null : "verify failed");
                }
            }

            output = Bound(builder.ToString());

            return ok;
        }

        /// <summary>
        /// The rules a host CHANGE must pass, in the one order that leaves a way back: the host is open
        /// to changes, the command is safe for it, a service change carries a verify, and the snapshot is
        /// taken. Returns the refusal (already journalled) or null with the snapshot note.
        ///
        /// Shared by the WATCHED change and the BACKGROUND one on purpose: those two must not be able to
        /// drift apart in what they check, because the check nobody runs is the one that matters — and a
        /// background change is exactly the one nobody is watching.
        /// </summary>
        private static string RefuseExecRun(string name, string command, string verify, out string snapshotNote)
        {
            snapshotNote = string.Empty;

            if (!IsWriteHost(name, ESEngineImpl.ConfigurationValue(WRITE_HOSTS_SETTING, string.Empty), out string writeError))
            {
                LogCall(name, EXEC_MODE, command, -1, "host is read-only");

                return writeError;
            }

            string refusal = RefuseExec(command, DeployOpen(name));

            if (refusal != null)
            {
                LogCall(name, EXEC_MODE, command, -1, refusal);

                return $"Refused: {refusal}. Command: {Summarise(command)}";
            }

            if (ChangesAService(command) && string.IsNullOrWhiteSpace(verify))
            {
                LogCall(name, EXEC_MODE, command, -1, "no verify given");

                return "Refused: that changes a service, so it needs a `verify` command — the read that proves "
                       + "it worked (for example `systemctl is-active <unit>`). A change nobody checked is a "
                       + $"change nobody knows about. Command: {Summarise(command)}";
            }

            // No snapshot, no change. Taken now rather than reused from this morning: the point is the
            // state that is about to be modified.
            if (!TrySnapshot(name, out snapshotNote))
            {
                LogCall(name, EXEC_MODE, command, -1, "snapshot failed");

                return $"Refused: no snapshot, no change. The /etc snapshot for {name} could not be taken: "
                       + $"{snapshotNote}";
            }

            return null;
        }

        /// <summary>
        /// Change a host WITHOUT watching it, and hand back a job handle.
        ///
        /// The whole reason this exists is a change that outlives a run — a deploy, a long rebuild. The
        /// safety order is unchanged and unshortened: the same <see cref="RefuseExecRun"/> rules run and
        /// the snapshot is taken BEFORE anything is started, because those are the parts that cannot be
        /// deferred. What IS deferred is the watching: the job's own script carries the **verify** after
        /// the command, so the proof still runs against the state the change left — it lands in the job's
        /// log instead of in the answer, which is why the log is named in the handle.
        /// </summary>
        private static bool RunExecBackground(string name, string address, string command, string verify, out string output)
        {
            output = string.Empty;

            string refusal = RefuseExecRun(name, command, verify, out string snapshotNote);

            if (refusal != null)
            {
                output = refusal;

                return false;
            }

            StringBuilder script = new StringBuilder();

            script.AppendLine(command);

            if (!string.IsNullOrWhiteSpace(verify))
            {
                // The verify runs under the PROBE rules even here, so the proof cannot become a second
                // change. A refused verify is reported in the log rather than silently dropped.
                string verifyRefusal = Refuse(verify);

                bool verified = verifyRefusal == null;

                script.AppendLine();
                script.AppendLine(verified
                    ? $"echo '--- verify: {Summarise(verify)} ---'"
                    : "echo '--- verify NOT run ---'");
                script.AppendLine(verified
                    ? verify
                    : $"echo {Escape(verifyRefusal)}");
            }

            return RunBackground(name, address, EXEC_MODE, script.ToString(),
                                 $"Snapshot taken first on {name}: {snapshotNote}", out output);
        }

        /// <summary>
        /// Read a host without watching it — a long scan or a full-disk read is the case, and it is the
        /// same read-only policy either way.
        /// </summary>
        private static bool RunProbeBackground(string name, string address, string command, out string output)
        {
            return RunBackground(name, address, PROBE_MODE, command, string.Empty, out output);
        }

        /// <summary>
        /// Start a host command detached and hand back a job handle (see <see cref="EngineJobs"/>).
        ///
        /// ⚠️ The script travels in a HEREDOC inside a local wrapper FILE, not as an argument and not on
        /// a pipe this process has to keep feeding: netstandard2.0 re-parses an Arguments string (the
        /// thing that once ate the quotes around a command), and a detached job has nobody to write to
        /// its stdin. The wrapper is a file, so there is no quoting to get wrong — the same reason
        /// <see cref="EngineTerminal"/> writes commands to files.
        /// </summary>
        private static bool RunBackground(string name, string address, string mode, string script,
                                          string preamble, out string output)
        {
            output = string.Empty;

            int lifetime = EngineJobs.LifetimeSeconds();

            if (!TrySshStart(address, lifetime, out _, out string keyPath, out string keyError))
            {
                LogCall(name, mode, script, -1, "no key");

                output = keyError;

                return false;
            }

            string timeout = new[] { "/usr/bin/timeout", "/bin/timeout" }.FirstOrDefault(File.Exists);
            string logPath = Path.Combine(EngineJobs.Directory(), $"job-{Guid.NewGuid():N}.log");
            string wrapperPath = Path.Combine(Path.GetTempPath(), $"es-estate-job-{Guid.NewGuid():N}.sh");

            StringBuilder wrapper = new StringBuilder();

            wrapper.AppendLine($"exec >>'{logPath}' 2>&1");
            wrapper.AppendLine((timeout == null ? string.Empty : $"{timeout} --signal=TERM --kill-after=5 {lifetime} ")
                               + SshLine(keyPath, address) + " <<'ES_JOB_SCRIPT_EOF'");
            wrapper.AppendLine(script);
            wrapper.AppendLine("ES_JOB_SCRIPT_EOF");

            try
            {
                File.WriteAllText(wrapperPath, wrapper.ToString());

                // The journal is the audit trail of who changed what: a background change gets its line
                // at the END, from the job itself, because nobody is watching it go past.
                Action<EngineJobs.Job> finished = job => LogCall(
                    name, mode, $"{Summarise(script)}  [background {job.Id}]", job.ExitCode ?? -1, null);

                ProcessStartInfo start = new ProcessStartInfo()
                {
                    FileName = "/bin/bash",
                    Arguments = $"\"{wrapperPath}\"",
                    WorkingDirectory = Path.GetTempPath(),
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                bool started = EngineJobs.Start(start, wrapperPath, logPath,
                    $"[{mode}] {Summarise(script)} on {name}", Path.GetTempPath(), out string handle, finished);

                if (!started)
                {
                    try { File.Delete(wrapperPath); } catch (Exception) { }

                    output = handle;

                    return false;
                }

                LogCall(name, mode, $"{Summarise(script)}  [started in the background]", -1, null);

                output = string.IsNullOrWhiteSpace(preamble) ? handle : preamble + "\n" + handle;

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to start a background command on [{name}]", exc);

                output = $"Could not start the background command on {name}: {exc.Message}";

                return false;
            }
        }

        /// <summary>Quote a string for a single line of shell, for the echo of a refusal.</summary>
        private static string Escape(string text) =>
            "'" + (text ?? string.Empty).Replace("'", "'\\''") + "'";

        /// <summary>Is a named input set to true, tolerating the case a model happens to use.</summary>
        private static bool IsTrue(string value) =>
            !string.IsNullOrWhiteSpace(value) && string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase);

        #endregion

        #region Policy (exec)

        /// <summary>Is this host one the owner has opened to change?</summary>
        internal static bool IsWriteHost(string name, string configured, out string error)
        {
            error = string.Empty;

            List<string> writable = (configured ?? string.Empty)
                .Split(',')
                .Select(entry => entry.Trim())
                .Where(entry => entry.Length > 0)
                .ToList();

            if (writable.Contains(name, StringComparer.OrdinalIgnoreCase))
                return true;

            error = writable.Count == 0
                ? $"No host is open to change ({WRITE_HOSTS_SETTING} is empty), so '{EXEC_MODE}' does nothing on this "
                  + $"engine. Read hosts with '{PROBE_MODE}'; the owner opens one by adding it to {WRITE_HOSTS_SETTING}."
                : $"[{name}] is open to an agent for reading only. Changed only: {string.Join(", ", writable)}. "
                  + $"Read it with '{PROBE_MODE}' and propose the change, or ask the owner to open it.";

            return false;
        }

        /// <summary>
        /// Why this change is refused, or null.
        ///
        /// `deployOpen` says whether this host is one the owner has opened to deployment
        /// (<see cref="DEPLOY_HOSTS_SETTING"/>). False — the default, and what a caller that does not know the
        /// host gets — refuses the exposed-surface entries as well, so forgetting to pass it is the safe way
        /// round.
        /// </summary>
        internal static string RefuseExec(string command, bool deployOpen = false)
        {
            foreach ((Regex pattern, string why) in REFUSED_PATHS)
            {
                if (pattern.IsMatch(command))
                    return why;
            }

            foreach ((Regex pattern, string why) in REFUSED_EXEC)
            {
                if (pattern.IsMatch(command))
                    return why;
            }

            if (!deployOpen)
            {
                foreach ((Regex pattern, string why) in REFUSED_EXEC_UNLESS_DEPLOY)
                {
                    if (pattern.IsMatch(command))
                        return why;
                }
            }

            return null;
        }

        /// <summary>
        /// Whether this host is one the owner has opened to deployment — a vhost, and the reload that
        /// publishes it. The same question as the write-hosts check, asked of a different list.
        /// </summary>
        internal static bool DeployOpen(string name) =>
            IsWriteHost(name, ESEngineImpl.ConfigurationValue(DEPLOY_HOSTS_SETTING, string.Empty), out _);

        internal static bool ChangesAService(string command) => CHANGES_A_SERVICE.IsMatch(command ?? string.Empty);

        /// <summary>
        /// Take a snapshot of one host, now, with the same script the owner can run by hand.
        /// It runs on this host (where the master key lives) and writes to the stick in the front-door host.
        /// </summary>
        private static bool TrySnapshot(string name, out string note)
        {
            note = string.Empty;

            string script = SNAPSHOT_SCRIPT.Replace("~", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

            if (!File.Exists(script))
            {
                note = $"no snapshot script at {SNAPSHOT_SCRIPT}";

                return false;
            }

            try
            {
                ProcessStartInfo start = new ProcessStartInfo()
                {
                    FileName = "/bin/bash",
                    Arguments = $"\"{script}\" \"{name}\"",
                    WorkingDirectory = Path.GetTempPath(),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using (Process process = new Process() { StartInfo = start })
                {
                    process.Start();

                    Task<string> standardOut = process.StandardOutput.ReadToEndAsync();
                    Task<string> standardError = process.StandardError.ReadToEndAsync();

                    bool finished = process.WaitForExit(180 * 1000);

                    if (!finished)
                    {
                        try { process.Kill(); } catch (Exception) { }

                        note = "the snapshot did not finish in 180s";

                        return false;
                    }

                    string outText = SafeResult(standardOut);
                    string errText = SafeResult(standardError);

                    note = Summarise((outText + " " + errText).Trim());

                    // The script says OK per file it stored; nothing else counts as a snapshot.
                    return process.ExitCode == 0 && outText.Contains("OK   ");
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to take an estate snapshot for [{name}]", exc);

                note = exc.Message;

                return false;
            }
        }

        #endregion

        #region Policy

        /// <summary>Why this command is refused, or null. Decided before anything is connected to.</summary>
        internal static string Refuse(string command)
        {
            foreach ((Regex pattern, string why) in REFUSED_PATHS)
            {
                if (pattern.IsMatch(command))
                    return why;
            }

            if (SHELL_CHARACTERS.IsMatch(command))
                return "a probe is a single plain command — no shell metacharacters, quotes, globs or line breaks, "
                     + "because that is how a read becomes a write";

            List<string> tokens = command.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).ToList();

            if (tokens.Count == 0)
                return "there is no command in that";

            bool escalated = string.Equals(tokens[0], "sudo", StringComparison.OrdinalIgnoreCase);

            if (escalated)
            {
                if (tokens.Count < 3 || tokens[1] != "-n")
                    return "sudo here is only useful as `sudo -n <read>`";

                tokens.RemoveRange(0, 2);
            }

            string program = Path.GetFileName(tokens[0]);

            if (!PROBE_PROGRAMS.Contains(program, StringComparer.OrdinalIgnoreCase))
                return $"[{program}] is not a read-only probe. Probe mode allows: {string.Join(", ", PROBE_PROGRAMS)}";

            if (escalated && !SUDO_PROGRAMS.Contains(program, StringComparer.OrdinalIgnoreCase))
                return $"[{program}] does not need root to be read, so a probe may not ask for it";

            if (PROBE_SUBVERBS.TryGetValue(program, out string[] subverbs))
            {
                // The FIRST argument is the verb, whether or not it starts with a dash: `systemctl
                // status` and `dpkg -l` are the same shape, and a rule that only looked at
                // non-dashed tokens called `dpkg -l nginx` an unknown verb named "nginx".
                string subverb = tokens.Count > 1 ? tokens[1] : null;

                if (subverb == null || !subverbs.Contains(subverb, StringComparer.OrdinalIgnoreCase))
                    return $"[{program} {subverb}] is not a read. Allowed: {string.Join(", ", subverbs)}";
            }

            // `docker system df` is a read that arrives as two words, and the rule above only reads
            // the first — so `system` is allowed solely where the second word is itself a read.
            // `docker system prune` is a change and must not slip through on the back of `df`.
            if (string.Equals(program, "docker", StringComparison.OrdinalIgnoreCase)
                && tokens.Count > 1 && string.Equals(tokens[1], "system", StringComparison.OrdinalIgnoreCase))
            {
                string what = tokens.Count > 2 ? tokens[2] : null;

                if (what == null || !(string.Equals(what, "df", StringComparison.OrdinalIgnoreCase)
                                   || string.Equals(what, "info", StringComparison.OrdinalIgnoreCase)))
                {
                    return $"[docker system {what}] is not a read. Allowed: `docker system df` and `docker system info`";
                }
            }

            if (string.Equals(program, "journalctl", StringComparison.OrdinalIgnoreCase)
                && tokens.Any(t => t == "-f" || t == "--follow"))
                return "that never returns — ask for a window instead (`-n 50`, `--since`)";

            if (string.Equals(program, "curl", StringComparison.OrdinalIgnoreCase))
            {
                string target = tokens.Skip(1).FirstOrDefault(t => t.Contains("://"));

                if (target == null)
                    return "curl wants a URL";

                // Any PRIVATE network, not one subnet: the estate is the operator's, and a probe is
                // allowed where it can reach a host the operator already controls. Loopback included.
                if (!Regex.IsMatch(target,
                        @"^https?://(127\.0\.0\.1|localhost|10\.\d{1,3}\.\d{1,3}\.\d{1,3}|172\.(1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3}|192\.168\.\d{1,3}\.\d{1,3})([:/]|$)",
                        RegexOptions.IgnoreCase))
                    return "a probe reaches the estate, not the internet";
            }

            return null;
        }

        /// <summary>Name to address. Addresses are refused even when they are correct: the point of
        /// naming is that the model chooses from a list, and the list is the owner's.</summary>
        private static bool TryResolveHost(string requested, out string name, out string address, out string error) =>
            Resolve(ESEngineImpl.ConfigurationValue(HOSTS_SETTING, string.Empty), requested,
                    out name, out address, out error);

        private static string DeclaredHostNames()
        {
            Dictionary<string, string> hosts = ParseHosts(ESEngineImpl.ConfigurationValue(HOSTS_SETTING, string.Empty));

            return hosts.Count == 0 ? "(none declared)" : string.Join(", ", hosts.Keys.OrderBy(k => k));
        }

        /// <summary>
        /// The same decision, with the declared list passed in — so the rule can be tested without
        /// an engine, and so the only thing that touches configuration is one line.
        /// </summary>
        internal static bool Resolve(string declared, string requested, out string name, out string address, out string error)
        {
            name = string.Empty;
            address = string.Empty;
            error = string.Empty;

            string wanted = (requested ?? string.Empty).Trim();

            Dictionary<string, string> hosts = ParseHosts(declared);

            if (hosts.Count == 0)
            {
                error = $"No estate hosts are declared ({HOSTS_SETTING}), so this tool can reach nothing. "
                        + "Name them in esengine.cfg as `host=address` pairs.";

                return false;
            }

            if (hosts.TryGetValue(wanted, out string found))
            {
                name = wanted;
                address = found;

                return true;
            }

            if (Regex.IsMatch(wanted, @"^\d{1,3}(\.\d{1,3}){3}$"))
            {
                error = $"Refused: [{wanted}] is an address. Name a host instead — the allow-list is the owner's, "
                        + $"and a model that types addresses can reach anything. Known hosts: {string.Join(", ", hosts.Keys.OrderBy(k => k))}";

                return false;
            }

            error = $"No estate host named [{wanted}]. Known hosts: {string.Join(", ", hosts.Keys.OrderBy(k => k))}";

            return false;
        }

        /// <summary>`name=address` pairs, comma separated. A malformed entry is logged and skipped
        /// rather than silently becoming a host with a strange name.</summary>
        internal static Dictionary<string, string> ParseHosts(string configured)
        {
            Dictionary<string, string> hosts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(configured))
                return hosts;

            foreach (string entry in configured.Split(','))
            {
                string pair = entry.Trim();

                if (pair.Length == 0)
                    continue;

                int equals = pair.IndexOf('=');

                if (equals <= 0 || equals == pair.Length - 1)
                {
                    Logging.Warn($"[{HOSTS_SETTING}] entry [{pair}] is not a `name=address` pair and was ignored");

                    continue;
                }

                hosts[pair.Substring(0, equals).Trim()] = pair.Substring(equals + 1).Trim();
            }

            return hosts;
        }

        #endregion

        #region Running

        /// <summary>
        /// The ssh invocation, built in one place: a probe, an exec and a patch must not drift apart
        /// in the options they pass, and the two things this file interpolates are its own config
        /// (the address) and its own key path — never anything a model wrote.
        /// </summary>
        private static bool TrySshStart(string address, int timeoutSeconds, out ProcessStartInfo start,
            out string keyPath, out string error)
        {
            start = null;
            error = string.Empty;
            keyPath = ExpandedKeyPath();

            if (!File.Exists(keyPath))
            {
                error = $"No estate key at {KEY_PATH} on this host, so nothing can be reached. "
                        + "This tool needs the master key the owner created for it.";

                return false;
            }

            // The payload travels on STDIN, as a script, exactly as EngineTerminal learned to do it:
            // netstandard2.0 re-parses an Arguments string, and a command that went through that
            // parse would be the one thing a model wrote that reaches a shell unexamined.
            string sshLine = SshLine(keyPath, address);

            string timeout = new[] { "/usr/bin/timeout", "/bin/timeout" }.FirstOrDefault(File.Exists);

            // coreutils `timeout` bounds the whole call and kills ssh with its own process group, so
            // a host that accepts the connection and then wedges cannot outlive the call.
            start = new ProcessStartInfo()
            {
                FileName = timeout ?? "ssh",
                Arguments = timeout == null
                    ? sshLine
                    : $"--signal=TERM --kill-after=5 {timeoutSeconds} {sshLine}",
                WorkingDirectory = Path.GetTempPath(),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            return true;
        }

        /// <summary>
        /// The ssh command line, spelled out in one place. A probe, an exec, a patch and a background
        /// job must not drift apart in the options they pass, and the two things it interpolates are
        /// this file's own config (the address, the user) and its own key path — never anything a
        /// model wrote.
        /// </summary>
        private static string SshLine(string keyPath, string address) =>
            $"ssh -i \"{keyPath}\" -o BatchMode=yes -o StrictHostKeyChecking=yes "
            + $"-o ConnectTimeout={CONNECT_TIMEOUT_SECONDS} {SshUser}@{address} bash -s";

        /// <summary>
        /// Run a script on a host and hand back what it said, unfurnished. `Execute` is the
        /// formatted version for a model to read; a patch needs the raw bytes, because it is
        /// rewriting a file from them.
        /// </summary>
        private static bool RunRemote(string address, string script, int timeoutSeconds,
            out string standardOut, out string standardError, out int exitCode)
        {
            standardOut = string.Empty;
            standardError = string.Empty;
            exitCode = -1;

            if (!TrySshStart(address, timeoutSeconds, out ProcessStartInfo start, out _, out string keyError))
            {
                standardError = keyError;

                return false;
            }

            using (Process process = new Process() { StartInfo = start })
            {
                process.Start();

                Task<string> outTask = process.StandardOutput.ReadToEndAsync();
                Task<string> errTask = process.StandardError.ReadToEndAsync();

                try
                {
                    process.StandardInput.Write(script);
                    process.StandardInput.Close();
                }
                catch (Exception exc)
                {
                    Logging.Warn($"Failed to write to ssh stdin: {exc.Message}");
                }

                bool finished = process.WaitForExit((timeoutSeconds + 10) * 1000);

                if (!finished)
                {
                    try { process.Kill(); process.WaitForExit(5000); } catch (Exception exc) { Logging.Warn($"Failed to kill a remote call: {exc.Message}"); }
                }

                standardOut = SafeResult(outTask);
                standardError = SafeResult(errTask);

                if (finished)
                    exitCode = process.ExitCode;

                return finished;
            }
        }

        private static bool Execute(string name, string address, string command, string mode, int timeoutSeconds, out string output)
        {
            output = string.Empty;

            if (!TrySshStart(address, timeoutSeconds, out ProcessStartInfo start, out _, out string keyError))
            {
                LogCall(name, mode, command, -1, "no key");

                output = keyError;

                return false;
            }

            return Run(start, name, address, command, mode, timeoutSeconds, out output);
        }


        private static bool Run(ProcessStartInfo start, string name, string address, string command, string mode,
            int timeoutSeconds, out string output)
        {
            output = string.Empty;

            var stopwatch = Stopwatch.StartNew();
            int exitCode = -1;
            bool finished = false;

            try
            {
                using (Process process = new Process() { StartInfo = start })
                {
                    process.Start();

                    Task<string> standardOut = process.StandardOutput.ReadToEndAsync();
                    Task<string> standardError = process.StandardError.ReadToEndAsync();

                    try
                    {
                        process.StandardInput.Write(command);
                        process.StandardInput.Close();
                    }
                    catch (Exception exc)
                    {
                        Logging.Warn($"Failed to write a probe command to ssh stdin: {exc.Message}");
                    }

                    // ssh's own ConnectTimeout bounds the connect; this bounds the whole call, so a
                    // host that accepts the connection and then wedges cannot eat the run's deadline.
                    finished = process.WaitForExit((timeoutSeconds + 10) * 1000);

                    if (!finished)
                    {
                        try
                        {
                            process.Kill();
                            process.WaitForExit(5000);
                        }
                        catch (Exception exc)
                        {
                            Logging.Warn($"Failed to kill a probe that outlived its timeout: {exc.Message}");
                        }
                    }

                    stopwatch.Stop();

                    if (finished)
                        exitCode = process.ExitCode;

                    string outText = SafeResult(standardOut);
                    string errorText = SafeResult(standardError);

                    StringBuilder builder = new StringBuilder();

                    builder.AppendLine(finished
                        ? $"host {name} ({address}): exit {exitCode} — {stopwatch.Elapsed.TotalSeconds:0.#}s"
                        : $"host {name} ({address}): TIMED OUT after {timeoutSeconds}s and was killed");

                    builder.AppendLine(EngineTerminal.Redact(outText).TrimEnd());

                    if (!string.IsNullOrWhiteSpace(errorText))
                        builder.AppendLine("stderr:").AppendLine(EngineTerminal.Redact(errorText).TrimEnd());

                    output = Bound(builder.ToString());
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to run a probe on [{name}]", exc);

                output = $"Could not reach {name}: {exc.Message}";

                LogCall(name, mode, command, -1, exc.Message);

                return false;
            }

            LogCall(name, mode, command, finished ? exitCode : -1, finished ? null : "timed out");

            return finished && exitCode == 0;
        }

        /// <summary>The key in the engine user's home, spelled out.</summary>
        private static string ExpandedKeyPath() =>
            KEY_PATH.Replace("~", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        #endregion

        #region Output hygiene

        private static string Bound(string text)
        {
            string[] lines = text.Split('\n');

            if (lines.Length > MAX_OUTPUT_LINES)
                text = string.Join("\n", lines.Take(MAX_OUTPUT_LINES))
                       + $"\n… {lines.Length - MAX_OUTPUT_LINES} more line(s): narrow the command (a window, a grep-free filter).";

            if (text.Length > MAX_OUTPUT_CHARS)
                text = text.Substring(0, MAX_OUTPUT_CHARS) + $"\n… truncated at {MAX_OUTPUT_CHARS} characters.";

            return text.TrimEnd();
        }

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

        #region Patch (a structural edit)

        /// <summary>
        /// Change one piece of text in one file on one host — the estate's version of an editor.
        ///
        /// Why this exists as its own tool rather than "run `sed` over there": a raw edit over SSH is
        /// how a config file is lost. The rules are the ones `repo-edit.py` proved and this estate
        /// keeps relearning:
        ///
        ///   * **the text must match exactly once.** None means the file moved on since it was read;
        ///     more than one means the caller was not specific enough and the WRONG line is about to
        ///     change. Both are refused rather than guessed at;
        ///   * **the write is atomic** — written beside the target and moved into place, so an
        ///     interrupted transfer cannot leave half a file where working config was;
        ///   * **a copy stays beside it** and the undo is printed, because the snapshot covers
        ///     "yesterday" and this covers "ten seconds ago";
        ///   * **it is read back afterwards** and compared, so a mangled write is reported instead of
        ///     assumed away.
        ///
        /// Exact match, deliberately, not fuzzy: there is no review step and no linter on the far
        /// side, so a near-miss that "probably meant" the right line is exactly the failure this
        /// cannot afford. And unlike `run_command` on this host, a patch is a CHANGE — so it takes
        /// the same snapshot-first gate as `exec`, on a host the owner has opened.
        /// </summary>
        internal static bool PatchOnHost(Configuration inputs, out string output)
        {
            output = string.Empty;

            string host = ReadValue(inputs, HOST_PARAM);
            string path = ReadValue(inputs, PATH_PARAM);
            string oldText = ReadValue(inputs, OLD_PARAM);
            string newText = ReadValue(inputs, NEW_PARAM);

            string summary;

            if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(path))
            {
                output = $"'{HOST_PARAM}' and '{PATH_PARAM}' are required: name a host and the file to change on it.";

                return false;
            }

            if (string.IsNullOrEmpty(oldText))
            {
                output = $"'{OLD_PARAM}' is required: give the exact text to replace, as it appears in the file "
                         + "(read it first — an empty match would land everywhere).";

                return false;
            }

            if (!TryResolveHost(host, out string name, out string address, out string hostError))
            {
                output = hostError;

                return false;
            }

            summary = $"{name}:{path} — {Summarise(oldText)} -> {Summarise(newText)}";

            if (!IsWriteHost(name, ESEngineImpl.ConfigurationValue(WRITE_HOSTS_SETTING, string.Empty), out string writeError))
            {
                LogCall(name, PATCH_MODE, summary, -1, "host is read-only");

                output = writeError;

                return false;
            }

            if (!TryPatchPath(path, out string cleanPath, out string pathError, DeployOpen(name)))
            {
                LogCall(name, PATCH_MODE, summary, -1, pathError);

                output = pathError;

                return false;
            }

            // No snapshot, no change — the same gate as any other change.
            if (!TrySnapshot(name, out string snapshotNote))
            {
                LogCall(name, PATCH_MODE, summary, -1, "snapshot failed");

                output = $"Refused: no snapshot, no change. The /etc snapshot for {name} could not be taken: {snapshotNote}";

                return false;
            }

            // Read it as root would: these are root-owned unit files and vhosts, and a read that
            // silently fails would look like "the text is not there".
            if (!RunRemote(address, $"sudo -n cat -- '{cleanPath}'", 60,
                           out string before, out string readError, out int readExit) || readExit != 0)
            {
                LogCall(name, PATCH_MODE, summary, -1, "cannot read");

                output = $"Refused: cannot read {cleanPath} on {name} (exit {readExit}){Environment.NewLine}"
                         + $"{EngineTerminal.Redact(readError).Trim()}";

                return false;
            }

            if (before.Length > MAX_PATCH_BYTES)
            {
                LogCall(name, PATCH_MODE, summary, -1, "file too large");

                output = $"Refused: {cleanPath} is {before.Length} bytes, and this tool rewrites the whole file. "
                         + $"A file that large is not a config file — use {EXEC_MODE} for it, with the change written down.";

                return false;
            }

            if (!ApplyOnce(before, oldText, newText, out string after, out string matchError))
            {
                LogCall(name, PATCH_MODE, summary, -1, matchError);

                output = $"Refused: {matchError}. File: {cleanPath} on {name} (unchanged).";

                return false;
            }

            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string backup = $"{cleanPath}.estate-bak-{stamp}";
            string encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(after));

            // Written beside the target, then moved: mv within a directory is atomic, so the file is
            // either the old one or the new one. The mode and owner are copied from the original,
            // because a config file that comes back as 0644 when it was 0600 is a silent downgrade.
            string script =
                  $"sudo -n cp -a -- '{cleanPath}' '{backup}' || exit 3\n"
                + $"printf %s '{encoded}' | base64 -d | sudo -n tee -- '{cleanPath}.estate-tmp' > /dev/null || exit 4\n"
                + $"sudo -n chmod --reference='{cleanPath}' '{cleanPath}.estate-tmp' 2>/dev/null || true\n"
                + $"sudo -n chown --reference='{cleanPath}' '{cleanPath}.estate-tmp' 2>/dev/null || true\n"
                + $"sudo -n mv -f -- '{cleanPath}.estate-tmp' '{cleanPath}' || exit 5\n";

            if (!RunRemote(address, script, 120, out _, out string writeStderr, out int writeExit) || writeExit != 0)
            {
                LogCall(name, PATCH_MODE, summary, writeExit, "write failed");

                output = $"Failed: the write to {cleanPath} on {name} did not complete (exit {writeExit}). "
                         + $"The original is untouched at {cleanPath}, and copied at {backup}."
                         + Environment.NewLine + EngineTerminal.Redact(writeStderr).Trim();

                return false;
            }

            // Read it back and compare. A write nobody checked is a write nobody knows about.
            RunRemote(address, $"sudo -n cat -- '{cleanPath}'", 60, out string written, out _, out int checkExit);

            bool confirmed = checkExit == 0 && string.Equals(written, after, StringComparison.Ordinal);

            LogCall(name, PATCH_MODE, summary, confirmed ? 0 : 1, confirmed ? null : "read-back mismatch");

            StringBuilder builder = new StringBuilder();

            builder.AppendLine($"Snapshot taken first on {name}: {snapshotNote}");
            builder.AppendLine($"Patched {cleanPath} on {name} — {(confirmed ? "read back and confirmed" : "READ BACK DID NOT MATCH")}");
            builder.AppendLine();
            builder.AppendLine(DescribeChange(before, after));
            builder.AppendLine();
            builder.AppendLine($"Backup: {backup}");
            builder.AppendLine($"Undo:   sudo cp -a '{backup}' '{cleanPath}'");
            builder.AppendLine("And the /etc snapshot above is the fallback if this change is not the whole story.");

            output = Bound(builder.ToString());

            return confirmed;
        }

        /// <summary>
        /// Where a patch may land: an absolute path, plain characters only, and not one of the
        /// things the owner keeps. The strict shape is not decoration — the path is interpolated
        /// into a script, and it is the one part of this call a model chose.
        /// </summary>
        internal static bool TryPatchPath(string path, out string cleaned, out string error, bool deployOpen = false)
        {
            cleaned = (path ?? string.Empty).Trim();
            error = string.Empty;

            if (cleaned.Length == 0)
            {
                error = "a path is required";

                return false;
            }

            if (!cleaned.StartsWith("/", StringComparison.Ordinal))
            {
                error = $"Refused: [{cleaned}] is not an absolute path. One file on one host, named in full.";

                return false;
            }

            if (!Regex.IsMatch(cleaned, @"^/[A-Za-z0-9._/-]+$"))
            {
                error = $"Refused: [{cleaned}] has a character in it this tool will not put in a path "
                        + "(quotes, spaces, globs and `..` are out — nothing in a plain config path needs them).";

                return false;
            }

            string refusal = RefuseExec(cleaned, deployOpen);

            if (refusal != null)
            {
                error = $"Refused: {refusal}.";

                return false;
            }

            return true;
        }

        /// <summary>
        /// Replace `old` with `new` in `content` exactly once, or say why not. Pure, so the rule
        /// that matters most here can be tested rather than trusted.
        /// </summary>
        internal static bool ApplyOnce(string content, string old, string replacement,
            out string updated, out string error)
        {
            updated = content ?? string.Empty;
            error = string.Empty;

            if (string.IsNullOrEmpty(old))
            {
                error = "the text to replace is empty, which would match everywhere";

                return false;
            }

            int first = updated.IndexOf(old, StringComparison.Ordinal);

            if (first < 0)
            {
                error = "the text to replace is not in the file any more — read it again before changing it, "
                      + "the file has moved on";

                return false;
            }

            if (updated.IndexOf(old, first + old.Length, StringComparison.Ordinal) >= 0)
            {
                error = "that text appears more than once in the file — include more of the surrounding lines "
                      + "so exactly one place is meant";

                return false;
            }

            updated = updated.Substring(0, first) + replacement + updated.Substring(first + old.Length);

            return true;
        }

        /// <summary>What changed, near the change, with a couple of lines of context. Bounded.</summary>
        internal static string DescribeChange(string before, string after)
        {
            string[] b = (before ?? string.Empty).Split('\n');
            string[] a = (after ?? string.Empty).Split('\n');

            int start = 0;

            while (start < b.Length && start < a.Length && b[start] == a[start])
                start++;

            int endB = b.Length - 1;
            int endA = a.Length - 1;

            while (endB >= start && endA >= start && b[endB] == a[endA])
            {
                endB--;
                endA--;
            }

            StringBuilder sb = new StringBuilder();

            sb.AppendLine($"lines {start + 1}..{endB + 1} of {b.Length} changed:");

            for (int i = Math.Max(0, start - 2); i < start; i++)
                sb.AppendLine("  " + b[i]);

            for (int i = start; i <= endB; i++)
                sb.AppendLine("- " + b[i]);

            for (int i = start; i <= endA; i++)
                sb.AppendLine("+ " + a[i]);

            return Bound(sb.ToString());
        }

        #endregion

        #region The journal

        /// <summary>
        /// One line per call, whether it ran, was refused or failed. The owner reads this to answer
        /// "what did the agent do to the box last night" without reading a session transcript, and
        /// P2's change protocol is built on it.
        ///
        /// Best-effort by design: a journal that cannot be written must not stop the call, or the
        /// journal becomes the thing that breaks the estate.
        /// </summary>
        private static void LogCall(string host, string mode, string command, int exitCode, string note)
        {
            try
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string directory = Path.Combine(home, "ops", "estate-journal");

                Directory.CreateDirectory(directory);

                string line = string.Format("{0:yyyy-MM-ddTHH:mm:sszzz}\t{1}\t{2}\t{3}\texit={4}{5}",
                    DateTimeOffset.Now, host, mode, Summarise(command), exitCode,
                    string.IsNullOrWhiteSpace(note) ? string.Empty : $"\t{note}");

                File.AppendAllText(Path.Combine(directory, DateTime.Now.ToString("yyyy-MM-dd") + ".log"),
                                   line + Environment.NewLine);
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to write an estate journal line for [{host}]: {exc.Message}");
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

        private static string Summarise(string command)
        {
            string flat = Regex.Replace(command ?? string.Empty, @"\s+", " ").Trim();

            return flat.Length <= 160 ? flat : flat.Substring(0, 160) + "…";
        }

        /// <summary>The account estate calls run as: the setting, else the account we run under.</summary>
        private static string SshUser
        {
            get
            {
                string configured = ReadStringSetting(SSH_USER_SETTING);

                return string.IsNullOrWhiteSpace(configured) ? Environment.UserName : configured.Trim();
            }
        }

        private static string ReadStringSetting(string key)
        {
            try
            {
                string raw = ESEngineImpl.ConfigurationValue(key, string.Empty);

                return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to read the [{key}] setting", exc);

                return null;
            }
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
