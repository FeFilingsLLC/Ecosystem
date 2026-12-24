using ES.Routine.GitHubAuth;
using ES.Routine.Interfaces;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.IO;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;

namespace ES.Routine.TaskHandlers.HttpTask
{
    /// <summary>
    /// Calls an HTTP endpoint and puts the answer on the tape, so a routine can reach a service that
    /// is not one of the harness's own.
    ///
    /// The Project Board is its first user, but nothing here knows about boards: the step names a
    /// TARGET, and the target's address, headers and credential live in this handler's own config
    /// file. Same discipline as Notify — the routine says WHO, the handler's config says HOW. That is
    /// what keeps a token out of a routine's parameters, which the console shows and routines.dat
    /// stores in the clear.
    ///
    /// <code>
    /// Http Get   HttpTarget=board
    ///            HttpPath=/boards/estate/cards?overdue=true
    ///            HttpOutputKey=OverdueCards
    ///
    /// Http Send  HttpTarget=board
    ///            HttpPath=/boards/estate/cards
    ///            HttpMethod=POST
    ///            HttpBody={"columnId":2,"title":"Nightly check","assignedAgentId":"software-1"}
    ///            HttpOutputKey=CreatedCard
    /// </code>
    ///
    /// ⚠️ <b>A step that gets a refusal records WHY.</b> The status and the body both land on the
    /// tape before the step fails, so a run's history holds the service's own sentence ("column
    /// [Doing] still holds 2 card(s): …") rather than a bare "500". A service's refusal is written
    /// for a caller, and here the caller is a routine nobody is watching.
    ///
    /// ⚠️ <b>The target owns the origin.</b> <c>HttpPath</c> must be a path — it is appended to the
    /// configured base address and anything carrying a scheme, a host or a query-less absolute URL is
    /// refused, so a routine cannot turn this step into a request to somewhere the owner never named.
    /// </summary>
    public class HttpTaskHandler : IRoutineTaskHandler
    {
        #region Constants
        const string TASK_COMMAND_ID = "Http";

        const string GET_CLI_ARG = "Get";
        const string SEND_CLI_ARG = "Send";

        const string TARGET_PARAM = "HttpTarget";
        const string PATH_PARAM = "HttpPath";
        const string METHOD_PARAM = "HttpMethod";
        const string BODY_PARAM = "HttpBody";
        const string BODY_MODE_PARAM = "HttpBodyMode";
        const string HEADERS_PARAM = "HttpHeaders";
        const string TIMEOUT_PARAM = "HttpTimeoutSeconds";
        const string OUTPUT_KEY_PARAM = "HttpOutputKey";
        const string ALLOW_STATUS_PARAM = "HttpAllowStatus";

        /// <summary>The status always lands here, whatever the outcome — a run's history should say
        /// what the service answered even when the answer was not accepted.</summary>
        public const string STATUS_PARAM = "HttpStatus";

        const string DEFAULT_OUTPUT_KEY = "HttpResponse";
        const string DEFAULT_METHOD = "POST";

        /// <summary>Where the console gets the list of target names and verbs. A Choice names a section
        /// of the handler-values config (RoutineValues.cfg) rather than a list in this class, so the
        /// owner can change what is offered without a redeploy. The target names must also exist in
        /// this handler's own config, which is where their addresses and credentials live.</summary>
        public const string TARGETS_SOURCE = "httptargets";
        public const string METHODS_SOURCE = "httpmethods";
        public const string BODY_MODES_SOURCE = "httpbodymodes";

        const string BODY_MODE_RAW = "raw";
        const string BODY_MODE_JSON = "json";

        const string CONFIG_FILE_NAME = "HttpTaskHandlerConfig.cfg";

        // name=value;name=value — '=' between name and value, ';' between entries (an address is a URL
        // and full of colons, so ':' cannot be the separator). A target's several headers are '|'
        // between them, which keeps ';' free to mean "next entry".
        const string TARGETS_CONFIG_KEY = "Targets";
        const string TARGET_HEADERS_CONFIG_KEY = "TargetHeaders";
        const string TARGET_TOKEN_FILES_CONFIG_KEY = "TargetTokenFiles";
        const string TARGET_APP_METADATA_CONFIG_KEY = "TargetAppMetadata";
        const string TARGET_APP_KEYS_CONFIG_KEY = "TargetAppKeys";

        /// <summary>Where a handler leaves the reason for its own failure. The runner reads this when a
        /// step returns false, and only from the step that failed.</summary>
        public const string RUN_MESSAGE_PARAM = "RunMessage";

        const int DEFAULT_TIMEOUT_SECONDS = 30;
        const int MAX_TIMEOUT_SECONDS = 600;

        /// <summary>How much of a response body goes on the tape. A run's values are carried in memory
        /// and in the session; a 5 MB page dumped into a value is not a result, it is a problem.</summary>
        const int MAX_BODY_CHARS = 512 * 1024;

        /// <summary>How much of a body goes in the FAILURE line, which a person reads.</summary>
        const int FAILURE_SNIPPET_CHARS = 300;
        #endregion

        #region Members
        readonly Dictionary<string, string> _targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, List<string>> _targetHeaders = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> _targetTokenFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> _targetAppMetadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string> _targetAppKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static readonly HttpClient _client = new HttpClient();

        readonly Dictionary<string, IList<TaskParameter>> _parametersForCliArgs = new Dictionary<string, IList<TaskParameter>>()
        {
            { GET_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(TARGET_PARAM, "Which configured target to call. Its address, headers and "
                                     + "credential live in HttpTaskHandlerConfig.cfg, not in this routine.",
                                     "board", TaskParameterKind.Choice, TARGETS_SOURCE),
                    TaskParameter.In(PATH_PARAM, "The path to ask for, appended to the target's address. A path "
                                     + "only — a full URL is refused, because the target owns the origin.",
                                     "/boards/estate/cards?overdue=true"),
                    TaskParameter.Optional(HEADERS_PARAM, "Extra headers for this call, as Name: value pairs "
                                           + "separated by semicolons. Credentials do not belong here — put them "
                                           + "in the target.", "Accept: application/json"),
                    TaskParameter.Optional(TIMEOUT_PARAM, "How long to wait for an answer. 30 seconds by default, "
                                           + "600 at most.", "30", TaskParameterKind.Duration),
                    TaskParameter.Optional(OUTPUT_KEY_PARAM, "The name the response body lands on, for a later step.",
                                           DEFAULT_OUTPUT_KEY),
                    TaskParameter.Optional(ALLOW_STATUS_PARAM, "A status that is an acceptable answer rather "
                                           + "than a failure, comma-separated. A create that may already have "
                                           + "happened is the usual reason.", "409"),

                    TaskParameter.Out(STATUS_PARAM, "The status the service answered with."),
                    TaskParameter.Out(OUTPUT_KEY_PARAM, "The response body.")
                }
            },
            { SEND_CLI_ARG, new List<TaskParameter>()
                {
                    TaskParameter.In(TARGET_PARAM, "Which configured target to call.", "board",
                                     TaskParameterKind.Choice, TARGETS_SOURCE),
                    TaskParameter.In(PATH_PARAM, "The path to send to, appended to the target's address.",
                                     "/boards/estate/cards"),
                    TaskParameter.Optional(METHOD_PARAM, "The verb. POST unless you say otherwise.", DEFAULT_METHOD,
                                           TaskParameterKind.Choice, METHODS_SOURCE),
                    TaskParameter.Optional(BODY_PARAM, "The request body, as JSON. Sent as application/json.",
                                           "{\"columnId\":2,\"title\":\"Nightly check\"}"),
                    TaskParameter.Optional(BODY_MODE_PARAM, "How values in the body are substituted: raw, or json (escape substituted values inside a JSON template).", BODY_MODE_RAW, TaskParameterKind.Choice, BODY_MODES_SOURCE),
                    TaskParameter.Optional(HEADERS_PARAM, "Extra headers for this call, as Name: value pairs "
                                           + "separated by semicolons.", "X-Board-Request: 1"),
                    TaskParameter.Optional(TIMEOUT_PARAM, "How long to wait for an answer. 30 seconds by default, "
                                           + "600 at most.", "30", TaskParameterKind.Duration),
                    TaskParameter.Optional(OUTPUT_KEY_PARAM, "The name the response body lands on, for a later step.",
                                           DEFAULT_OUTPUT_KEY),
                    TaskParameter.Optional(ALLOW_STATUS_PARAM, "A status that is an acceptable answer rather "
                                           + "than a failure, comma-separated.", "409"),

                    TaskParameter.Out(STATUS_PARAM, "The status the service answered with."),
                    TaskParameter.Out(OUTPUT_KEY_PARAM, "The response body.")
                }
            }
        };
        #endregion

        #region Properties
        public string TaskCommandId => TASK_COMMAND_ID;

        public IList<string> AvailableCliArgs => new List<string>() { GET_CLI_ARG, SEND_CLI_ARG };

        public IDictionary<string, IList<TaskParameter>> ParametersForCliArg => _parametersForCliArgs;
        #endregion

        #region Constructor
        public HttpTaskHandler()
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

                string verb = MethodOf(taskCommandString);

                if (!string.Equals(verb, GET_CLI_ARG, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(verb, SEND_CLI_ARG, StringComparison.OrdinalIgnoreCase))
                {
                    return Refuse(config, $"[{verb}] is not a verb this handler knows. Use {GET_CLI_ARG} or {SEND_CLI_ARG}.");
                }

                bool sending = string.Equals(verb, SEND_CLI_ARG, StringComparison.OrdinalIgnoreCase);

                string targetName = ReadValue(config, TARGET_PARAM);

                if (string.IsNullOrWhiteSpace(targetName))
                    return Refuse(config, $"{TARGET_PARAM} is required and was empty");

                if (!_targets.TryGetValue(targetName.Trim(), out string baseAddress))
                {
                    return Refuse(config, $"no target named [{targetName}] in {CONFIG_FILE_NAME}. "
                                          + $"Known: {(_targets.Count == 0 ? "(none — the file has no {TARGETS_CONFIG_KEY} entry)" : string.Join(", ", _targets.Keys))}");
                }

                string path = (ReadValue(config, PATH_PARAM) ?? string.Empty).Trim();

                if (string.IsNullOrWhiteSpace(path))
                    return Refuse(config, $"{PATH_PARAM} is required and was empty");

                path = RoutineTape.Substitute(path, config, TASK_COMMAND_ID);

                // ⚠️ The target owns the origin: a routine may choose a PATH, never a destination.
                if (path.Contains("://"))
                    return Refuse(config, $"{PATH_PARAM} [{path}] looks like a whole URL. Give a path — "
                                          + $"the target [{targetName}] already names the host, and a routine may not "
                                          + "reach somewhere the owner never configured.");

                if (!path.StartsWith("/", StringComparison.Ordinal))
                    return Refuse(config, $"{PATH_PARAM} [{path}] must start with '/' — it is appended to "
                                          + $"[{baseAddress}].");

                string httpMethod = sending
                    ? ReadOrKeep(ReadValue(config, METHOD_PARAM), DEFAULT_METHOD).ToUpperInvariant()
                    : "GET";

                string body = ReadValue(config, BODY_PARAM);

                // A body on a GET is an author meaning something, and quietly dropping it is how a
                // routine looks like it ran and did nothing.
                if (!sending && !string.IsNullOrWhiteSpace(body))
                    return Refuse(config, $"{GET_CLI_ARG} does not send a body; use {SEND_CLI_ARG}.");

                if (!string.IsNullOrWhiteSpace(body))
                {
                    string bodyMode = ReadOrKeep(ReadValue(config, BODY_MODE_PARAM), BODY_MODE_RAW).Trim();

                    if (string.Equals(bodyMode, BODY_MODE_JSON, StringComparison.OrdinalIgnoreCase))
                        body = RoutineTape.SubstituteJson(body, config, TASK_COMMAND_ID);
                    else if (string.Equals(bodyMode, BODY_MODE_RAW, StringComparison.OrdinalIgnoreCase)
                             || bodyMode.Length == 0)
                        body = RoutineTape.Substitute(body, config, TASK_COMMAND_ID);
                    else
                        return Refuse(config, $"{BODY_MODE_PARAM} [{bodyMode}] is not a mode this handler knows. Use {BODY_MODE_RAW} or {BODY_MODE_JSON}.");
                }

                if (!TryBuildHeaders(config, targetName, out List<string> headers, out string headerError))
                    return Refuse(config, headerError);

                string token = ResolveTargetToken(targetName, out string tokenError);

                if (!string.IsNullOrEmpty(tokenError))
                    return Refuse(config, tokenError);

                if (!TryReadTimeout(config, out int timeoutSeconds, out string timeoutError))
                    return Refuse(config, timeoutError);

                string outputKey = ReadOrKeep(ReadValue(config, OUTPUT_KEY_PARAM), DEFAULT_OUTPUT_KEY);
                string url = baseAddress.TrimEnd('/') + path;

                return Call(config, targetName, httpMethod, url, body, headers, token, timeoutSeconds, outputKey);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to execute {TASK_COMMAND_ID} task command {taskCommandString}", exc);

                return false;
            }
        }

        /// <summary>
        /// Make the call and decide whether its answer counts.
        ///
        /// The status and the body go on the tape FIRST, whatever happens, so a later step — or a
        /// person reading the run — can see what came back even when the step fails. Then a status
        /// outside 2xx (and not named in HttpAllowStatus) fails the step with the service's own words.
        /// </summary>
        bool Call(Configuration config, string targetName, string httpMethod, string url, string body,
                  List<string> headers, string token, int timeoutSeconds, string outputKey)
        {
            using (HttpRequestMessage request = new HttpRequestMessage(new HttpMethod(httpMethod), url))
            {
                if (!string.IsNullOrWhiteSpace(body))
                    request.Content = new StringContent(body, Encoding.UTF8, "application/json");

                foreach (string header in headers)
                {
                    int colon = header.IndexOf(':');

                    if (colon <= 0)
                        return Refuse(config, $"the header [{header}] is not written as Name: value");

                    request.Headers.TryAddWithoutValidation(header.Substring(0, colon).Trim(),
                                                            header.Substring(colon + 1).Trim());
                }

                if (!string.IsNullOrWhiteSpace(token))
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token.Trim());

                using (CancellationTokenSource cancel = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)))
                {
                    int status;
                    string text;

                    try
                    {
                        using (HttpResponseMessage response = _client.SendAsync(request, cancel.Token)
                                                                     .GetAwaiter().GetResult())
                        {
                            status = (int)response.StatusCode;
                            text = response.Content == null
                                ? string.Empty
                                : response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return Refuse(config, $"[{targetName}] did not answer within {timeoutSeconds} seconds "
                                              + $"({httpMethod} {url}).");
                    }
                    catch (Exception exc)
                    {
                        return Refuse(config, $"[{targetName}] could not be reached ({httpMethod} {url}): {exc.Message}");
                    }

                    // On the tape regardless of the verdict — the body of a refusal is the useful part.
                    SetTapeValue(config, STATUS_PARAM, status.ToString());
                    SetTapeValue(config, outputKey, Trim(text, MAX_BODY_CHARS));

                    if (status < 200 || status > 299)
                    {
                        if (IsAllowedStatus(config, status))
                        {
                            Logging.Info($"{TASK_COMMAND_ID}: [{targetName}] answered {status}, which this step "
                                         + $"accepts ({httpMethod} {url}); {text.Length} characters on [{outputKey}]");

                            return true;
                        }

                        return Refuse(config, $"[{targetName}] answered {status} to {httpMethod} {url}: "
                                              + Trim(text, FAILURE_SNIPPET_CHARS));
                    }

                    // ⚠️ The body is never logged: it is a service's answer, and an answer can carry
                    // what the service knows, including something it should not have said.
                    Logging.Info($"{TASK_COMMAND_ID}: [{targetName}] answered {status} ({httpMethod} {url}); "
                                 + $"{text.Length} characters on [{outputKey}]");

                    return true;
                }
            }
        }
        #endregion

        #region Config
        /// <summary>
        /// Read this handler's own config, which is the estate's usual proto-JSON Configuration — the
        /// same shape as the other handlers' files, so it is editable the same way and readable by the
        /// same tools.
        ///
        /// ⚠️ <b>This file holds no credential.</b> A target names the FILE its token lives in; reading
        /// it at call time means the token has one home (the service that owns it) rather than two that
        /// can drift — and it means an unreadable config cannot leak one.
        /// </summary>
        bool LoadConfig()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                if (fs == null)
                {
                    Logging.Error("No file system available to load config for Http");

                    return false;
                }

                string fullPath = Path.Combine(fs.LocalAppData, CONFIG_FILE_NAME);

                if (!Files.TryReadFile(fullPath, out string configContent, false))
                {
                    Logging.Error($"No {CONFIG_FILE_NAME} for the Http handler — writing an example at {fullPath}");

                    if (!SaveDefaultConfig(fullPath))
                        Logging.Error("Failed to create the example config for Http");

                    return false;
                }

                Configuration parsed = Configuration.Parser.ParseJson(configContent);

                bool loaded = LoadConfigText(parsed);

                Logging.Info($"{TASK_COMMAND_ID} handler knows {_targets.Count} target(s): "
                             + (_targets.Count == 0 ? "(none)" : string.Join(", ", _targets.Keys)));

                return loaded;
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to load the Http handler's config", exc);

                return false;
            }
        }

        /// <summary>
        /// Turn a parsed config into this handler's targets. Separate from the file read so a test can
        /// drive the handler against a configuration it wrote itself — the same parse, without needing
        /// the estate's file system to exist.
        /// </summary>
        public bool LoadConfigText(Configuration parsed)
        {
            _targets.Clear();
            _targetHeaders.Clear();
            _targetTokenFiles.Clear();
            _targetAppMetadata.Clear();
            _targetAppKeys.Clear();

            if (parsed == null)
                return false;

            foreach (ConfigPair pair in parsed.Pairs)
            {
                if (string.Equals(pair.Key, TARGETS_CONFIG_KEY, StringComparison.OrdinalIgnoreCase))
                    ReadPairs(pair.Value, _targets);
                else if (string.Equals(pair.Key, TARGET_HEADERS_CONFIG_KEY, StringComparison.OrdinalIgnoreCase))
                    ReadHeaderPairs(pair.Value);
                else if (string.Equals(pair.Key, TARGET_TOKEN_FILES_CONFIG_KEY, StringComparison.OrdinalIgnoreCase))
                    ReadPairs(pair.Value, _targetTokenFiles);
                else if (string.Equals(pair.Key, TARGET_APP_METADATA_CONFIG_KEY, StringComparison.OrdinalIgnoreCase))
                    ReadPairs(pair.Value, _targetAppMetadata);
                else if (string.Equals(pair.Key, TARGET_APP_KEYS_CONFIG_KEY, StringComparison.OrdinalIgnoreCase))
                    ReadPairs(pair.Value, _targetAppKeys);
            }

            return _targets.Count > 0;
        }

        static void ReadPairs(string value, Dictionary<string, string> into)
        {
            foreach (string entry in value.Split(';'))
            {
                int equals = entry.IndexOf('=');

                if (equals <= 0)
                    continue;

                into[entry.Substring(0, equals).Trim()] = entry.Substring(equals + 1).Trim();
            }
        }

        void ReadHeaderPairs(string value)
        {
            foreach (string entry in value.Split(';'))
            {
                int equals = entry.IndexOf('=');

                if (equals <= 0)
                    continue;

                string name = entry.Substring(0, equals).Trim();
                List<string> headers = new List<string>();

                foreach (string header in entry.Substring(equals + 1).Split('|'))
                {
                    if (!string.IsNullOrWhiteSpace(header))
                        headers.Add(header.Trim());
                }

                _targetHeaders[name] = headers;
            }
        }

        /// <summary>An example, in the estate's proto-JSON shape. It names no real service: the first
        /// user writes its own, and a generic handler that shipped pointing at one service would be a
        /// surprise the day somebody deployed it somewhere else.</summary>
        bool SaveDefaultConfig(string fullPath)
        {
            try
            {
                Configuration example = new Configuration();

                example.Pairs.Add(new ConfigPair()
                {
                    Key = TARGETS_CONFIG_KEY,
                    Value = "example=https://api.example.com/v1"
                });

                example.Pairs.Add(new ConfigPair()
                {
                    Key = TARGET_HEADERS_CONFIG_KEY,
                    Value = "example=Accept: application/json|X-Board-Request: 1"
                });

                example.Pairs.Add(new ConfigPair()
                {
                    Key = TARGET_TOKEN_FILES_CONFIG_KEY,
                    Value = "example=/path/to/a/file/holding/a/bearer/token"
                });

                return Files.TrySaveToFile(fullPath, example.ToString());
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to write the example config for Http", exc);

                return false;
            }
        }

        /// <summary>A target's token, from the file it names — read at call time, so rotating the
        /// service's token needs no change here.</summary>
        string ResolveTargetToken(string targetName, out string error)
        {
            error = null;

            if (_targetTokenFiles.TryGetValue(targetName, out string path) && !string.IsNullOrWhiteSpace(path))
            {
                if (!Files.TryReadFile(path, out string token, false))
                {
                    error = $"{TASK_COMMAND_ID}: the token file for [{targetName}] could not be read ({path})";
                    Logging.Error(error);
                    return null;
                }

                return token == null ? null : token.Trim();
            }

            if (_targetAppMetadata.TryGetValue(targetName, out string metadataPath)
                && _targetAppKeys.TryGetValue(targetName, out string keyPath))
            {
                try
                {
                    return GitHubAppAuth.GetInstallationToken(metadataPath, keyPath);
                }
                catch (Exception exc)
                {
                    error = $"{TASK_COMMAND_ID}: GitHub App token for [{targetName}] failed: {exc.Message}";
                    Logging.Error(error);
                    return null;
                }
            }

            return null;
        }

        bool TryBuildHeaders(Configuration config, string targetName, out List<string> headers, out string error)
        {
            headers = new List<string>();
            error = string.Empty;

            if (_targetHeaders.TryGetValue(targetName, out List<string> configured))
            {
                foreach (string header in configured)
                    headers.Add(RoutineTape.Substitute(header, config, TASK_COMMAND_ID));
            }

            string extra = ReadValue(config, HEADERS_PARAM);

            if (!string.IsNullOrWhiteSpace(extra))
            {
                extra = RoutineTape.Substitute(extra, config, TASK_COMMAND_ID);

                foreach (string header in extra.Split(';'))
                {
                    if (string.IsNullOrWhiteSpace(header))
                        continue;

                    if (header.IndexOf(':') <= 0)
                    {
                        error = $"{HEADERS_PARAM} entry [{header.Trim()}] is not written as Name: value";

                        return false;
                    }

                    headers.Add(header.Trim());
                }
            }

            return true;
        }

        static bool TryReadTimeout(Configuration config, out int seconds, out string error)
        {
            seconds = DEFAULT_TIMEOUT_SECONDS;
            error = string.Empty;

            string raw = ReadValue(config, TIMEOUT_PARAM);

            if (string.IsNullOrWhiteSpace(raw))
                return true;

            if (!int.TryParse(raw.Trim(), out int parsed) || parsed <= 0)
            {
                error = $"{TIMEOUT_PARAM} [{raw}] is not a number of seconds";

                return false;
            }

            if (parsed > MAX_TIMEOUT_SECONDS)
            {
                error = $"{TIMEOUT_PARAM} [{parsed}] is longer than the {MAX_TIMEOUT_SECONDS} second ceiling — "
                        + "a routine that waits ten minutes on a web call is a routine that will be found stuck.";

                return false;
            }

            seconds = parsed;

            return true;
        }

        static bool IsAllowedStatus(Configuration config, int status)
        {
            string allowed = ReadValue(config, ALLOW_STATUS_PARAM);

            if (string.IsNullOrWhiteSpace(allowed))
                return false;

            foreach (string entry in allowed.Split(','))
                if (int.TryParse(entry.Trim(), out int value) && value == status)
                    return true;

            return false;
        }
        #endregion

        #region Helpers
        static string MethodOf(string taskCommandString)
        {
            string[] parts = (taskCommandString ?? string.Empty).Split(' ');

            return parts.Length < 2 ? string.Empty : parts[1];
        }

        static string ReadValue(Configuration config, string key)
        {
            foreach (ConfigPair pair in config.Pairs)
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value;

            return string.Empty;
        }

        /// <summary>
        /// Write an output. The most recent pair for the key is updated in place rather than a second
        /// pair being added, so a run's outputs do not accumulate duplicates of themselves; a key that
        /// is not on the tape yet is appended at the end.
        /// </summary>
        static void SetTapeValue(Configuration config, string key, string value)
        {
            ConfigPair latest = null;

            foreach (ConfigPair pair in config.Pairs)
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    latest = pair;

            if (latest != null)
            {
                latest.Value = value;

                return;
            }

            config.Pairs.Add(new ConfigPair() { Key = key, Value = value });
        }

        static bool Refuse(Configuration config, string reason)
        {
            Logging.Error($"{TASK_COMMAND_ID}: {reason}");

            SetTapeValue(config, RUN_MESSAGE_PARAM, reason);

            return false;
        }

        static string Trim(string value, int limit)
        {
            if (value == null)
                return string.Empty;

            return value.Length <= limit
                ? value
                : value.Substring(0, limit) + $"\n… truncated ({value.Length:N0} characters in all)";
        }

        static string ReadOrKeep(string value, string fallback) =>
            string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        #endregion
    }
}
