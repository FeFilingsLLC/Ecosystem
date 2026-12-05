using ES.Routine.Interfaces;
using ES.Routine.Webhooks;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.IO;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Mail;
using System.Text;

namespace ES.Routine.TaskHandlers.NotifyTask
{
    /// <summary>
    /// Tells a person something, by the name of the person rather than the name of the
    /// transport.
    ///
    /// <code>
    /// Notify Send   NotifyTarget=Owner
    ///               Message=Maintenance request needs a decision
    ///               NotifyKeys=Decision,ClientMessage
    /// </code>
    ///
    /// The routine says WHO, the handler's config says HOW — the same discipline as a skill
    /// config: locations and credentials are the handler's business. Adding email or an SMS
    /// later then changes one config file, not every routine that ever wanted to reach him.
    ///
    /// The address is in the config rather than in the routine because a webhook URL is the
    /// credential for a channel, and a routine's parameters are readable in the console and
    /// stored in routines.dat.
    ///
    /// <c>NotifyKeys</c> is how an agent's answer gets forwarded without retyping it: each
    /// named value is appended under its own name, which is also what keeps a notification
    /// readable — you can see which value said what.
    /// </summary>
    public class NotifyTaskHandler : IRoutineTaskHandler
    {
        #region Constants
        // TASK_COMMAND_ID, SEND_CLI_ARG, TARGET_PARAM and MESSAGE_PARAM are public because
        // another handler reaches a person THROUGH this one: a step that stops a run is the
        // last step that runs, so it cannot leave the telling to a later Notify step (see
        // GuardTaskHandler). Naming the parameters here, once, is what keeps the two in step.
        // These four are the Notify handler's protocol, and they live in ES.Routine.Interfaces because THREE
        // things send through this handler and none of them may reference its type: a Guard (a step that stops a
        // run is the last step that runs), the notify-targets roster, and the RUNNER when a run fails. Aliased
        // here so existing code reads them the way it always has.
        public const string TASK_COMMAND_ID = RoutineNotify.COMMAND_ID;
        public const string SEND_CLI_ARG = RoutineNotify.SEND_ARG;

        public const string TARGET_PARAM = RoutineNotify.TARGET_PARAM;
        public const string MESSAGE_PARAM = RoutineNotify.MESSAGE_PARAM;
        const string KEYS_PARAM = "NotifyKeys";

        const string CONFIG_FILE_NAME = "NotifyConfig.cfg";

        // name=transport:address;name=transport:address
        // '=' between name and value, ';' between entries — NOT ':'. An address is a URL,
        // which is full of colons, and a routine name may contain one too.
        const string TARGETS_CONFIG_KEY = "Targets";

        const string DISCORD_TRANSPORT = "discord";

        /// <summary>
        /// Email, named by the target the way discord is — <c>email:someone@example.com</c> — with the SERVER,
        /// the sign-in and the credential in this handler's OWN config, exactly as a webhook URL is: a routine
        /// names a person, not a mailbox's plumbing.
        ///
        /// ⚠️ The mail this sends is the routine's own report, so its first line becomes the Subject (see
        /// <see cref="SplitSubject"/>). A digest has a header the author chose, and using it is the difference
        /// between a mailbox that says the same thing forty times and one where each message says what it is.
        /// </summary>
        const string EMAIL_TRANSPORT = "email";

        const string SMTP_HOST_KEY = "SmtpHost";
        const string SMTP_PORT_KEY = "SmtpPort";
        const string SMTP_USER_KEY = "SmtpUser";
        const string SMTP_PASSWORD_KEY = "SmtpPassword";
        const string SMTP_FROM_KEY = "SmtpFrom";

        const string DEFAULT_SMTP_HOST = "smtp.gmail.com";
        const int DEFAULT_SMTP_PORT = 587;

        const string DEFAULT_CONFIG = "Owner=discord:https://discord.com/api/webhooks/YourWebhookId/YourWebhookToken";
        #endregion

        #region Members
        Dictionary<string, IList<TaskParameter>> _parametersForCliArgs = new Dictionary<string, IList<TaskParameter>>()
        {
            { SEND_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(TARGET_PARAM, "Who to tell. The transport and address live in the handler's "
                                     + "own config, so a routine names a person and nothing else.",
                                     "Owner", TaskParameterKind.Reference, "notifyTargets"),
                    TaskParameter.In(MESSAGE_PARAM, "What to say. Several lines are fine.",
                                     "Maintenance request needs a decision"),
                    TaskParameter.Optional(KEYS_PARAM, "Also forward these values from the run, each under its "
                                           + "own name.", "Decision,ClientMessage", TaskParameterKind.Keys)
                }
            }
        };

        Dictionary<string, string> _targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // The mail transport's plumbing, read from the same file as the targets. The password is a field and
        // never a log line.
        string _smtpHost = DEFAULT_SMTP_HOST;
        string _smtpUser = string.Empty;
        string _smtpPassword = string.Empty;
        string _smtpFrom = string.Empty;
        int _smtpPort = DEFAULT_SMTP_PORT;
        #endregion

        #region Properties
        public string TaskCommandId => TASK_COMMAND_ID;

        public IList<string> AvailableCliArgs => new List<string>() { SEND_CLI_ARG };

        public IDictionary<string, IList<TaskParameter>> ParametersForCliArg => _parametersForCliArgs;
        #endregion

        #region Constructor
        public NotifyTaskHandler()
        {
            LoadConfig();
        }
        #endregion

        #region Task
        public bool ExecuteTask(string taskCommandString, Configuration config)
        {
            try
            {
                if (config == null)
                {
                    Logging.Error($"{TASK_COMMAND_ID} task has no configuration to read from.");

                    return false;
                }

                // {Name} is replaced against the run's tape before anything is looked up, so a
                // routine can name its destination from a value too -- and, more to the point, so a
                // Message of "{AgentReport}" sends the agent's report rather than those nine
                // characters. That literal string reached a real inbox on 2026-10-28.
                string target = ES.Routine.Interfaces.RoutineTape.Substitute(
                    ReadValue(config, TARGET_PARAM), config, TASK_COMMAND_ID);

                if (string.IsNullOrWhiteSpace(target))
                {
                    return Refuse(config, $"{TARGET_PARAM} is required and was empty");
                }

                if (!_targets.TryGetValue(target.Trim(), out string destination))
                {
                    return Refuse(config, $"no target named [{target}] in {CONFIG_FILE_NAME}. "
                                          + $"Known: {(_targets.Count == 0 ? "(none — the file has no {TARGETS_CONFIG_KEY} entry)" : string.Join(", ", _targets.Keys))}");
                }

                if (!TrySplitDestination(destination, out string transport, out string address, out string splitError))
                    return Refuse(config, splitError);

                if (!TryBuildMessage(config, out string message, out string messageError))
                    return Refuse(config, messageError);

                message = ES.Routine.Interfaces.RoutineTape.Substitute(message, config, TASK_COMMAND_ID);

                switch (transport.ToLowerInvariant())
                {
                    case DISCORD_TRANSPORT:

                        if (!WebhookSender.Post(address, message, out string reason))
                            return Refuse(config, $"the webhook for [{target}] refused it: {reason}");

                        Logging.Info($"{TASK_COMMAND_ID} {SEND_CLI_ARG} sent to [{target}] ({message.Length} characters)");

                        return true;

                    case EMAIL_TRANSPORT:

                        if (!TrySendEmail(address, message, out string mailReason))
                            return Refuse(config, $"the mail for [{target}] was refused: {mailReason}");

                        Logging.Info($"{TASK_COMMAND_ID} {SEND_CLI_ARG} mailed [{target}] ({message.Length} characters)");

                        return true;

                    default:
                        return Refuse(config, $"target [{target}] uses transport [{transport}], which this handler "
                                              + $"does not know. Known transports: {DISCORD_TRANSPORT}, {EMAIL_TRANSPORT}.");
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to execute {TASK_COMMAND_ID} task command {taskCommandString}", exc);

                return false;
            }
        }
        #endregion

        #region Message

        /// <summary>
        /// What actually gets sent: the message, then each named value under its own heading.
        /// An empty message is allowed when values are named — the agent's answer is often
        /// the whole content.
        /// </summary>
        private static bool TryBuildMessage(Configuration config, out string message, out string error)
        {
            message = string.Empty;
            error = string.Empty;

            string text = ReadValue(config, MESSAGE_PARAM);

            StringBuilder builder = new StringBuilder();

            if (!string.IsNullOrWhiteSpace(text))
                builder.Append(text.Trim());

            foreach (string key in ReadValue(config, KEYS_PARAM).Split(','))
            {
                string name = key.Trim();

                if (string.IsNullOrWhiteSpace(name))
                    continue;

                string value = ReadValue(config, name);

                if (string.IsNullOrWhiteSpace(value))
                {
                    error = $"{KEYS_PARAM} names [{name}], which is not on this run's values";

                    return false;
                }

                if (builder.Length > 0)
                    builder.Append("\n\n");

                builder.Append(name).Append(":\n").Append(value.Trim());
            }

            if (builder.Length == 0)
            {
                error = $"nothing to send: give {MESSAGE_PARAM}, or {KEYS_PARAM} naming values on this run";

                return false;
            }

            message = builder.ToString();

            return true;
        }

        /// <summary>
        /// "transport:address" — split on the FIRST colon, because the address is a URL and
        /// has colons of its own.
        /// </summary>
        private static bool TrySplitDestination(string destination, out string transport, out string address, out string error)
        {
            transport = string.Empty;
            address = string.Empty;
            error = string.Empty;

            int separator = (destination ?? string.Empty).IndexOf(':');

            if (separator <= 0 || separator == destination.Length - 1)
            {
                error = $"the stored address for this target is not written as transport:address "
                        + $"(e.g. {DISCORD_TRANSPORT}:https://…)";

                return false;
            }

            transport = destination.Substring(0, separator).Trim();
            address = destination.Substring(separator + 1).Trim();

            return true;
        }

        /// <summary>
        /// A refusal is a failed step, and the reason goes on the tape so the failed run
        /// says what was wrong instead of only "Task |Notify Send| failed".
        /// </summary>
        private static bool Refuse(Configuration config, string reason)
        {
            Logging.Error($"{TASK_COMMAND_ID} {SEND_CLI_ARG}: {reason}");

            SetTapeValue(config, RUN_MESSAGE_PARAM, reason);

            return false;
        }

        #endregion

        #region Config

        private bool LoadConfig()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                if (fs == null)
                {
                    Logging.Error("No file system available to load config for Notify");

                    return false;
                }

                string fullPath = Path.Combine(fs.LocalAppData, CONFIG_FILE_NAME);

                if (!Files.TryReadFile(fullPath, out string configContent, false))
                {
                    Logging.Error($"No {CONFIG_FILE_NAME} for the Notify handler — writing an example at {fullPath}");

                    if (!SaveDefaultConfig())
                        Logging.Error("Failed to create the example config for Notify");

                    return false;
                }

                _targets.Clear();

                Configuration config = Configuration.Parser.ParseJson(configContent);

                foreach (ConfigPair pair in config.Pairs)
                {
                    // The mail transport's plumbing lives in this same file: a target names a person, and this
                    // says how mail leaves the building. Values are not logged — the password never is.
                    if (string.Equals(pair.Key, SMTP_HOST_KEY, StringComparison.OrdinalIgnoreCase))
                    {
                        _smtpHost = ReadOrKeep(pair.Value, DEFAULT_SMTP_HOST);
                        continue;
                    }

                    if (string.Equals(pair.Key, SMTP_PORT_KEY, StringComparison.OrdinalIgnoreCase))
                    {
                        int.TryParse((pair.Value ?? string.Empty).Trim(), out _smtpPort);

                        if (_smtpPort <= 0)
                            _smtpPort = DEFAULT_SMTP_PORT;

                        continue;
                    }

                    if (string.Equals(pair.Key, SMTP_USER_KEY, StringComparison.OrdinalIgnoreCase))
                    {
                        _smtpUser = (pair.Value ?? string.Empty).Trim();
                        continue;
                    }

                    if (string.Equals(pair.Key, SMTP_PASSWORD_KEY, StringComparison.OrdinalIgnoreCase))
                    {
                        // Providers show app passwords in 4-character groups; the spaces are not part of it.
                        _smtpPassword = (pair.Value ?? string.Empty).Replace(" ", string.Empty);
                        continue;
                    }

                    if (string.Equals(pair.Key, SMTP_FROM_KEY, StringComparison.OrdinalIgnoreCase))
                    {
                        _smtpFrom = (pair.Value ?? string.Empty).Trim();
                        continue;
                    }

                    if (!string.Equals(pair.Key, TARGETS_CONFIG_KEY, StringComparison.OrdinalIgnoreCase))
                        continue;

                    foreach (string entry in pair.Value.Split(';'))
                    {
                        if (string.IsNullOrWhiteSpace(entry))
                            continue;

                        int separator = entry.IndexOf('=');

                        if (separator <= 0 || separator == entry.Length - 1)
                        {
                            Logging.Warn($"Invalid Notify target: {entry}");

                            continue;
                        }

                        string name = entry.Substring(0, separator).Trim();

                        // The name is logged. The address is the channel's credential and
                        // is not.
                        Logging.Info($"Loaded notify target -> {name}");

                        _targets[name] = entry.Substring(separator + 1).Trim();
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to load config for Notify", exc);

                return false;
            }

            return true;
        }

        private bool SaveDefaultConfig()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                if (fs == null)
                {
                    Logging.Error("No file system available to save the example config for Notify");

                    return false;
                }

                Configuration config = new Configuration();

                config.Pairs.Add(new ConfigPair() { Key = TARGETS_CONFIG_KEY, Value = DEFAULT_CONFIG });

                // The mail transport's shape, so it is discoverable from the example rather than from source.
                config.Pairs.Add(new ConfigPair() { Key = SMTP_HOST_KEY, Value = DEFAULT_SMTP_HOST });
                config.Pairs.Add(new ConfigPair() { Key = SMTP_PORT_KEY, Value = DEFAULT_SMTP_PORT.ToString() });
                config.Pairs.Add(new ConfigPair() { Key = SMTP_USER_KEY, Value = string.Empty });
                config.Pairs.Add(new ConfigPair() { Key = SMTP_PASSWORD_KEY, Value = string.Empty });
                config.Pairs.Add(new ConfigPair() { Key = SMTP_FROM_KEY, Value = string.Empty });

                string fullPath = Path.Combine(fs.LocalAppData, CONFIG_FILE_NAME);

                if (!Files.TrySaveToFile(fullPath, config.ToString()))
                {
                    Logging.Error("Failed to save the example config for Notify");

                    return false;
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to save config for Notify", exc);

                return false;
            }

            return true;
        }

        #endregion

        #region Helpers

        /// <summary>A config value, or the fallback when it is missing or blank.</summary>
        private static string ReadOrKeep(string value, string fallback) =>
            string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

        /// <summary>
        /// The message split into a subject and a body: the FIRST LINE is the subject and the rest is the body.
        ///
        /// ⚠️ A routine's report has a first line the author chose — a digest header — so using it as the Subject
        /// is the difference between a mailbox that says the same thing forty times and one where each message
        /// says what it is about. Pure, so the rule is testable without a mail server.
        /// </summary>
        public static void SplitSubject(string message, out string subject, out string body)
        {
            string text = (message ?? string.Empty).Replace("\r\n", "\n").TrimStart('\n');
            int breakAt = text.IndexOf('\n');

            if (breakAt < 0)
            {
                subject = text.Trim();
                body = string.Empty;
            }
            else
            {
                subject = text.Substring(0, breakAt).Trim();
                body = text.Substring(breakAt + 1).TrimStart('\n');
            }

            if (subject.Length > 150)
                subject = subject.Substring(0, 150);

            if (subject.Length == 0)
                subject = "FeFilings routine";
        }

        /// <summary>
        /// Send over SMTP with STARTTLS, using the server and the sign-in from this handler's own config.
        ///
        /// ⚠️ A transport failure is a REFUSED STEP with the reason, not a silent swallow: a step whose whole job
        /// is to reach a person has failed if the message never went, and the run has to say so.
        /// </summary>
        private bool TrySendEmail(string address, string message, out string reason)
        {
            reason = null;

            if (string.IsNullOrWhiteSpace(address) || address.IndexOf('@') < 0)
            {
                reason = $"the target's address [{address}] is not an email address";

                return false;
            }

            if (string.IsNullOrWhiteSpace(_smtpUser) || string.IsNullOrWhiteSpace(_smtpPassword))
            {
                reason = $"{SMTP_USER_KEY} and {SMTP_PASSWORD_KEY} are not set in {CONFIG_FILE_NAME}, so there is no "
                         + "mailbox to send from";

                return false;
            }

            try
            {
                SplitSubject(message, out string subject, out string body);

                using (MailMessage mail = new MailMessage())
                {
                    mail.From = new MailAddress(string.IsNullOrWhiteSpace(_smtpFrom) ? _smtpUser : _smtpFrom);
                    mail.To.Add(address);
                    mail.Subject = subject;
                    mail.SubjectEncoding = Encoding.UTF8;
                    mail.Body = body.Length == 0 ? message : body;
                    mail.BodyEncoding = Encoding.UTF8;
                    mail.IsBodyHtml = false;

                    using (SmtpClient client = new SmtpClient(_smtpHost, _smtpPort))
                    {
                        client.EnableSsl = true;
                        client.UseDefaultCredentials = false;
                        client.Credentials = new NetworkCredential(_smtpUser, _smtpPassword);
                        client.Timeout = 45000;

                        client.Send(mail);
                    }
                }

                return true;
            }
            catch (Exception exc)
            {
                reason = $"{exc.GetType().Name}: {exc.Message}";

                return false;
            }
        }

        private static string ReadValue(Configuration config, string key)
        {
            foreach (ConfigPair pair in config.Pairs)
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value;

            return string.Empty;
        }

        /// <summary>Where a handler leaves the reason for its own failure.</summary>
        public const string RUN_MESSAGE_PARAM = "RunMessage";

        private static void SetTapeValue(Configuration config, string key, string value)
        {
            foreach (ConfigPair pair in config.Pairs)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    pair.Value = value;

                    return;
                }
            }

            config.Pairs.Add(new ConfigPair() { Key = key, Value = value });
        }

        #endregion
    }
}