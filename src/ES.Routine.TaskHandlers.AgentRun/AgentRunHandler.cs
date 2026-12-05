using ES.Proto.Agents;
using ES.Proto.Engine;
using ES.Routine.Interfaces;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Proto.Clients;
using Fe.Proto.Config;
using Fe.Proto.TimeKeeping;
using Grpc.Net.Client;
using System;
using System.Collections.Generic;
using System.Text;
using System.IO;

namespace ES.Routine.TaskHandlers.AgentRun
{
    /// <summary>
    /// Runs an agent thread on the engine, as a routine task.
    ///
    /// The point of this handler is threads. A routine that passes no ThreadId
    /// starts a new one; a routine that passes the ThreadId it got back last time
    /// CONTINUES that thread, and the agent resumes with everything already said
    /// and done — the tool results included. That is what lets a recurring job
    /// keep its context instead of re-deriving it from scratch every morning.
    ///
    /// The resulting ThreadId is always written back to the task's configuration,
    /// so a routine that stores its parameters between runs continues one thread
    /// for as long as it keeps passing it back.
    /// </summary>
    public class AgentRunHandler : IRoutineTaskHandler
    {
        #region Constants
        /// <summary>
        /// The step string is "<id> <arg>", so this reads "Agent Run".
        ///
        /// ⚠️ It used to be "Run", which made the step read "Run Run" — a name that said nothing about what
        /// it did next to `Git Sync` and `Notify Send`. Existing routines still say "Run Run": the handler
        /// reports the old id through <see cref="LegacyTaskCommandIds"/> so an untranslated routine keeps
        /// running instead of failing with "no handler".
        /// </summary>
        const string AGENT_RUN_COMMAND = "Agent";

        /// <summary>
        /// The METHOD half of a step's command, which is the second word: a step reads "Agent Run".
        ///
        /// ⚠️ ITS OWN CONSTANT, NEVER <see cref="AGENT_RUN_COMMAND"/>. Validation splits a command into
        /// handler and method and looks the method up in <see cref="ParametersForCliArg"/>. When the command id was
        /// renamed "Run" → "Agent", keying that map by the command constant silently renamed the METHOD too, so no
        /// command could validate: "Agent Run" asked for method "Run" and found "Agent", and plain "Agent" asked
        /// for "" and found "Agent". Every routine with an Agent step became unsaveable — found by the round-trip
        /// test on the live manager, 2026-11-16.
        /// </summary>
        const string AGENT_RUN_METHOD = "Run";

        const string AGENT_ID_PARAM = "AgentId";
        const string PROMPT_PARAM = "Prompt";
        const string THREAD_ID_PARAM = "ThreadId";

        /// <summary>
        /// Where the session id this step ran in is left on the tape.
        ///
        /// ⚠️ Deliberately NOT named <c>ThreadId</c>, and that is the whole point. The handler reads its
        /// parameters from the RUN TAPE, and the tape keeps one pair per key with the newest value winning — so
        /// an OUTPUT named <c>ThreadId</c> silently satisfies the <c>ThreadId</c> INPUT of every later `Run Run`
        /// step, and the routine ends up running entirely inside the FIRST step's session whatever `AgentId` the
        /// later steps name.
        ///
        /// Seen live on 2026-10-09: a five-agent routine implemented, verified AND deployed a site change inside
        /// one operations-officer session — the verification reviewing its own work. Continuation is opt-in now:
        /// a later step that means it writes <c>ThreadId={LastThreadId}</c>.
        /// </summary>
        const string LAST_THREAD_ID_PARAM = "LastThreadId";
        const string TAGS_PARAM = "Tags";

        /// <summary>
        /// Which engine this step calls. Optional: absent means the manager's configured engine, which is
        /// what a routine manager sitting beside its engine wants. Present means a routine running on one
        /// box can drive an engine on another — the reason the routine manager is allowed to have more than
        /// one engine at all.
        /// </summary>
        const string ENGINE_URL_PARAM = "EngineURL";
        /// <summary>
        /// Where the handler leaves its reason for the routine manager to read.
        /// A handler returns only true or false, so without this a failed run
        /// reaches the operator as "Task failed" and nothing else.
        /// </summary>
        public const string RUN_MESSAGE_PARAM = "RunMessage";

        const string OUTPUT_PARAM_KEY = "OutputKey";

        const string CONFIG_FILE_NAME = "AgentRunHandlerConfig.cfg";

        /// <summary>
        /// How long one agent run may take, as a ceiling on the streaming call.
        ///
        /// ⚠️ THIS IS NOT A GUESS ANY MORE — 30 was too low and it cost real runs. On 2026-10-16 a
        /// step that filled a board and then ran an implementation hit the ceiling EXACTLY (step 5 ran
        /// 29.9 minutes of a 31.2-minute run) and the routine manager cancelled the stream. The
        /// engine's run does NOT stop when the stream is cancelled: the agent carried on working with
        /// nobody listening, and the routine reported a failed step whose message was the in-flight
        /// tool call — "Native tool call -> wait — Call canceled by the client." A scheduled run had
        /// died the same way the day before, on an implement step with a build in it.
        ///
        /// So: a step doing real work takes longer than half an hour, and a cancelled stream ORPHANS
        /// the run rather than stopping it.
        ///
        /// Tunable from AgentRunHandlerConfig.cfg (`RunTimeoutMinutes`) so the next adjustment is a
        /// config change rather than a redeploy. A value below the floor is ignored, because a timeout
        /// of a minute is not a setting, it is a mistake.
        /// </summary>
        const int DEFAULT_RUN_TIMEOUT_MINUTES = 120;

        const int MIN_RUN_TIMEOUT_MINUTES = 10;

        /// <summary>
        /// Used when no config file is present. The engine runs on the same host as
        /// the routine manager in this estate.
        /// </summary>
        const string DEFAULT_ENGINE_URL = "http://127.0.0.1:9797";
        #endregion

        #region Members
        string _engineURL = DEFAULT_ENGINE_URL;

        /// <summary>
        /// The engine's keyed port, when this box is meant to call it over TLS. 0 means plaintext — the
        /// rollout is per edge, not all at once, because each one has to be proved on its own.
        /// </summary>
        int _engineTLSPort;

        int _runTimeoutMinutes = DEFAULT_RUN_TIMEOUT_MINUTES;

        // ⚠️ The METHOD, not the handler id. A stored command is "<handler id> <method>" — "Agent Run", which is
        // what every routine on the estate already says — so the method this handler answers to is "Run". This
        // listed "Agent", which made the catalogue report a method that does not exist and no parameters for the
        // one that does; the console drew an agent step with no fields.
        IList<string> _availableCliArgs = new List<string>()
        {
            AGENT_RUN_METHOD
        };

        Dictionary<string, IList<TaskParameter>> _parametersForCliArg = new Dictionary<string, IList<TaskParameter>>()
        {
            { AGENT_RUN_METHOD, new List<TaskParameter>()
                {
                    TaskParameter.In(AGENT_ID_PARAM, "Which agent runs this step. It has to be an agent the "
                                     + "engine knows, with the tools the work needs.",
                                     "kb-verifier", TaskParameterKind.Reference, "agents"),
                    TaskParameter.In(PROMPT_PARAM, "What to ask it. A prompt, so anything goes.",
                                     "Verify the KB's claims about the front-door host against that host..."),
                    TaskParameter.Optional(THREAD_ID_PARAM, "Continue an existing session instead of starting a "
                                           + "new one. Name it only when this step MEANS to continue one, e.g. "
                                           + "ThreadId={LastThreadId} from an earlier step."),
                    TaskParameter.Optional(TAGS_PARAM, "Tags for the session, comma separated.", "kb,daily"),
                    TaskParameter.Optional(ENGINE_URL_PARAM, "Which engine runs this step, e.g. "
                                           + "http://engine-host:9797. Leave it blank to use this routine "
                                           + "manager's configured engine."),
                    TaskParameter.Optional(OUTPUT_PARAM_KEY, "The name the answer is also saved onto the run's "
                                           + "tape under.", "KbVerifyResult"),

                    TaskParameter.Out(OUTPUT_PARAM_KEY, "The agent's answer, on the tape under this name."),
                    TaskParameter.Out(LAST_THREAD_ID_PARAM, "The session this step ran in. Feed it to a later "
                                           + "step as ThreadId to continue THIS conversation there — it is not "
                                           + "an input to this step, so naming it costs nothing.")
                }
            }
        };
        #endregion

        #region Constructor
        public AgentRunHandler()
        {
            if (!LoadConfig())
            {
                // Not fatal, unlike the LLM query handler's missing URL: this has a
                // working default for a routine manager sitting beside the engine.
                Logging.Warn($"{nameof(AgentRunHandler)} has no usable {CONFIG_FILE_NAME}; using {DEFAULT_ENGINE_URL}.");
            }
        }
        #endregion

        #region Properties
        public string TaskCommandId => AGENT_RUN_COMMAND;

        /// <summary>The ids this handler used to answer to, so a routine written before the rename still runs.</summary>
        public static IList<string> LegacyCommandIds => new List<string>() { "Run" };

        public IList<string> AvailableCliArgs => _availableCliArgs;

        public IDictionary<string, IList<TaskParameter>> ParametersForCliArg => _parametersForCliArg;
        #endregion

        #region Task
        /// <summary>
        /// Replace <c>{Name}</c> in a prompt with the value of Name on the run, when Name is one the run HOLDS.
        ///
        /// ⚠️ That rule is what makes it safe: a name the run does not hold is left exactly as written, so a
        /// prompt containing braces — a JSON example, a code sample — is not mangled by the mere presence of
        /// <c>{</c>. Only a brace pair that names a value the run actually has is a substitution.
        ///
        /// ⚠️ Public so the rule can be tested directly: the alternative is a test that has to reach the engine to
        /// find out whether a prompt was mangled.
        ///
        /// This is what lets a routine repeat over items: ONE prompt with <c>{HostName}</c> in it, and each child
        /// run of a <c>ForEach Over</c> step gets its own host.
        /// </summary>
        public static string Substitute(string prompt, Configuration config)
            => ES.Routine.Interfaces.RoutineTape.Substitute(prompt, config, AGENT_RUN_COMMAND);

        /// <summary>
        /// The most recent value for a key on the run's values, and whether the key was there at all.
        /// ⚠️ The newest wins: the tape carries a step's own parameters as well as earlier steps' outputs, so a
        /// name can appear more than once.
        /// </summary>
        private static bool TryReadTapeValue(Configuration config, string key, out string value)
        {
            value = string.Empty;
            bool found = false;

            foreach (ConfigPair pair in config.Pairs)
            {
                if (pair == null || !string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    continue;

                value = pair.Value ?? string.Empty;
                found = true;
            }

            return found;
        }

        public bool ExecuteTask(string taskCommandString, Configuration config)
        {
            try
            {
                if (config == null)
                {
                    Logging.Error($"{AGENT_RUN_COMMAND} task has no configuration to read {AGENT_ID_PARAM} from.");

                    return false;
                }

                string agentId = string.Empty;
                string prompt = string.Empty;
                string threadId = string.Empty;
                string outputParamKey = string.Empty;
                List<string> tags = new List<string>();

                foreach (ConfigPair pair in config.Pairs)
                {
                    switch (pair.Key)
                    {
                        case AGENT_ID_PARAM:
                            agentId = pair.Value;
                            break;
                        case PROMPT_PARAM:
                            prompt = pair.Value;
                            break;
                        case THREAD_ID_PARAM:
                            threadId = pair.Value;
                            break;
                        case TAGS_PARAM:
                            foreach (string tag in (pair.Value ?? string.Empty).Split(','))
                                if (!string.IsNullOrWhiteSpace(tag))
                                    tags.Add(tag.Trim());
                            break;
                        case OUTPUT_PARAM_KEY:
                            outputParamKey = pair.Value;
                            break;
                        default:
                            break;
                    }
                }

                if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(prompt))
                {
                    Logging.Error($"{AGENT_RUN_COMMAND} needs {AGENT_ID_PARAM} and {PROMPT_PARAM}.");

                    return false;
                }

                // ⚠️ A LOCAL, not a field. The handler instance is shared by every routine this manager runs,
                // so assigning a per-step engine to _engineURL would let two concurrent routines choose each
                // other's engine.
                TryReadTapeValue(config, ENGINE_URL_PARAM, out string engineUrl);

                AgentRunOutcome outcome = RunAgent(agentId, Substitute(prompt, config), threadId, tags, engineUrl);

                if (outcome.Success)
                {
                    Logging.Info($"Agent run on thread [{outcome.ThreadId}] finished. Success: {outcome.Success}. {outcome.Message}");
                }
                else
                {
                    // Logged at Error because the harness logs Error and above in
                    // Release: a failure logged at Info is a failure nobody sees.
                    Logging.Error($"Agent run on thread [{outcome.ThreadId}] failed: {outcome.State} — {outcome.Message}");
                }

                // The reason, on the tape, under a documented key. The routine
                // manager reads it back so a failed run says why in the console
                // instead of only "Task failed".
                SetOutput(config, RUN_MESSAGE_PARAM, string.IsNullOrWhiteSpace(outcome.State)
                    ? outcome.Message ?? string.Empty
                    : $"{outcome.State}{(string.IsNullOrWhiteSpace(outcome.Message) ? string.Empty : $" — {outcome.Message}")}");

                // The thread id is an output whatever else was configured: it is the handle a later run passes
                // back to continue this conversation, so losing it would silently turn every run into a fresh
                // start. ⚠️ Under LAST_THREAD_ID_PARAM, never THREAD_ID_PARAM — see that constant: an output
                // named ThreadId becomes the INPUT of every later step, which is how a whole routine came to run
                // in one agent's session.
                SetOutput(config, LAST_THREAD_ID_PARAM, outcome.ThreadId ?? string.Empty);

                if (!string.IsNullOrWhiteSpace(outputParamKey))
                    SetOutput(config, outputParamKey, outcome.LastMessage ?? string.Empty);

                return outcome.Success;
            }
            catch (Exception exc)
            {
                Logging.Error($"Exception while running an agent task in {nameof(AgentRunHandler)}", exc);

                return false;
            }
        }
        #endregion

        #region Engine
        /// <summary>
        /// The channel a run talks to the engine on.
        ///
        /// ⚠️ TLS only in the net8.0 build: the transport lives in a net8.0 library, and this assembly keeps a
        /// netstandard2.0 target for its other consumers. A box that has no keypair still works — it just
        /// cannot use the keyed port, and says so once at start-up instead of failing every run.
        /// </summary>
        private GrpcChannel BuildChannel(string url)
        {
#if NET8_0_OR_GREATER
            if (_engineTLSPort > 0)
            {
                if (ES.Harness.Transport.HarnessTls.CanServe("esroutine"))
                {
                    string host = Uri.TryCreate(url, UriKind.Absolute, out Uri uri) ? uri.Host : "127.0.0.1";

                    return ES.Harness.Transport.HarnessTls.ClientChannel(
                        $"{host}:{_engineTLSPort}", "esroutine", "engine");
                }

                Logging.Warn($"{nameof(AgentRunHandler)}: EngineTLSPort is {_engineTLSPort} but this box has no "
                             + "esroutine keypair — falling back to plaintext for this run.");
            }
#endif

            return GrpcChannel.ForAddress(url);
        }


        private AgentRunOutcome RunAgent(string agentId, string prompt, string threadId, List<string> tags,
                                         string engineUrl = null)
        {
            AgentRunOutcome outcome = new AgentRunOutcome();

            try
            {
                string target = string.IsNullOrWhiteSpace(engineUrl) ? _engineURL : engineUrl.Trim();

                using (GrpcChannel channel = BuildChannel(target))
                {
                    esengine.esengineClient client = new esengine.esengineClient(channel);

                    StartAgentRequest request = new StartAgentRequest()
                    {
                        Clientid = new ClientId() { Id = $"AgentRunHandler_{Guid.NewGuid().ToString()}" },
                        Agentid = agentId,
                        Prompt = new Prompt() { Id = Guid.NewGuid().ToString(), Tag = "user", Text = prompt },
                        Timestamp = new TimeStamp() { Unixtime = (ulong)DateTime.UtcNow.Ticks }
                    };

                    if (!string.IsNullOrWhiteSpace(threadId))
                        request.Threadid = threadId.Trim();

                    // Tags only apply to a NEW thread; the engine ignores them when
                    // continuing, and the caller's grouping is already on the thread.
                    foreach (string tag in tags)
                        request.Tags.Add(tag);

                    // No deadline beyond this ceiling: StartAgent stays open for the whole
                    // run, and the engine enforces its own run deadline. The token
                    // is here only so a wedged call cannot hold the task slot forever.
                    //
                    // ⚠️ Cancelling this stream does NOT stop the engine's run — it orphans it. The
                    // agent keeps working with nobody listening, and this step reports the in-flight
                    // tool call as cancelled. Raising this ceiling is the point; cancelling is not a
                    // way to stop an agent.
                    using (var timeout = new System.Threading.CancellationTokenSource(
                               TimeSpan.FromMinutes(_runTimeoutMinutes)))
                    using (var serverStream = client.StartAgent(request, cancellationToken: timeout.Token))
                    {
                        outcome.Success = true;

                        bool sawStatus = false;

                        while (serverStream.ResponseStream.MoveNext(timeout.Token).GetAwaiter().GetResult())
                        {
                            OperationStatusUpdate update = serverStream.ResponseStream.Current;

                            if (update.Progress != null)
                            {
                                if (update.Progress.Info != null && !string.IsNullOrWhiteSpace(update.Progress.Info.Operationid))
                                    outcome.ThreadId = update.Progress.Info.Operationid;

                                if (!string.IsNullOrWhiteSpace(update.Progress.Agentmsg))
                                    outcome.LastMessage = update.Progress.Agentmsg;

                                if (!string.IsNullOrWhiteSpace(update.Progress.State))
                                    outcome.State = update.Progress.State;
                            }

                            if (update.Status != null)
                            {
                                // Only the LAST status is this run's outcome. The engine
                                // streams one update per event and some of them carry
                                // success=false for something that did not end the run —
                                // a failed tool call, which the loop treats as an
                                // observation and carries on from. Reading those as the
                                // outcome failed runs that then went on to succeed.
                                sawStatus = true;

                                outcome.Success = update.Status.Success;
                                outcome.Message = string.Join("; ", update.Status.Messages);
                            }
                        }

                        if (!sawStatus)
                        {
                            outcome.Success = false;
                            outcome.Message = "The engine closed the stream without reporting a status";
                        }
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to run agent [{agentId}] on thread [{threadId}]", exc);

                outcome.Success = false;
                outcome.Message = exc.Message;
            }

            return outcome;
        }
        #endregion

        #region Helpers
        /// <summary>
        /// Set an output pair, replacing it when the key is already there — the
        /// task's configuration is re-used between runs, so appending blindly would
        /// grow it forever and leave the reader guessing which value is current.
        /// </summary>
        private static void SetOutput(Configuration config, string key, string value)
        {
            if (config == null || string.IsNullOrWhiteSpace(key))
                return;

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

        private bool LoadConfig()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                if (fs == null)
                {
                    Logging.Error($"Failed to get file system instance in {nameof(AgentRunHandler)}");

                    return false;
                }

                string fullPath = Path.Combine(fs.LocalAppData, CONFIG_FILE_NAME);

                if (!File.Exists(fullPath))
                    return false;

                Configuration config = Configuration.Parser.ParseJson(File.ReadAllText(fullPath));

                foreach (ConfigPair pair in config.Pairs)
                {
                    if (string.Equals(pair.Key, "EngineURL", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(pair.Value))
                    {
                        _engineURL = pair.Value.Trim();
                    }
                    else if (string.Equals(pair.Key, "EngineTLSPort", StringComparison.OrdinalIgnoreCase)
                             && int.TryParse((pair.Value ?? string.Empty).Trim(), out int tlsPort)
                             && tlsPort > 0 && tlsPort <= 65535)
                    {
                        _engineTLSPort = tlsPort;

                        Logging.Info($"{nameof(AgentRunHandler)}: engine calls will use TLS on port {tlsPort}");
                    }
                    else if (string.Equals(pair.Key, "RunTimeoutMinutes", StringComparison.OrdinalIgnoreCase)
                             && int.TryParse((pair.Value ?? string.Empty).Trim(), out int minutes)
                             && minutes >= MIN_RUN_TIMEOUT_MINUTES)
                    {
                        _runTimeoutMinutes = minutes;

                        Logging.Info($"{nameof(AgentRunHandler)}: a run may take {minutes} minute(s)");
                    }
                }

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Exception while loading config for {nameof(AgentRunHandler)}", exc);

                return false;
            }
        }
        #endregion
    }

    /// <summary>
    /// What one agent run produced. ThreadId is the handle to continue it.
    /// </summary>
    internal class AgentRunOutcome
    {
        public bool Success { get; set; }

        /// <summary>The engine's own word for how the run ended, e.g. "Harness operation complete".</summary>
        public string State { get; set; }

        public string ThreadId { get; set; }

        public string LastMessage { get; set; }

        public string Message { get; set; }
    }
}