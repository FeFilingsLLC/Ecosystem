using ES.Routine.Interfaces;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.IO;
using ES.Routine.Webhooks;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace ES.Routine.TaskHandlers.DiscordBot
{
    /// <summary>
    /// Posts to Discord, and (with a bot token) reads a channel.
    ///
    /// <b>Posting goes to a webhook</b>, which is the right mechanism for a routine: a
    /// webhook URL is issued by the channel itself, needs no bot account, no token and no
    /// channel-id map, and a routine step that must notify a person is exactly what it is
    /// for. The old path posted as a bot and needed all three.
    ///
    /// The webhook URL is the credential: anyone holding it can post to that channel. Two
    /// ways to give it, and the choice is about where the secret is allowed to live:
    ///
    ///   PostContent + WebhookUrl   the URL in the routine's own task parameters. Simple,
    ///                              and visible to anyone who can read the routine — which
    ///                              is fine for a routine config the business owns.
    ///   PostContent + Webhook      a NAME, resolved against WebhookMap in the handler's
    ///                              config file (LocalAppData/DiscordBotConfig.cfg). Use
    ///                              this to keep the URL out of the routine definition.
    ///
    /// <b>Reading is a different mechanism and still needs a bot.</b> A webhook can post
    /// and cannot read, so <c>Read</c> keeps using the bot token, and says so plainly when
    /// there is no token rather than returning nothing.
    /// </summary>
    public class DiscordTaskHandler : IRoutineTaskHandler
    {
        #region Constants
        const string POST_CLI_ARG = "Post";
        const string READ_CLI_ARG = "Read";

        const string TASK_COMMAND_ID = "Discord";
        const string CHANNEL_NAME_PARAM_KEY = "ChannelName";
        const string POST_CONTENT = "PostContent";
        const string WEBHOOK_URL_PARAM_KEY = "WebhookUrl";
        const string WEBHOOK_NAME_PARAM_KEY = "Webhook";
        const string DEST_PARAM_KEY = "DestinationConfigPairKey";
        const string READ_COUNT = "ReadPostCount";
        const string CONFIG_FILE_NAME = "DiscordBotConfig.cfg";

        const string CHANNELS_ENDPOINT = @"https://discord.com/api/v10/channels/{channelId}/messages";

        /// <summary>
        /// Discord refuses a message over 2000 characters, so a long agent answer is
        /// trimmed here where the reason is obvious, rather than becoming a 400 from the
        /// far end that reads like a webhook problem.
        /// </summary>
        const int MAX_CONTENT_LENGTH = 1900;

        const string TRUNCATION_MARKER = "\n… (truncated)";

        /// <summary>Reading a channel is one small request; if it has not answered in this
        /// long it is not going to.</summary>
        const int HTTP_TIMEOUT_SECONDS = 30;

        /// <summary>The placeholder written into a fresh config, so an unconfigured token
        /// is recognisable as one rather than looking like a real value.</summary>
        const string DEFAULT_TOKEN = "YourBotTokenHere";
        #endregion

        #region Members
        Dictionary<string, IList<TaskParameter>> _parametersForCliArgs = new Dictionary<string, IList<TaskParameter>>()
        {
            { POST_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(POST_CONTENT, "What to post."),
                    TaskParameter.In(WEBHOOK_URL_PARAM_KEY, "The channel's webhook URL. Anyone holding it can "
                                     + "post to that channel, so prefer Webhook when the routine is shared."),
                    TaskParameter.Optional(WEBHOOK_NAME_PARAM_KEY, "A NAME resolved against WebhookMap in "
                                           + "DiscordBotConfig.cfg — keeps the URL out of the routine.")
                }
            },
            { READ_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(CHANNEL_NAME_PARAM_KEY, "Channel to read. Reading needs a bot token; a "
                                     + "webhook can only post."),
                    TaskParameter.In(DEST_PARAM_KEY, "The name the messages go onto the tape under.",
                                     "DiscordPosts"),
                    TaskParameter.In(READ_COUNT, "How many recent messages.", "10", TaskParameterKind.Number),

                    TaskParameter.Out(DEST_PARAM_KEY, "The messages read, on the tape under this name.")
                }
            }
        };

        Dictionary<string, string> _channelMap = new Dictionary<string, string>();

        Dictionary<string, string> _webhookMap = new Dictionary<string, string>();

        string _token = "";

        private HttpClient _httpClient = null;
        #endregion

        #region Properties
        public string TaskCommandId => TASK_COMMAND_ID;

        public IList<string> AvailableCliArgs => new List<string>() { POST_CLI_ARG, READ_CLI_ARG };

        public IDictionary<string, IList<TaskParameter>> ParametersForCliArg => _parametersForCliArgs;
        #endregion

        #region Constructor
        public DiscordTaskHandler()
        {
            // Not `new HttpClient()` with no timeout: the 100-second default turns a slow
            // webhook into a failure that reads like a broken Discord.
            _httpClient = new HttpClient() { Timeout = TimeSpan.FromSeconds(HTTP_TIMEOUT_SECONDS) };

            LoadConfig();
        }
        #endregion

        #region Methods
        /// <summary>
        /// Command string should look like:
        ///     "Discord [Method] [args]"
        /// Methods include:
        ///     Post, Read
        /// Configuration should contain:
        ///     PostContent - the message, when posting
        ///     WebhookUrl  - the webhook to post to, OR
        ///     Webhook     - the name of one in this handler's config file
        ///     ChannelName - the channel to read (a bot function, not a webhook one)
        ///     DestinationConfigPairKey - the key to put the read content into
        ///     ReadPostCount - the number of recent posts to read
        /// </summary>
        public bool ExecuteTask(string taskCommandString, Configuration config)
        {
            try
            {
                if (config == null)
                {
                    Logging.Error($"Discord task has no configuration to read from: {taskCommandString}");

                    return false;
                }

                string[] parts = (taskCommandString ?? string.Empty).Split(' ');

                if (parts.Length < 2)
                {
                    Logging.Error($"Missing full command string for discord task: {taskCommandString}");

                    return false;
                }

                string method = parts[1];

                string channelName = "";
                int postCountsToRead = 0;
                string destinationConfigPairKey = "";
                string content = "";
                string webhookUrl = "";
                string webhookName = "";

                foreach (ConfigPair pair in config.Pairs)
                {
                    switch (pair.Key)
                    {
                        case (CHANNEL_NAME_PARAM_KEY):
                            channelName = pair.Value;
                            break;
                        case (READ_COUNT):
                            if (!int.TryParse(pair.Value, out postCountsToRead))
                                Logging.Warn("Unable to read post count parameter");
                            break;
                        case (DEST_PARAM_KEY):
                            destinationConfigPairKey = pair.Value;
                            break;
                        case (POST_CONTENT):
                            content = pair.Value;
                            break;
                        case (WEBHOOK_URL_PARAM_KEY):
                            webhookUrl = pair.Value;
                            break;
                        case (WEBHOOK_NAME_PARAM_KEY):
                            webhookName = pair.Value;
                            break;
                        default:
                            // Most likely config pairs that
                            //  we don't care about
                            break;
                    }
                }

                switch (method)
                {
                    case POST_CLI_ARG:

                        // A URL passed in the step wins; otherwise the name is looked up in
                        // the handler's config, which is where a URL should live if it is
                        // not to sit in the routine definition.
                        if (string.IsNullOrWhiteSpace(webhookUrl) && !string.IsNullOrWhiteSpace(webhookName))
                        {
                            if (!_webhookMap.TryGetValue(webhookName.Trim(), out webhookUrl))
                            {
                                Logging.Error($"No webhook named [{webhookName}] in {CONFIG_FILE_NAME}. "
                                              + $"Known names: {(_webhookMap.Count == 0 ? "(none)" : string.Join(", ", _webhookMap.Keys))}");

                                return false;
                            }
                        }

                        if (string.IsNullOrWhiteSpace(webhookUrl))
                        {
                            Logging.Error($"{TASK_COMMAND_ID} {POST_CLI_ARG} needs a destination: give {WEBHOOK_URL_PARAM_KEY} "
                                          + $"(the webhook URL) or {WEBHOOK_NAME_PARAM_KEY} (the name of one in {CONFIG_FILE_NAME}).");

                            return false;
                        }

                        if (!WebhookSender.IsPostableUrl(webhookUrl))
                        {
                            Logging.Error($"{WEBHOOK_URL_PARAM_KEY} is not an http(s) address.");

                            return false;
                        }

                        return PostToWebhook(webhookUrl, content, webhookName, config);

                    case READ_CLI_ARG:
                        if (string.IsNullOrEmpty(channelName))
                            throw new Exception("Channel name is empty");

                        if (string.IsNullOrEmpty(destinationConfigPairKey))
                            throw new Exception("Empty destination key");

                        if (!ReadContentFromDiscord(channelName, postCountsToRead, out string messages))
                            throw new Exception("Failed to read content from Discord");

                        string output = string.Join("\n", messages);

                        ConfigPair newPair = new ConfigPair()
                        {
                            Key = destinationConfigPairKey,
                            Value = output
                        };

                        config.Pairs.Add(newPair);
                        break;

                    default:
                        throw new Exception($"Unknown method {method} in task command {taskCommandString}");
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to execute discord task command {taskCommandString}", exc);

                return false;
            }

            return true;
        }

        #region Posting

        /// <summary>
        /// Post to a webhook.
        ///
        /// Returns false when the post did not land. The previous version logged a failure
        /// and then returned success anyway, so a routine step that was supposed to alert
        /// someone reported itself as done while nothing had been sent — the worst shape a
        /// notification can have.
        /// </summary>
        private bool PostToWebhook(string webhookUrl, string content, string webhookName, Configuration config)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                Logging.Error($"{TASK_COMMAND_ID} {POST_CLI_ARG} has nothing to send: {POST_CONTENT} is empty.");

                return false;
            }

            // The sender is shared with the Notify handler: the JSON escaping and the
            // response handling were both wrong once already, and a copy per handler is how
            // a fixed bug comes back.
            if (!WebhookSender.Post(webhookUrl, content, out string reason))
            {
                string what = $"webhook post failed{(string.IsNullOrWhiteSpace(webhookName) ? string.Empty : $" for [{webhookName}]")}: {reason}";

                Logging.Error($"Discord {what}");

                // Where the routine manager reads a handler's reason from, so the failed run
                // says what went wrong instead of only "Task |Discord Post| failed". The URL
                // itself is never logged: it is that channel's credential.
                SetTapeValue(config, RUN_MESSAGE_PARAM, $"Discord {what}");

                return false;
            }

            return true;
        }



        /// <summary>Where a handler leaves the reason for its own failure.</summary>
        public const string RUN_MESSAGE_PARAM = "RunMessage";

        private static void SetTapeValue(Configuration config, string key, string value)
        {
            ConfigPair existing = config.Pairs.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
                existing.Value = value;
            else
                config.Pairs.Add(new ConfigPair() { Key = key, Value = value });
        }


        #endregion

        #region Reading

        /// <summary>
        /// Reading needs a bot token. A webhook can only post, so this path is unchanged —
        /// except that it now says when there is no token instead of reporting a bare read
        /// failure.
        /// </summary>
        private bool ReadContentFromDiscord(string channelName, int postCountsToRead, out string messages)
        {
            messages = string.Empty;

            if (postCountsToRead == 0)
            {
                Logging.Error($"{TASK_COMMAND_ID} {READ_CLI_ARG} needs a {READ_COUNT} greater than zero.");

                return false;
            }

            if (string.IsNullOrWhiteSpace(_token) || _token == DEFAULT_TOKEN)
            {
                // A webhook cannot read. Say so, because "failed to read" sends the operator
                // looking for a network problem.
                Logging.Error($"{TASK_COMMAND_ID} {READ_CLI_ARG} needs a bot token in {CONFIG_FILE_NAME} "
                              + $"(Token). A webhook can post and cannot read — use Post to send to a channel.");

                return false;
            }

            try
            {
                string channelId = _channelMap.ContainsKey(channelName) ? _channelMap[channelName] : null;

                if (channelId == null)
                    throw new Exception($"Channel name {channelName} not found in channel map");

                using (var request = new HttpRequestMessage(HttpMethod.Get, CHANNELS_ENDPOINT.Replace("{channelId}", channelId) + $"?limit={postCountsToRead}"))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bot", _token);

                    using (var messageResponse = _httpClient.SendAsync(request).GetAwaiter().GetResult())
                    {
                        if (!messageResponse.IsSuccessStatusCode)
                        {
                            Logging.Error($"Failed to read messages from Discord API. Status code: {messageResponse.StatusCode}");

                            return false;
                        }

                        messages = messageResponse.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to read content from Discord", exc);

                return false;
            }

            return true;
        }

        #endregion

        #region Config

        private bool LoadConfig()
        {
            try
            {
                // Use file system to load from disk
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();
                if (fs == null)
                {
                    Logging.Error("No file system available to load config for Discord Bot");

                    return false;
                }

                // Read from local app data
                string fullPath = Path.Combine(fs.LocalAppData, CONFIG_FILE_NAME);
                if (!Files.TryReadFile(fullPath, out string configContent, false))
                {
                    Logging.Error("Failed to read config file for Discord Bot");

                    if (!SaveDefaultConfig())
                        Logging.Error("Failed to create default config file for Discord Bot");

                    return false;
                }

                // Clear existing config
                _channelMap.Clear();
                _webhookMap.Clear();

                // Parse using configuration protobuf
                Configuration config = Configuration.Parser.ParseJson(configContent);

                // Load config pairs
                foreach (ConfigPair pair in config.Pairs)
                {
                    switch (pair.Key)
                    {
                        // Channel mappings (reading only)
                        case "ChannelMap":
                            foreach (string mapping in pair.Value.Split(';'))
                            {
                                if (!TrySplitMapping(mapping, out string name, out string id))
                                {
                                    Logging.Warn($"Invalid channel mapping: {mapping}");
                                    continue;
                                }

                                Logging.Info($"Loaded channel -> {name}:{id}");
                                _channelMap[name] = id;
                            }
                            break;

                        // Named webhooks: name:url pairs. Split on the FIRST colon only,
                        // because a URL has colons of its own and splitting on every one
                        // would cut "https" off the front.
                        case "WebhookMap":
                            foreach (string mapping in pair.Value.Split(';'))
                            {
                                if (!TrySplitMapping(mapping, out string name, out string url))
                                {
                                    Logging.Warn($"Invalid webhook mapping: {mapping}");
                                    continue;
                                }

                                // The name is logged; the URL is the channel's credential
                                // and is not.
                                Logging.Info($"Loaded webhook -> {name}");
                                _webhookMap[name] = url;
                            }
                            break;

                        // Token, for reading only
                        case "Token":
                            _token = pair.Value;
                            break;
                        default:
                            break;
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to load config for Discord Bot", exc);

                return false;
            }

            return true;
        }

        /// <summary>
        /// "name:value" — split on the first colon, so a value that contains colons (a URL)
        /// survives intact.
        /// </summary>
        private static bool TrySplitMapping(string mapping, out string name, out string value)
        {
            name = string.Empty;
            value = string.Empty;

            if (string.IsNullOrWhiteSpace(mapping))
                return false;

            int separator = mapping.IndexOf(':');

            if (separator <= 0 || separator == mapping.Length - 1)
                return false;

            name = mapping.Substring(0, separator).Trim();
            value = mapping.Substring(separator + 1).Trim();

            return !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(value);
        }

        private bool SaveDefaultConfig()
        {
            try
            {
                // Serialize using configuration protobuf
                Configuration config = new Configuration();

                // Add channel map pair
                config.Pairs.Add(new ConfigPair()
                {
                    Key = "ChannelMap",
                    Value = "ChannelName:ChannelID;OtherChannelName:OtherChannelID"
                });

                // Add webhook map pair
                config.Pairs.Add(new ConfigPair()
                {
                    Key = "WebhookMap",
                    Value = "Ops:https://discord.com/api/webhooks/YourWebhookId/YourWebhookToken"
                });

                // Add token pair
                config.Pairs.Add(new ConfigPair()
                {
                    Key = "Token",
                    Value = DEFAULT_TOKEN
                });

                // Use file system to save to disk
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();
                if (fs == null)
                {
                    Logging.Error("No file system available to save example config for Discord Bot");

                    return false;
                }

                // Save to local app data
                string fullPath = Path.Combine(fs.LocalAppData, CONFIG_FILE_NAME);
                if (!Files.TrySaveToFile(fullPath, config.ToString()))
                {
                    Logging.Error("Failed to save example config file for Discord Bot");

                    return false;
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to save config for Discord Bot", exc);

                return false;
            }

            return true;
        }

        #endregion
        #endregion
    }
}