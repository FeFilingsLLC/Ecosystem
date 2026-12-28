using ES.LLM.Client;
using ES.Proto.Agents;
using ES.Proto.Chat;
using ES.Proto.Engine;
using ES.Proto.LLM;
using ES.Proto.Skills;
using Fe.Core;
using Fe.LLM.Shared.Interfaces;
using Fe.Proto.Config;
using Grpc.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Fe.Core.Registry;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ES.Engine.Service
{
    public enum AgentWorkerThreadState
    {
        // State one
        NotStarted,

        // State two
        Running,

        // State three
        Cancelled,
        Success,
        Failed
    }

    /// <summary>One entry on an agent's ordered LLM chain, already resolved against this engine's catalog.</summary>
    internal sealed class ProxyCandidate
    {
        public ProxyCandidate(ILLMProxyClient proxy, string connectionId, string label)
        {
            Proxy = proxy;
            ConnectionId = connectionId;
            Label = label;
        }

        public ILLMProxyClient Proxy { get; }
        public string ConnectionId { get; }
        public string Label { get; }
    }

    internal class AgentWorkerThread : PropertyChangeBase
    {
        #region Constants
        /// <summary>
        /// ⚠️ The step ceiling is PER AGENT now — see <see cref="AgentLimits.Steps"/>, which returns this
        /// agent's own value or the engine default. One number for the whole roster guarantees the agent with the
        /// most to do is the one that stops.
        /// </summary>
        private const int MAX_STEPS = AgentLimits.DEFAULT_STEPS;

        /// <summary>
        /// ⚠️ The consecutive-failure ceiling is PER AGENT now — see <see cref="AgentLimits.ConsecutiveFailures"/>,
        /// which returns this agent's own value or this default. A build loop FAILS ON PURPOSE: an agent iterating
        /// on compile errors produces a run of non-zero exits that is the information it is working ON, so one
        /// number for the whole roster ends exactly the loop the guard is least needed for.
        ///
        /// One bad call must not end a run: the model gets the failure back as an observation and may find another
        /// way, which is the difference between adapting and aborting.
        /// </summary>
        private const int MAX_CONSECUTIVE_FAILURES = AgentLimits.DEFAULT_CONSECUTIVE_FAILURES;

        /// <summary>
        /// How many turns with NO content and no tool call in a row before the run gives up.
        ///
        /// Three, because one is a model hiccup and three is a pattern. Each retry costs a step, so a
        /// larger number would spend the run's budget re-asking a model that has nothing to say.
        /// </summary>
        private const int MAX_EMPTY_TURNS = 3;

        /// <summary>
        /// How many turns in a row may be IDENTICAL — the same tool call (or the same words) AND the same
        /// result — before the run is stopped as making no progress. See <see cref="AgentProgress"/> for
        /// the rule and the live run that needed it. Three, matching <see cref="MAX_EMPTY_TURNS"/>: one is
        /// a hiccup, three is a pattern.
        /// </summary>
        private const int MAX_REPEATED_TURNS = AgentProgress.DEFAULT_REPEATED_TURNS;

        /// <summary>
        /// Said once, in the conversation, after a turn that called no tool. Re-sending an identical history
        /// is what makes a model rephrase forever; one message makes the next turn decisive, and it names the
        /// tool that actually ends a run so a model that simply forgot has its chance to use it.
        /// </summary>
        private const string SPOKEN_NUDGE =
            "Harness: that turn called no tool. If the work is finished, call the finish tool now with the "
            + "result. If it is not finished, carry on with a tool call — an answer with no tool call does not "
            + "end the run.";

        /// <summary>
        /// Wall-clock ceiling on one run. A step count alone is not a budget —
        /// with a host model at ~20 tokens/s a run of 40 steps can outlast any
        /// patience the caller has. Overridable with RUNDEADLINESECONDS.
        /// </summary>
        private const int DEFAULT_RUN_DEADLINE_SECONDS = 900;

        /// <summary>
        /// Absolute ceiling on one run, over the top of the deadline above. Overridable with
        /// RUNWALLCAPSECONDS.
        ///
        /// ⚠️ It is a SEPARATE ceiling on purpose. The deadline is exempted while the run waits (see the
        /// credit in the loop), so a run that waits would never hit it; this one is not exempt, and is
        /// what bounds a run that spends its life waiting.
        /// </summary>
        private const int DEFAULT_RUN_WALL_CAP_SECONDS = 3600;

        /// <summary>
        /// Tool bindings under this host are executed by the engine itself rather
        /// than forwarded to an MCP server through the LLM proxy. Skills need this:
        /// they are engine-local, so there is no MCP server to call.
        /// </summary>
        public const string LOCAL_TOOL_HOST = "engine-local";

        public const string LOAD_SKILL_TOOL = "load_skill";
        public const string RUN_SKILL_SCRIPT_TOOL = "run_skill_script";
        /// <summary>
        /// Terminal execution. A TOOL, not a skill script, because a build outlives the
        /// script ceiling and the rules have to live where the model cannot step around
        /// them. See EngineTerminal for the policy and why it is only a seatbelt.
        /// </summary>
        public const string RUN_COMMAND_TOOL = "run_command";

        /// <summary>
        /// Estate host execution — an agent reaching another box on the home network by NAME.
        /// A separate tool from run_command on purpose: granting a shell on the estate is the
        /// owner's decision, and widening run_command with a host parameter would have handed the
        /// whole LAN to every agent already holding it. See EngineEstate for the policy.
        /// </summary>
        public const string RUN_ON_HOST_TOOL = "run_on_host";

        /// <summary>
        /// A structural edit to ONE file on an estate host — replace this exact text with that.
        ///
        /// Its own tool rather than a mode of run_on_host, because "change one line of a config" and
        /// "run anything you like on that box" are different amounts of power, and an agent that
        /// needs the first should not have to be given the second.
        /// </summary>
        public const string PATCH_ON_HOST_TOOL = "patch_on_host";

        /// <summary>
        /// Handing a job to another agent on this engine, and the thread handle to collect it later.
        ///
        /// A tool rather than a script or a habit, because a dispatch spends money, occupies a run
        /// slot, and starts an agent with powers of its own — all the owner's decisions, so all a
        /// grant. Held by the CTO alone, and never handed out by the empty-tool-list default.
        /// See EngineDispatch for the refusals and why an agent that holds this is never dispatched.
        /// ⚠️ It does NOT wait for the child — collecting the run is <see cref="WAIT_TOOL"/>'s job.
        /// </summary>
        public const string DISPATCH_AGENT_TOOL = "dispatch_agent";

        /// <summary>
        /// Let the clock pass, or wait for a dispatched run to finish, and come back with its report.
        ///
        /// A tool of its own rather than a mode of dispatch, so that "wait for a run I started" is
        /// separate from "start another agent" — and because waiting is what the model chooses to do
        /// AFTER a dispatch, in its own turn. A spawned run with no way to collect it is a run the
        /// caller cannot read, so this ships with dispatch and not after it.
        /// </summary>
        public const string WAIT_TOOL = "wait";

        /// <summary>Image generation is a separate, explicitly granted acting tool.</summary>
        public const string GENERATE_IMAGE_TOOL = EngineImageGeneration.TOOL_NAME;

        /// <summary>
        /// Writing the agent's OWN memory file.
        ///
        /// ⚠️ A TOOL, not a skill, because it is an ACT: it changes what every future run of this agent
        /// believes, and the rules around it (whose file, how big, when it takes effect) have to live where
        /// the model cannot step around them.
        ///
        /// ⚠️ It writes the CALLER's OWN memory only — the id is the run's agent (<c>_agent.Id</c>), never a
        /// model-supplied argument. A tool that took an agent id would be a way for a model to rewrite
        /// another agent's memory, which is a different grant entirely, and one it would be asked to supply
        /// correctly on every call.
        ///
        /// ⚠️ Wholesale replacement, not an append: the text handed in IS the whole file. An append is a
        /// different tool with a different failure (it cannot correct what it already wrote), and a memory
        /// the agent cannot rewrite is a memory that only ever grows.
        ///
        /// ⚠️ AND THE TIMING IS NOT CHANGED BY IT. Memory sits at the BEGINNING of the chat history, and
        /// inference boxes continue a conversation on a longest-common-prefix match against their prompt
        /// cache: changing the beginning of the history costs a full re-prefill of everything after it. A
        /// tool that reloaded memory mid-run would therefore be paying a whole re-prefill on every call to
        /// keep the current run in step with a file the run will not read again anyway. So a write takes
        /// effect at the START of a FUTURE run and this thread keeps the memory it began with — which the
        /// tool says out loud rather than leaving the model to discover.
        /// </summary>
        public const string WRITE_MEMORY_TOOL = EngineMemory.TOOL_NAME;

        /// <summary>
        /// How long one skill script may run before it is killed. Overridable with
        /// the SKILLSCRIPTTIMEOUTSECONDS config value.
        /// </summary>
        private const int DEFAULT_SCRIPT_TIMEOUT_SECONDS = 60;

        const string COMMAND_PARAM = "command";
        const string CWD_PARAM = "cwd";
        const string INPUT_PARAM = "input";

        /// <summary>Longest script output handed back to the model.</summary>
        private const int MAX_SCRIPT_OUTPUT = 20000;
        #endregion

        #region Members
        OperationInfo _info;
        Agent _agent;
        CancellationTokenSource _cts = new CancellationTokenSource();
        Task _work;
        AgentWorkerThreadState _state = AgentWorkerThreadState.NotStarted;
        List<LLMProxyConnection> _connections = new List<LLMProxyConnection>();



        /// <summary>
        /// Where the history stood when the summariser last failed, so a run does not spend a model call per
        /// step rediscovering the same failure. 0 means it has not failed.
        /// </summary>
        private long _summariserFailedAt;

        /// <summary>Whether the wait-after-failure has already been explained to the log. Once is enough.</summary>
        private bool _summariserFailureReported;

        /// <summary>
        /// The prompt size the model itself reported, or 0 before it has said.
        ///
        /// ⚠️ This is what the compaction decision is made against whenever it is set, because it is the
        /// only honest measure: the estimate works in characters ÷ 4 and under-counts tool results, code and
        /// JSON by two to three times. A step the provider was billing at 164,977 tokens was being estimated
        /// at about 50,000, so compaction fired far too late and every step prefilled a 165k context.
        /// Cleared after a compaction, because it then describes a history that no longer exists.
        /// </summary>
        private long _lastPromptTokens;

        /// <summary>How much of that prompt the server served from a cached prefix, on the same step.</summary>
        private long _lastCachedTokens;
        IServerStreamWriter<OperationStatusUpdate> _progressReporter;
        Action<AgentWorkerThread> _onCompleted;

        /// <summary>
        /// Receives every progress event as (state, context, message, success),
        /// so the run is recorded as a session whether or not a client is
        /// watching it. Null when sessions are not being recorded.
        /// </summary>
        Action<string, string, string, bool, int, EventKind, string, int, int> _sessionRecorder;

        /// <summary>
        /// The last assistant message produced by the run — the answer the caller
        /// actually wants, reported with the completion update.
        /// </summary>
        string _finalMessage = string.Empty;

        /// <summary>
        /// Set when the progress stream fails, so we stop trying to report.
        /// </summary>
        bool _streamClosed = false;

        /// <summary>
        /// Every skill the engine carries, so the model can be told what is
        /// available without paying for the bodies of all of them.
        /// </summary>
        List<SkillSummary> _skillLibrary = new List<SkillSummary>();

        /// <summary>
        /// The skills this agent always carries. Read once at the start of the run
        /// and put in front of the model.
        /// </summary>
        List<Skill> _pinnedSkills = new List<Skill>();

        /// <summary>Which skills the model has already asked to load.</summary>
        HashSet<string> _loadedSkills = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The stored conversation of a thread being continued, or null for a
        /// fresh thread. This is what makes a second prompt to the same thread
        /// resume rather than start over.
        /// </summary>
        ChatHistory _resumeHistory;

        /// <summary>
        /// Receives the run's message list when it ends, so the thread can be
        /// continued later. Called on every exit path, including failures.
        /// </summary>
        Action<ChatHistory> _conversationRecorder;

        /// <summary>The live conversation, kept so the exit path can store it.</summary>
        ChatHistory _conversation;

        /// <summary>
        /// Model turns this THREAD had already spent before this run — non-zero only when the run is continuing a
        /// stored conversation. Counted with this run's own steps, it is what makes the total-step ceiling
        /// cumulative across continuations instead of restarting at zero every time.
        /// </summary>
        int _priorTurns;

        /// <summary>
        /// The step currently in flight, 1-based; 0 for anything thread-level. Every event the run records carries
        /// it, so the console can group a step's tool calls, their results and the notes about them into one tree
        /// instead of a flat stream. ⚠️ Set to 0 once the loop is over, so the run's ending reads as a fact about
        /// the run rather than as a note hanging off the last tool call.
        /// </summary>
        int _currentStep;

        /// <summary>
        /// The fingerprint of the last turn, and how many turns in a row have matched it. Together these
        /// are the no-progress guard's state, kept the way <c>consecutiveFailures</c> is: the RULE lives
        /// as a pure function in <see cref="AgentProgress"/>, and the counting lives with the loop that
        /// owns it.
        /// </summary>
        string _lastTurnSignature;
        int _repeatedTurns;

        /// <summary>
        /// The recent turn fingerprints and what each turn WAS (a tool name, or "reply"), kept so a CYCLE can be
        /// seen: the single-turn rule beside them cannot see an alternation. Capped at
        /// <see cref="AgentProgress.CYCLE_HISTORY"/> turns, which is all the widest cycle needs.
        /// </summary>
        readonly List<string> _recentSignatures = new List<string>();
        readonly List<string> _recentLabels = new List<string>();

        /// <summary>The cycle width the run has fallen into, or 0. Set by <see cref="NoteTurn"/>.</summary>
        int _repeatedCycle;
        #endregion

        #region Properties
        public AgentWorkerThreadState State
        {
            get => _state;
            set => SetProperty(ref _state, value);
        }
        public Agent Agent => _agent;
        public OperationInfo Info => _info;

        /// <summary>
        /// Final assistant message for the run. Empty until the run completes.
        /// </summary>
        public string FinalMessage => _finalMessage;

        /// <summary>
        /// Which ceiling ended the run, if one did. <see cref="RunCap.None"/> for a run that finished, was
        /// stopped, or failed on something other than a ceiling. The session is then recorded as <c>Capped</c>
        /// and says WHICH limit — so a ceiling doing its job does not read like a fault.
        /// </summary>
        public RunCap Cap { get; private set; } = RunCap.None;

        /// <summary>
        /// The background work, so a caller can wait for it.
        /// </summary>
        public Task Work => _work;
        #endregion

        #region Constructor
        public AgentWorkerThread(Agent agent, OperationInfo info, IServerStreamWriter<OperationStatusUpdate> progressReporter,
                                 Action<AgentWorkerThread> onCompleted = null,
                                 Action<string, string, string, bool, int, EventKind, string, int, int> sessionRecorder = null,
                                 ChatHistory resumeHistory = null,
                                 Action<ChatHistory> conversationRecorder = null)
        {
            _agent = agent;
            _info = info;
            _progressReporter = progressReporter;
            _onCompleted = onCompleted;
            _sessionRecorder = sessionRecorder;
            _resumeHistory = resumeHistory;

            // What this THREAD already spent, counted from the stored conversation itself (see AgentLimits.TurnsIn
            // for why it is not the session's own turn counter). Zero for a fresh thread.
            _priorTurns = AgentLimits.TurnsIn(resumeHistory);
            _conversationRecorder = conversationRecorder;

            if (agent != null)
                foreach (LLMProxyConnection conn in agent.LlmProxy)
                    _connections.Add(conn);
        }
        #endregion

        #region Methods
        /// <summary>
        /// Start the agent loop. Returns false if it has already been started.
        /// </summary>
        public bool Start()
        {
            if (State != AgentWorkerThreadState.NotStarted)
                return false;

            State = AgentWorkerThreadState.Running;

            _work = Task.Run(() => RunAsync(_cts.Token));

            return true;
        }

        /// <summary>
        /// Request cancellation. The loop stops at its next checkpoint.
        /// </summary>
        public bool Stop()
        {
            if (State != AgentWorkerThreadState.Running)
                return false;

            try
            {
                _cts.Cancel();
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to signal cancellation for operation [{_info?.Operationid}]", exc);
            }

            return true;
        }

        /// <summary>
        /// Fold one turn into the no-progress counter, and say whether the run has now repeated itself to
        /// the ceiling. Called on every real turn that is not the terminal kind: a tool call that RAN
        /// (<c>wait</c> excepted — polling is what waiting is), or a spoken reply. The model's own turn and
        /// the observation it drew are one fingerprint (see <see cref="AgentProgress.Signature"/>), so a build
        /// loop re-running the same command against a changed file does not count as a repeat.
        /// </summary>
        private bool NoteTurn(string signature, string label)
        {
            _repeatedTurns = AgentProgress.Advance(_repeatedTurns, _lastTurnSignature, signature);
            _lastTurnSignature = signature;

            _recentSignatures.Add(signature);
            _recentLabels.Add(label ?? string.Empty);

            while (_recentSignatures.Count > AgentProgress.CYCLE_HISTORY)
            {
                _recentSignatures.RemoveAt(0);
                _recentLabels.RemoveAt(0);
            }

            // ⚠️ Beside the run-length rule, not instead of it: three IDENTICAL turns in a row is reported its
            // own way, and a BLOCK of turns coming round again is caught here. A,B,A,B never has three in a row,
            // so the rule above is blind to it however long it goes on.
            _repeatedCycle = AgentProgress.RepeatedCycle(_recentSignatures);

            return _repeatedTurns >= MAX_REPEATED_TURNS;
        }

        /// <summary>
        /// Why the run stopped for making no progress: the single-turn sentence when ONE turn came round three
        /// times, the cycle sentence when a BLOCK of them did. One place, so the two can never disagree about
        /// what happened.
        /// </summary>
        private string RepeatStopReason(string toolName)
        {
            if (_repeatedCycle > 0)
            {
                int from = Math.Max(0, _recentLabels.Count - _repeatedCycle);
                string labels = string.Join(", ", _recentLabels.GetRange(from, _recentLabels.Count - from));

                return AgentProgress.CycleStopReason(_repeatedCycle, labels);
            }

            return AgentProgress.StopReason(_repeatedTurns, toolName);
        }
        #endregion

        #region Harness
        /// <summary>
        /// The agent loop.
        ///
        ///   plan  -> one Chat call asking for a numbered list of steps
        ///   execute (per step) -> Chat calls until the model reports success,
        ///                         executing any tool call it emits on the way
        /// </summary>
        private async Task RunAsync(CancellationToken token)
        {
            try
            {
                await ReportAsync("Starting agent worker thread", string.Empty, string.Empty, true).ConfigureAwait(false);

                if (_connections.Count == 0)
                {
                    await ReportAsync("No LLM proxy connection configured for this agent", string.Empty, string.Empty, false).ConfigureAwait(false);
                    State = AgentWorkerThreadState.Failed;

                    return;
                }

                // The agent selects a proxy service by id; the address and model
                // come from this engine's own list. That is what keeps one place
                // authoritative for what this engine may call, and lets a proxy
                // move without editing every agent that uses it.
                // The agent may name SEVERAL proxies, in preference order. Build the whole chain up front:
                // one that this engine does not have is skipped with a line in the journal rather than
                // failing the run, because the next entry may be perfectly good.
                List<ProxyCandidate> candidates = new List<ProxyCandidate>();

                foreach (LLMProxyConnection configured in _connections)
                {
                    LLMConnection entry = ProxyClients.Resolve(configured);

                    if (entry == null)
                    {
                        await ReportAsync($"Skipping LLM proxy [{configured.Id}]: this engine does not have it.",
                                          string.Empty, string.Empty, true).ConfigureAwait(false);

                        continue;
                    }

                    ILLMProxyClient built = ProxyClients.ForResolved(entry, configured.Tag);

                    if (built == null)
                        continue;

                    // ⚠️ The label names what the AGENT selected, not what this catalogue row says. The row's
                    // `model` is a leftover the proxy ignores (it routes by the connection id), so reading it
                    // here described a field nobody maintains — and after the page stopped asking for it, an
                    // empty one. The agent's own entry is written from the PROXY's model list when a model is
                    // ticked, which is the model the run will use until that connection is re-pointed.
                    string label = !string.IsNullOrWhiteSpace(configured.Model)
                        ? configured.Model
                        : (string.IsNullOrWhiteSpace(configured.Proxyconnectionid) ? entry.Id : configured.Proxyconnectionid);

                    candidates.Add(new ProxyCandidate(built, configured.Proxyconnectionid,
                                                      $"{configured.Tag}/{label}".Trim('/')));
                }

                // Fallback is on unless esengine.cfg says otherwise: a run that cannot answer is worth more
                // than a run that answers from a provider nobody chose — so this is a switch, not a default.
                // ⚠️ Read from the engine's OWN config, not the box registry, so the Engine page can change it.
                string fallbackSetting = ESEngineImpl.ConfigurationValue(ESEngineImpl.AGENT_LLM_FALLBACK, "on");

                bool fallbackEnabled = !(fallbackSetting.Trim().Equals("off", StringComparison.OrdinalIgnoreCase)
                                         || fallbackSetting.Trim() == "0"
                                         || fallbackSetting.Trim().Equals("false", StringComparison.OrdinalIgnoreCase));

                if (!fallbackEnabled && candidates.Count > 1)
                {
                    candidates = candidates.GetRange(0, 1);

                    await ReportAsync($"LLM fallback is OFF ({ESEngineImpl.AGENT_LLM_FALLBACK}); this run will use "
                                      + $"[{candidates[0].Label}] only.",
                                      string.Empty, string.Empty, true).ConfigureAwait(false);
                }

                LLMConnection resolved = ProxyClients.Resolve(_connections[0]);

                // ⚠️ The url comes from the engine's OWN catalog, never from the agent's stored selection: the selection has
                // no url — moving a proxy is one edit rather than one per agent — so a client built from it raw
                // addresses "http://" and dies. One builder, shared with the tool-list path: ProxyClients.
                ILLMProxyClient proxy = ProxyClients.ForResolved(resolved, _connections[0].Tag);

                if (candidates.Count == 0)
                {
                    await ReportAsync(
                        $"None of this agent's LLM proxies are available on this engine ("
                        + string.Join(", ", _connections.Select(c => c.Id))
                        + "). Add one on the Proxy Servers page, or select one this engine has.",
                        string.Empty, string.Empty, false).ConfigureAwait(false);
                    State = AgentWorkerThreadState.Failed;

                    return;
                }

                int activeCandidate = 0;
                proxy = candidates[0].Proxy;

                // The tools the agent may call, keyed by the tool's OWN name.
                // (The previous implementation keyed this dictionary by the MCP
                //  *server* name while looking it up by *tool* name, so every tool
                //  call missed unless the two happened to match.)
                Dictionary<string, ToolBinding> tools = LoadTools(proxy);

                // Skills. The agent's pinned skills are read now and put in front of
                // the model; every other skill on the engine stays available by name
                // and is loaded on request, so a big library costs nothing per run.
                LoadSkills();

                tools = WithBuiltInTools(tools);

                // Last, so it governs both an MCP tool and one of ours.
                tools = PermittedTools(tools);

                // The native tool definitions — this agent's whole permitted set, plus the terminator — built
                // once for the run so the wire, the prompt and the dispatch agree on the same list. Tools are
                // the only way a run calls anything now, so there is no switch to consult: the text-JSON
                // convention was retired once the estate's every selectable model had been proven to answer a
                // `tools` array through this very proxy (plans/START_HERE_engine_native_tools_plan.md).
                List<ToolDefinition> nativeDefinitions = new List<ToolDefinition>();

                foreach (KeyValuePair<string, ToolBinding> permitted in tools)
                    nativeDefinitions.Add(EngineToolDefinition.For(permitted.Value.Tool));

                nativeDefinitions.Add(EngineTerminator.FinishTool());

                if (_pinnedSkills.Count > 0 || _skillLibrary.Count > 0)
                {
                    await ReportAsync(
                        $"Skills: {_pinnedSkills.Count} granted to this agent"
                        + (_skillLibrary.Count > _pinnedSkills.Count
                            ? $"; {_skillLibrary.Count - _pinnedSkills.Count} more on this engine but NOT granted"
                            : string.Empty)
                        + ". A skill that is not granted cannot be loaded or run.",
                        string.Empty,
                        string.Empty,
                        true).ConfigureAwait(false);
                }

                // Which model to use on that proxy. This comes from the AGENT's
                // selection, because it is a per-agent choice, and it is what
                // decides the model: the proxy asks the selected connection's own
                // model and ignores any model named by the caller.
                //
                // It used to be the proxy's FIRST connection, whatever the agent
                // had chosen — so a second model on the proxy was unreachable from
                // any agent, and the selection did nothing.
                string connectionId = candidates[activeCandidate].ConnectionId;

                if (string.IsNullOrEmpty(connectionId))
                {
                    await ReportAsync(
                        $"LLM proxy service [{resolved.Id}] is selected for this agent, but no model on it is. "
                        + "Tick a model for it on the Engine page.",
                        string.Empty, string.Empty, false).ConfigureAwait(false);
                    State = AgentWorkerThreadState.Failed;

                    return;
                }

                IList<string> llmConnIds = proxy.GetLLMConnectionList();

                if (llmConnIds == null || llmConnIds.Count == 0)
                {
                    // Name the fix, not just the symptom. An empty connection list is not a
                    // busy or unreachable proxy -- the agent cannot call any model at all
                    // until one is registered, and the console page that does it is not
                    // where anyone thinks to look when the complaint is "no response".
                    await ReportAsync("No LLM connections available on the LLM proxy. "
                                      + "The proxy has no upstream endpoint registered, so no agent can call a model. "
                                      + "Add one on the LLM Proxy page, then run this again.",
                                      string.Empty, string.Empty, false).ConfigureAwait(false);
                    State = AgentWorkerThreadState.Failed;

                    return;
                }

                // The proxy is the one that has to have it. Checked here rather than
                // assumed, so a connection that was removed reports itself instead of
                // failing opaquely part-way through the first turn.
                if (!llmConnIds.Any(id => string.Equals(id, connectionId, StringComparison.OrdinalIgnoreCase)))
                {
                    await ReportAsync(
                        $"The LLM proxy has no connection [{connectionId}], which LLM proxy service [{resolved.Id}] selects. "
                        + "It may have been removed there; pick another on the Proxy Servers page.",
                        string.Empty, string.Empty, false).ConfigureAwait(false);
                    State = AgentWorkerThreadState.Failed;

                    return;
                }

                token.ThrowIfCancellationRequested();

                // ---- Thread -------------------------------------------------
                // The conversation IS the agent's state. A fresh thread starts
                // from the agent prompt and its pinned skills; a continued one
                // keeps every earlier turn, tool results included, so the model
                // resumes knowing what it already did and what came back.
                ChatHistory history = BuildHistory();

                if (_resumeHistory != null && _resumeHistory.Messages.Count > 0)
                {
                    // Take the stored turns but not the stored system messages:
                    // the agent prompt and pinned skills are rebuilt above, so an
                    // edited prompt takes effect on the next turn of a live thread.
                    int carried = 0;

                    foreach (ChatMessage message in _resumeHistory.Messages)
                    {
                        if (string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase))
                            continue;

                        history.Messages.Add(message);
                        carried++;
                    }

                    if (carried > 0)
                        await ReportAsync($"Continuing this thread with {carried} earlier message(s) in hand",
                                          string.Empty, string.Empty, true).ConfigureAwait(false);
                }

                // The owner's files ride the ask as REFERENCES. Their bytes are resolved immediately before
                // each call and cleared immediately after, so the session keeps the reference and never the
                // megabytes — see EngineAttachments, and plans/START_HERE_engine_multimodal_plan.md.
                ChatMessage ask = new ChatMessage()
                {
                    Role = "user",
                    Content = _info.Originalprompt == null ? string.Empty : (_info.Originalprompt.Text ?? string.Empty)
                };

                if (_info.Originalprompt != null && _info.Originalprompt.Parts.Count > 0)
                    ask.Parts.AddRange(_info.Originalprompt.Parts);

                // ⚠️ A RETRY sends no prompt at all: it asks the model to carry on from the history it
                // already has. Appending an empty user turn would be a new thing to answer — and the
                // engine's own shape repair would strip it anyway, leaving the model a conversation that
                // ends on the assistant turn which failed. So: no prompt, no message.
                if (!string.IsNullOrWhiteSpace(ask.Content) || ask.Parts.Count > 0)
                    history.Messages.Add(ask);

                _conversation = history;

                // ---- Context window ------------------------------------------
                // ⚠️ The window comes from the PROXY's record of the model, because the proxy is what asks the
                // model's own API for it (the connection the agent selected knows which model it is). The
                // engine's own entry for that model is the fallback for endpoints that will not say, and the
                // engine-wide default sits behind that — so a connection nobody has ever measured still gets a
                // sane number instead of zero, which would switch summarising off without a word.
                int contextWindow = EngineContext.WindowFor(
                    WindowFromProxy(proxy, connectionId, resolved.Contextwindow),
                    ESEngineImpl.ContextWindowSetting());
                int summariseUpper = ESEngineImpl.SummariseUpperSetting();
                int summariseTarget = ESEngineImpl.SummariseTargetSetting();

                // ---- Loop ---------------------------------------------------
                // One loop, not a plan-then-execute pipeline. The model decides
                // its next move after seeing what the last one produced, which is
                // what lets it react to a tool result it could not have predicted.
                // The plan survives as the model's own first reply: it is reported
                // as an approach and left in the history as a statement of intent,
                // not a schedule the run is then stuck with.
                DateTime deadline = DateTime.UtcNow.AddSeconds(RunDeadlineSeconds());

                // A second, absolute ceiling. Waiting is credited back onto the deadline above, so
                // without this a run that keeps waiting would never end — the owner's rule is that
                // waiting is free, not that a run may run forever.
                DateTime hardDeadline = DateTime.UtcNow.AddSeconds(RunWallCapSeconds());

                // ⚠️ Which clock ended a run, so the stop reason can name it. The deadline is exempt while the run
                // waits and is extended at each continuation chunk, so a run can end on either — and "ran out of
                // time" on its own sends a person looking for a fault in an agent that was working correctly.
                bool cappedByWall = false;

                int step = 0;
                int consecutiveFailures = 0;

                // What the whole run cost and how much of it was served from cache, accumulated per
                // step and reported once at the end (see "Prompt cache" below).
                long runPromptTokens = 0;
                long runCachedTokens = 0;

                // The failure text of each call in the current run, so the stop can say WHICH KIND of failure
                // loop it was (a build failing on purpose vs a call the engine refused). Cleared with the counter.
                List<string> consecutiveFailureOutputs = new List<string>();

                int emptyTurns = 0;

                // Turns in a row that said something and called no tool. Reset by any tool call: a model that
                // answers, calls a tool, answers again is working, and only a run of bare answers is the end.
                int spokenTurns = 0;

                bool approachReported = false;
                bool finished = false;
                string stopReason = null;

                // This agent's own ceiling, resolved once for the whole run: the loop, the stop reason and the
                // turn prompt all have to agree on the number, and a value that changed mid-run would make the
                // agent's own history contradictory.
                //
                // ⚠️ This is the RUN limit — the size of one chunk, not the whole budget. A run that reaches it
                // without finishing may carry on IN THE SAME THREAD (the boundary block at the foot of the loop
                // decides), bounded by the agent's total-step ceiling so a stuck run cannot go all night
                // unattended. Steps stay counted cumulatively across those continuations.
                int maxSteps = AgentLimits.Steps(_agent);
                int chunkEnd = maxSteps;

                // This agent's own consecutive-failure ceiling, resolved once for the whole run beside the step
                // ceiling above: the guard and the stop reason have to agree on the number. Per agent for the
                // same reason the step ceilings are — a build loop fails on purpose, so a roster-wide number
                // ends exactly the loop the guard is least needed for.
                int maxConsecutiveFailures = AgentLimits.ConsecutiveFailures(_agent);

                while (true)
                {
                    token.ThrowIfCancellationRequested();

                    // ---- Chunk boundary ------------------------------------------
                    // The run limit for this agent is reached and the work is not finished. Decide ONCE, in a
                    // pure function (AgentLimits.ShouldContinue), whether to carry on in the same thread — and
                    // either way say which ceiling is in play, so a run that stops sends a person to the right
                    // place instead of looking like a fault in an agent that was working correctly.
                    //
                    // ⚠️ This check belongs at the TOP of the loop, not the foot. The body `continue`s back here
                    // after executing a tool call — the common case — so a check at the foot is skipped exactly
                    // when it is needed, and the run ends at the ceiling while reporting that it had budget left.
                    //
                    // ⚠️ A fresh deadline for the next chunk, but never past the wall cap: waiting is free, a
                    // run going all night is not.
                    if (step >= chunkEnd)
                    {
                        if (finished || stopReason != null)
                            break;

                        if (!AgentLimits.ShouldContinue(_agent, _priorTurns, step, out string continueWhy, out RunCap cap))
                        {
                            stopReason = continueWhy;

                            Cap = cap;

                            break;
                        }

                        await ReportAsync(continueWhy, string.Empty, string.Empty, true).ConfigureAwait(false);

                        chunkEnd += maxSteps;

                        DateTime chunkDeadline = DateTime.UtcNow.AddSeconds(RunDeadlineSeconds());

                        // ⚠️ The clamp is what makes the cap real, and the flag is what makes the stop reason
                        // honest: once the cap bites, the deadline IS the cap and the run can no longer tell
                        // which one ended it.
                        cappedByWall = chunkDeadline >= hardDeadline;
                        deadline = cappedByWall ? hardDeadline : chunkDeadline;
                    }

                    if (DateTime.UtcNow > deadline)
                    {
                        // ⚠️ Name WHICH clock ended it, and the number, so a stop is diagnosable from the run
                        // itself. "ran out of time" alone reads like a fault in an agent that was working.
                        stopReason = cappedByWall
                            ? $"ran out of time after {step} step(s) at this agent's {RunWallCapSeconds()}s wall cap"
                            : $"ran out of time after {step} step(s) at this agent's {RunDeadlineSeconds()}s deadline";

                        Cap = cappedByWall ? RunCap.WallCap : RunCap.Deadline;

                        break;
                    }

                    if (DateTime.UtcNow > hardDeadline)
                    {
                        stopReason = $"hit the hard wall-clock cap of {RunWallCapSeconds()}s after {step} step(s)";

                        Cap = RunCap.WallCap;

                        break;
                    }

                    step++;
                    _currentStep = step;

                    // ---- Context ------------------------------------------------
                    // A run that dies of context dies having lost everything it learned, and the message
                    // list is the one thing in a run that grows without limit. Measured immediately before
                    // the call that would be refused, because this is the last moment the list is still
                    // ours to change.
                    history = await CompactIfNeededAsync(
                        proxy, connectionId, history, contextWindow, summariseUpper, summariseTarget, token).ConfigureAwait(false);

                    // ⚠️ The list goes out through ForSending, which repairs the shapes this backend refuses
                    // as INPUT (system messages not at the front, a trailing run of assistant turns, and an
                    // assistant turn with nothing in it). Sending `history` directly is what killed two runs
                    // in a row — once mid-compaction, once by an empty turn.
                    ChatHistory wire = EngineContext.ForSending(history);

                    // The tools ride the wire only when the native channel is on. It is a REQUEST concern:
                    // the proxy copies them onto the OpenAI body and nothing stores them.
                    if (nativeDefinitions != null)
                        wire.Tools.AddRange(nativeDefinitions);

                    // ---- Attachments --------------------------------------------
                    // A reference becomes bytes HERE, for this call only. ForSending hands back the same
                    // message objects, so the parts live on the history as well — and clearing them straight
                    // after the call is what leaves a session holding references rather than megabytes.
                    //
                    // ⚠️ A part that cannot be read REFUSES the step rather than travelling as a missing or
                    // empty image: a model that answers without the file it was handed produces a confident
                    // wrong answer, which is the worst outcome available here.
                    //
                    // ✅ The gap once recorded here is CLOSED. A tool CAN now return a part mid-run — generate_image
                    // attaches what it made — so a MIDDLE message really does carry one. BuildSummaryPrimer carries
                    // those references onto its user message and SummariseAsync resolves them with this very call
                    // immediately before the summariser is asked (same policy, same refusal on an unreadable file),
                    // or replaces them with a plain-text marker when the SUMMARISER's own connection cannot see.
                    List<string> attachmentErrors = EngineAttachments.ResolveAll(
                        wire, ESEngineImpl.ImageMaxBytesSetting());

                    if (attachmentErrors.Count > 0)
                    {
                        await ReportAsync("The attachments on this run could not be sent: "
                                          + string.Join(" ", attachmentErrors),
                                          string.Empty, string.Empty, false).ConfigureAwait(false);

                        stopReason = "an attachment could not be read";

                        break;
                    }

                    ChatReply reply = null;

                    // ⚠️ Stripping the wire's byte parts is done ONCE, after the chain has settled. Doing it in
                    // a finally per attempt would remove the attachments a later attempt still needs — the retry
                    // would then fail for a reason that has nothing to do with the proxy that died.
                    try
                    {
                        for (int attempt = activeCandidate; attempt < candidates.Count; attempt++)
                        {
                            ProxyCandidate candidate = candidates[attempt];

                            try
                            {
                                reply = candidate.Proxy.Chat(wire, connectionId, new Prompt()
                                {
                                    Text = BuildStepPrompt(step, tools, !approachReported),
                                    Tag = approachReported ? "Step" : "Approach",
                                    Id = Guid.NewGuid().ToString()
                                });

                                if (reply == null || reply.ChatResponse == null)
                                    throw new InvalidOperationException("the proxy returned no response");

                                if (attempt != activeCandidate)
                                {
                                    // Loud, and recorded: which model produced this answer is part of the
                                    // provenance of the run, not a detail to rediscover later.
                                    await ReportAsync($"Fell back to LLM proxy [{candidate.Label}] after "
                                                      + $"[{candidates[activeCandidate].Label}] failed.",
                                                      string.Empty, string.Empty, true).ConfigureAwait(false);

                                    activeCandidate = attempt;
                                    proxy = candidate.Proxy;
                                    connectionId = candidate.ConnectionId;
                                }

                                break;
                            }
                            catch (Exception exc)
                            {
                                reply = null;

                                // A single-proxy chain still reports the failure here and the loop below
                                // turns it into the run's stop reason.
                                await ReportAsync($"LLM proxy [{candidate.Label}] failed: {exc.Message}",
                                                  string.Empty, string.Empty, true).ConfigureAwait(false);
                            }
                        }
                    }
                    finally
                    {
                        ES.LLM.Shared.WireFormat.StripPartBytes(wire);
                    }

                    if (reply == null || reply.ChatResponse == null)
                    {
                        stopReason = "the LLM proxy returned no response";

                        break;
                    }

                    history = reply.ChatResponse;
                    _conversation = history;

                    // What the model says the prompt cost. The compaction decision uses this in preference
                    // to the character estimate as soon as it exists.
                    if (reply.PromptTokens > 0)
                    {
                        _lastPromptTokens = reply.PromptTokens;
                        _lastCachedTokens = reply.CachedTokens;
                    }

                    // ⚠️ What the prompt cost AND how much of it the server served from a cached prefix.
                    //
                    // The pair is the only evidence that matters when a run feels slow: a step that
                    // reports 16,000 prompt tokens and 0 cached re-prefilled the whole conversation, and a
                    // step that reports 16,000 with 15,000 cached did not. Reported every step because one
                    // figure on its own says nothing — the first step of any run is always a miss.
                    //
                    // "0 cached" is also what a provider that does not report looks like, so it is worded
                    // as the raw pair rather than as a percentage that would accuse a silent provider.
                    Logging.Info($"Step {step} of {maxSteps}: prompt {reply.PromptTokens} tokens, "
                                 + $"{reply.CachedTokens} served from cache");

                    runPromptTokens += reply.PromptTokens;
                    runCachedTokens += reply.CachedTokens;

                    // ---- Native tool calls --------------------------------------
                    // ⚠️ First, and before the empty-turn check: a turn that called a native tool has empty
                    // CONTENT, and it must be answered with a result turn before the next assistant turn or
                    // the backend refuses the history it was handed.
                    ChatMessage nativeTurn = LastMessage(history);

                    string nativeResult = EngineTerminator.ReadFinish(nativeTurn);

                    if (nativeResult != null)
                    {
                        await ReportAsync(
                            $"The model ended the run with the {EngineTerminator.FINISH_TOOL} tool",
                            string.Empty, nativeResult, true, EventKind.Agent).ConfigureAwait(false);

                        _finalMessage = nativeResult;
                        finished = true;

                        break;
                    }

                    if (EngineTerminator.HasToolCall(nativeTurn))
                    {
                        // The CHAT connection rides along because that is the connection whose capability decides
                        // whether this agent may be shown what it made — and it can change mid-run when a proxy
                        // candidate fails over, so it is read at the call site, not cached.
                        NativeCallOutcome outcome =
                            await AnswerNativeToolCallsAsync(history, nativeTurn, proxy, tools, connectionId, token).ConfigureAwait(false);

                        if (outcome.Successes > 0)
                        {
                            consecutiveFailures = 0;
                            consecutiveFailureOutputs.Clear();
                        }

                        // A tool call IS progress, so an empty-turn streak ends here — the native path used to
                        // `continue` straight past the reset the spoken path performs.
                        emptyTurns = 0;

                        // …and so does a spoken-turn streak: the model acted, so it is not merely talking.
                        spokenTurns = 0;

                        // Idle time is credited back, and a wait is not a step — the rule the text path
                        // applied. A step counter that went negative would be nonsense, so it floors at zero.
                        if (outcome.Waits > 0)
                        {
                            deadline = deadline.Add(outcome.Waited);

                            step -= outcome.Waits;

                            if (step < 0)
                                step = 0;
                        }

                        foreach (string failure in outcome.Failures)
                        {
                            consecutiveFailures++;
                            consecutiveFailureOutputs.Add(failure);
                        }

                        if (consecutiveFailures >= maxConsecutiveFailures)
                        {
                            AgentLimits.FailureKind kind = AgentLimits.ClassifyFailures(consecutiveFailureOutputs);

                            stopReason = AgentLimits.ConsecutiveFailureStopReason(
                                _agent, consecutiveFailures, kind,
                                consecutiveFailureOutputs[consecutiveFailureOutputs.Count - 1]);

                            Cap = kind == AgentLimits.FailureKind.Iteration ? RunCap.ConsecutiveFailures : RunCap.None;

                            break;
                        }

                        // ⚠️ The same successful call with the same result, a third time, is a model that has
                        // stopped making progress — the guard's whole purpose. Checked last, so a genuine
                        // failure ceiling is what stops a failing run.
                        if (outcome.RepeatedTool != null || _repeatedCycle > 0)
                        {
                            stopReason = RepeatStopReason(outcome.RepeatedTool);

                            Cap = RunCap.RepeatedTurns;

                            break;
                        }

                        continue;
                    }

                    // ⚠️ A turn with no content and no tool call is NOT a step. A reasoning model returns
                    // one when it spends the whole turn thinking — Qwen does it about once in ten turns —
                    // and if that message is ever sent back, the backend refuses the ENTIRE request
                    // ("Assistant message must contain either 'content' or 'tool_calls'!", HTTP 400). A
                    // 4xx is not retried, so one empty turn ends the run as "the LLM proxy returned no
                    // response" and takes everything the run had learned with it. Drop it as it arrives
                    // and ask again.
                    int emptyTurnsDropped = EngineContext.DropTrailingEmptyTurns(history);

                    if (emptyTurnsDropped > 0)
                    {
                        emptyTurns += emptyTurnsDropped;

                        await ReportAsync(
                            $"The model returned a turn with no content and no tool call — dropped it and asked "
                            + $"again ({emptyTurns} of {MAX_EMPTY_TURNS} before giving up)",
                            string.Empty, string.Empty, false).ConfigureAwait(false);

                        if (emptyTurns >= MAX_EMPTY_TURNS)
                        {
                            stopReason = $"the model returned {emptyTurns} turns with no content and no tool call in a row";

                            Cap = RunCap.EmptyTurns;

                            break;
                        }

                        continue;
                    }

                    // A real turn arrived, so the streak is over.
                    emptyTurns = 0;

                    string lastMessage = LastContent(history);

                    _finalMessage = lastMessage;

                    if (!approachReported)
                    {
                        approachReported = true;

                        await ReportAsync($"Approach stated by the model -> {Summarize(lastMessage)}",
                                          string.Empty, lastMessage, true, EventKind.Agent).ConfigureAwait(false);
                    }

                    // ⚠️ A run ends on the `finish` tool or on a ceiling — never on a word. The text markers
                    // ("Success" on the last line, "Failure:" as a prefix) are gone: they were a prose chore on
                    // models proven able to call tools, the tolerant matcher had already missed the very reply
                    // that started this work ("Task complete."), and a magic word that ENDS a run is a hazard a
                    // structured terminator is not — a marker on any no-tool turn used to end the run with that
                    // text as the answer, mid-task if the model felt like it.
                    //
                    // So a spoken turn is now simply not progress: once is the model thinking, the same words a
                    // third time is a model that has finished without saying so, and re-prompting it only spends
                    // the budget. See AgentProgress.
                    if (NoteTurn(AgentProgress.Signature(lastMessage, string.Empty), "reply"))
                    {
                        stopReason = RepeatStopReason(null);

                        Cap = RunCap.RepeatedTurns;

                        break;
                    }

                    // ⚠️ A SPOKEN TURN IS NOT PROGRESS, AND TWO IN A ROW IS THE END. The exact-text guard above
                    // only sees a model that repeats itself VERBATIM; a model that rephrases its "I am done"
                    // every turn (the history is resent unchanged, so the wording drifts) slips past it and
                    // burns every remaining step saying the same thing in new words. Counted, not read: this is
                    // a no-progress ceiling, and the run ends with the model's own last answer.
                    spokenTurns++;

                    if (AgentProgress.SpokenTurnEndsRun(spokenTurns))
                    {
                        await ReportAsync("Closing the run: " + AgentProgress.SpokenTurnStopReason(spokenTurns),
                                          string.Empty, lastMessage, true, EventKind.Agent).ConfigureAwait(false);

                        _finalMessage = lastMessage;
                        finished = true;

                        break;
                    }

                    // The FIRST spoken turn gets one message back. Handing the model the same history again is
                    // what makes it rephrase; naming the terminator is the cheapest chance for a model that
                    // simply forgot to end, and the next spoken turn closes the run above.
                    history.Messages.Add(new ChatMessage { Role = "user", Content = SPOKEN_NUDGE });

                    await ReportAsync("That turn called no tool — asked the model to call finish or carry on",
                                      string.Empty, string.Empty, true, EventKind.System).ConfigureAwait(false);

                    await ReportAsync($"Step {step} in progress", string.Empty, lastMessage, true, EventKind.Agent).ConfigureAwait(false);
                }

                if (!finished && stopReason == null)
                    stopReason = $"stopped after {step} step(s) with no reason recorded — the run loop ended "
                                 + "without saying why, which is a defect worth reporting";

                // The loop is over: from here the events are facts about the RUN, not notes about a step.
                _currentStep = 0;

                if (finished)
                {
                    if (runPromptTokens > 0)
                    {
                        // The run's own account of what the cache did for it. Logged as an event as
                        // well as a log line because this is the question a person asks AFTER a slow
                        // run, and the log has usually rolled by then.
                        //
                        // ⚠️ SAY THAT IT IS A TOTAL. This is the sum over every request in the run, and each
                        // request re-sends the whole thread — so it is many times the size of any one prompt and
                        // grows with the step count. Read as "the prompt", it looks like an impossible context
                        // window (a 26-step run reported 1.6M "prompt tokens" against a 262k-token model) and the
                        // reader rightly stops trusting the page. The single-request size is named beside it.
                        await ReportAsync("Prompt cache", string.Empty,
                                          $"{runCachedTokens:N0} of {runPromptTokens:N0} prompt tokens served from cache "
                                          + $"across {step} request(s) in this run — a TOTAL over every request, "
                                          + $"not one prompt (the last request was {_lastPromptTokens:N0} tokens)"
                                          + (runCachedTokens == 0
                                             ? " — no reuse at all, or a provider that does not report it"
                                             : string.Empty),
                                          true).ConfigureAwait(false);
                    }

                    await ReportAsync("Harness operation complete", string.Empty, _finalMessage, true, EventKind.Agent).ConfigureAwait(false);

                    State = AgentWorkerThreadState.Success;
                }
                else
                {
                    await ReportAsync($"Run did not finish: {stopReason}", string.Empty, _finalMessage, false).ConfigureAwait(false);

                    State = AgentWorkerThreadState.Failed;
                }
            }
            catch (OperationCanceledException)
            {
                State = AgentWorkerThreadState.Cancelled;

                Logging.Info($"Agent[{_agent?.Id}] operation [{_info?.Operationid}] cancelled");
            }
            catch (Exception exc)
            {
                Logging.Error($"Exception during harness loop for operation [{_info?.Operationid}]", exc);

                await ReportAsync($"Exception in harness loop: {exc.Message}", string.Empty, string.Empty, false).ConfigureAwait(false);

                State = AgentWorkerThreadState.Failed;
            }
            finally
            {
                // Store the conversation before anything else: this is what a
                // later prompt to the same thread resumes from, and a run that
                // failed halfway is exactly the one worth continuing.
                try
                {
                    if (_conversationRecorder != null && _conversation != null)
                        _conversationRecorder(_conversation);
                }
                catch (Exception exc)
                {
                    Logging.Warn("Failed to store the conversation for this run", exc);
                }

                try
                {
                    if (_onCompleted != null)
                        _onCompleted(this);
                }
                catch (Exception exc)
                {
                    Logging.Warn("Agent worker completion callback failed", exc);
                }
            }
        }

        /// <summary>
        /// The per-turn prompt. There is no separate planning call any more: the
        /// first turn of a fresh thread is also asked to state an intended
        /// approach, which is reported as the approach and then left in the
        /// history — a statement of intent the model is free to revise.
        /// </summary>
        private string BuildStepPrompt(int step, Dictionary<string, ToolBinding> tools, bool askForApproach)
        {
            StringBuilder sb = new StringBuilder();

            if (askForApproach)
            {
                sb.AppendLine("Start with one or two short lines saying how you intend to do this, then take your");
                sb.AppendLine("first action. That statement is your intent, not a commitment: change it when what");
                sb.AppendLine("you find says you should.");
                sb.AppendLine();
            }
            else
            {
                sb.AppendLine($"Continue. This is turn {step} of at most {AgentLimits.Budget(_agent)}.");
                sb.AppendLine();
            }

            // ⚠️ One channel, and it is the native one. The text convention ("reply with ONLY a JSON object")
            // used to sit here beside it; a watched run showed what the mixed signal does — offered one
            // native tool while every other tool was still taught as text, the model called the native one at
            // step one and put a broken tool call in its result. The text channel is gone now, not disabled:
            // every model the estate can select was proven to answer a `tools` array before it was removed.
            sb.AppendLine("Call the tools you need directly — they are provided to you as functions. Give the");
            sb.AppendLine("arguments as a JSON object matching the tool's schema.");
            sb.AppendLine();

            if (tools.Count == 0)
            {
                sb.AppendLine("No tools are available. Work from your own knowledge.");
                sb.AppendLine();
            }

            // Skills are advertised by name only. Loading one costs a call and
            // returns its text; carrying every body into every turn would not fit.
            if (_skillLibrary.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Procedures you can load with the load_skill tool:");

                foreach (SkillSummary skill in _skillLibrary)
                {
                    bool alreadyLoaded = _loadedSkills.Contains(skill.Id);
                    string description = string.IsNullOrWhiteSpace(skill.Description) ? "(no description)" : skill.Description;

                    sb.AppendLine($"- {skill.Id}{(alreadyLoaded ? " (already loaded)" : "")}: {description}");
                }
            }

            sb.AppendLine();

            sb.AppendLine($"When the whole task is finished, call the {EngineTerminator.FINISH_TOOL} tool with the "
                          + "result — call it on its own, not in the middle of a sentence. That call is what ends "
                          + "the run.");
            sb.AppendLine($"If you cannot complete the task, still call the {EngineTerminator.FINISH_TOOL} tool and "
                          + "say what blocked you — do not simply stop replying.");
            sb.AppendLine("If a tool fails, read why it failed and try a different approach before concluding anything.");

            return sb.ToString();
        }

        /// <summary>
        /// How long one run of THIS agent may take: its own number when it has one, otherwise the engine's
        /// (RUNDEADLINESECONDS), so an agent that says nothing behaves exactly as it always has.
        ///
        /// ⚠️ Not plain wall clock: time a run spends waiting is credited back onto it — which is why the cap
        /// below exists, and why this is resolved per agent rather than once for the whole roster.
        /// </summary>
        private int RunDeadlineSeconds()
        {
            int engineDefault = ESEngineImpl.ConfigurationValue(ESEngineImpl.RUN_DEADLINE_SECONDS, DEFAULT_RUN_DEADLINE_SECONDS);

            if (engineDefault <= 0)
                engineDefault = DEFAULT_RUN_DEADLINE_SECONDS;

            return AgentLimits.DeadlineSeconds(_agent, engineDefault);
        }

        /// <summary>
        /// Absolute ceiling on this agent's thread, over the top of the deadline — because the deadline is exempt
        /// while the run waits, and is extended at each continuation chunk. The agent's own number when it has
        /// one, otherwise the engine's (RUNWALLCAPSECONDS), and never below the deadline.
        /// </summary>
        private int RunWallCapSeconds()
        {
            int engineDefault = ESEngineImpl.ConfigurationValue(ESEngineImpl.RUN_WALL_CAP_SECONDS, DEFAULT_RUN_WALL_CAP_SECONDS);

            if (engineDefault <= 0)
                engineDefault = DEFAULT_RUN_WALL_CAP_SECONDS;

            return AgentLimits.WallCapSeconds(_agent, engineDefault, RunDeadlineSeconds());
        }

        /// <summary>
        /// The first line or two of a message, flattened for a one-line report.
        /// The full text stays in the session event alongside it.
        /// </summary>
        private static string Summarize(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return string.Empty;

            string flat = message.Replace("\r", " ").Replace("\n", " ").Trim();

            return flat.Length <= 200 ? flat : flat.Substring(0, 200) + "...";
        }

        /// <summary>
        /// The standing preface of a conversation: the agent's own prompt and the
        /// procedures it always carries.
        ///
        /// ⚠️ It is ONE system message. Parts are joined rather than sent as separate system messages
        /// because a self-hosted model's chat template may refuse any system message that is not first —
        /// see the note in the body.
        ///
        /// It deliberately does NOT include the user's prompt. The run loop owns
        /// that, because on a continued thread the new prompt must land AFTER the
        /// carried history, not before it.
        /// </summary>
        /// <summary>
        /// One line describing a skill, for the preface index.
        ///
        /// A skill's front matter carries a description written for exactly this purpose, so it is used
        /// verbatim; the body's first prose line is the fallback for a skill that has none. Truncated
        /// because an index entry that runs to a paragraph is a body in disguise.
        /// </summary>
        private static string SkillSummary(Skill skill)
        {
            string text = skill.Description;

            if (string.IsNullOrWhiteSpace(text))
            {
                foreach (string line in (skill.Body ?? string.Empty).Split('\n'))
                {
                    if (!string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith("#"))
                    {
                        text = line;

                        break;
                    }
                }
            }

            text = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();

            while (text.Contains("  "))
                text = text.Replace("  ", " ");

            if (text.Length > 220)
                text = text.Substring(0, 217).TrimEnd() + "...";

            return text.Length == 0 ? "(no description)" : text;
        }

        private ChatHistory BuildHistory()
        {
            ChatHistory history = new ChatHistory();

            // ⚠️ ONE system message carries the whole preface — the global prompt, the agent prompt, its
            // memory and its pinned skills. That is a portability requirement, not a preference.
            //
            // Several consecutive leading system messages are legal OpenAI and the hosted providers
            // concatenate them silently, which is why this was three messages for so long. A self-hosted
            // model does not: Qwen3's chat template raises "System message must be at the beginning." for
            // ANY system message that is not first, so every local agent run failed on its opening call
            // while the same traffic passed through OpenRouter (proved against the inference host's vLLM,
            // 2026-10-14). Nothing the model could see was lost by joining them — each part keeps its own
            // heading, and the parts stay in the order they were previously sent in.

            // The global prompt is read HERE, at session start, in the same place the agent's memory is read.
            string preface = BuildPrefaceText(_agent,
                                              ESEngineImpl.ReadMemory(_agent?.Id),
                                              _pinnedSkills,
                                              ESEngineImpl.ReadGlobalSystemPrompt());

            AppendPrefaceMessage(history, preface);

            return history;
        }

        /// <summary>
        /// Put the preface on the history as the ONE system message at the head of it, and nothing else.
        ///
        /// Split out from <see cref="BuildHistory"/> so the unit tests can hold a real ChatHistory in
        /// hand and count the system messages in it, rather than reasoning about a string. An EMPTY
        /// preface adds no message at all — an agent with no prompt, no memory, no skills and no global
        /// text sends a history with no system message, exactly as it did before.
        /// </summary>
        internal static void AppendPrefaceMessage(ChatHistory history, string preface)
        {
            if (history == null || string.IsNullOrEmpty(preface))
                return;

            history.Messages.Add(new ChatMessage() { Role = "system", Content = preface });
        }

        /// <summary>
        /// The TEXT of the standing preface: the global prompt, the agent's own prompt, its memory and
        /// the index of its pinned skills, in that order, joined into one string.
        ///
        /// ⚠️ ONE system message and this order, both pinned by the engine's unit tests
        /// (GlobalPromptPrefaceTests). The order is the owner's decision: the GLOBAL prompt comes before
        /// each agent's own prompt but is concatenated into the one full "system" message, because some
        /// inference providers reject multiple "system" tags in a chat history — see the note in
        /// <see cref="BuildHistory"/> for the failure that caused it.
        ///
        /// The global prompt goes FIRST for a second reason: the preface is the BEGINNING of every
        /// thread, so putting it first makes it the first bytes the inference box sees and the
        /// prefix cache can hold. It is read at session start, here, for the same reason memory is —
        /// an edit between runs is picked up on the next thread.
        /// </summary>
        /// <param name="agent">The agent the preface is for; its own prompt text is the second part.</param>
        /// <param name="memory">The agent's memory as read by the caller, so the read stays in one place.</param>
        /// <param name="pinnedSkills">The agent's pinned skills, which ride in as an index.</param>
        /// <param name="globalPrompt">
        /// The global system prompt, passed in by <see cref="BuildHistory"/> as
        /// <see cref="ESEngineImpl.ReadGlobalSystemPrompt()"/>. That never returns blank — "no file"
        /// means the DEFAULT prompt is returned — so an unset global prompt still sends the default and
        /// only a genuinely blank value adds nothing (a blank part is skipped below).
        /// </param>
        internal static string BuildPrefaceText(Agent agent, string memory, IList<Skill> pinnedSkills, string globalPrompt)
        {
            StringBuilder preface = new StringBuilder();

            // The GLOBAL system prompt: what every run starts from, before the agent's own words.
            AppendPrefacePart(preface, globalPrompt);

            if (agent != null && agent.SystemPrompt != null && !string.IsNullOrEmpty(agent.SystemPrompt.Text))
            {
                AppendPrefacePart(preface, agent.SystemPrompt.Text);
            }

            // The agent's memory: a short note the owner keeps by hand, loaded the same way as the prompt
            // so it is part of what the agent believes rather than something it has to remember to look
            // up. Read from the file at the start of each run, so an edit between runs is picked up.
            //
            // ⚠️ A CONTINUED thread carries the history it was started with, so a resumed run keeps the
            // memory it had when the thread began. That is deliberate — memory is read "at startup", as
            // the owner specified — but it means a change to memory reaches new threads first.
            if (!string.IsNullOrWhiteSpace(memory))
            {
                AppendPrefacePart(preface,
                                  "## Memory\n\n"
                                  + "Kept by the owner between runs and loaded for you at the start. Treat it as "
                                  + "true; if a tool shows you it is out of date, say so instead of working around it.\n\n"
                                  + memory.Trim());
            }

            // Pinned skills ride in the same message, each under its own heading, so what procedure was in
            // force and where it came from is still readable in the one place the model is given them.
            if (pinnedSkills != null && pinnedSkills.Count > 0)
            {
                StringBuilder skills = new StringBuilder();

                // ⚠️ The PROCEDURES THEMSELVES DO NOT GO IN THIS MESSAGE ANY MORE.
                //
                // They used to: every pinned skill's whole body, inlined here, on every call of every run.
                // Measured on the estate's own roster that came to 15,888 tokens for frontDesk and 31,317
                // for the CTO — a four-to-eight-fold multiple of the agent's actual prompt, re-sent before
                // the model had read a word of the conversation. A local model pays for that in prefill on
                // the first call and in cache pressure on every call after it, and the agent rarely needs
                // more than one of the procedures on any given run.
                //
                // So the preface carries an INDEX and the bodies stay behind load_skill, which is gated by
                // the agent's pin (see IsSkillGranted) and returns the whole text including its scripts.
                // The one thing that must not be lost is the model KNOWING to fetch it before acting: an
                // index a model reads but never follows is worse than no index at all.
                skills.AppendLine("## Skills granted to you");
                skills.AppendLine();
                skills.AppendLine("Each line below is a procedure you are permitted to use. The procedure's text is");
                skills.AppendLine("NOT in this message. Before you start work that one of these covers, call");
                skills.AppendLine("load_skill with its id and read the whole thing — then follow it. Acting from the");
                skills.AppendLine("one-line summary below when a procedure exists is a mistake, not a shortcut.");

                foreach (Skill skill in pinnedSkills)
                {
                    skills.AppendLine();
                    skills.AppendLine($"- {skill.Id} — {SkillSummary(skill)}");
                }

                AppendPrefacePart(preface, skills.ToString());
            }

            return preface.ToString();
        }

        /// <summary>
        /// Add one part of the agent's preface to the single system message, separated by a blank line.
        /// An empty part is skipped rather than left as a gap, so an agent with no memory and no pinned
        /// skills still sends exactly its prompt.
        /// </summary>
        private static void AppendPrefacePart(StringBuilder preface, string part)
        {
            if (string.IsNullOrWhiteSpace(part))
                return;

            if (preface.Length > 0)
                preface.Append("\n\n");

            preface.Append(part.Trim());
        }

        #region Context
        /// <summary>
        /// Measure the message list, and summarise the middle of it when it has passed the upper threshold.
        ///
        /// Returns the history to carry on with: the same one when nothing needed doing, and a rebuilt one
        /// when it did. **Never throws.** When the summary cannot be had, the run carries on with its full
        /// history — the owner's decision, and the honest one: a silent trim would lose work without telling
        /// anyone, and if the window is genuinely full then the model call that follows is the thing that
        /// fails, in the proxy's words rather than in ours.
        /// </summary>
        private async Task<ChatHistory> CompactIfNeededAsync(
            ILLMProxyClient proxy,
            string connectionId,
            ChatHistory history,
            int window,
            int upperPercent,
            int targetPercent,
            CancellationToken token)
        {
            if (history == null || history.Messages == null || history.Messages.Count == 0)
                return history;

            // ⚠️ The model's own count beats the estimate whenever there is one. Characters ÷ 4 is right for
            // prose and wrong for everything an agent handles — tool results, code, JSON — so a run the
            // provider was billing at 164,977 prompt tokens per step was being measured at about 50,000, and
            // compacted far too late. The estimate stays as the fallback for the first step of a run.
            long estimated = _lastPromptTokens > 0
                ? _lastPromptTokens
                : EngineContext.EstimateTokens(history.Messages);

            if (!EngineContext.ShouldCompact(estimated, window, upperPercent))
                return history;

            // A summariser that has already failed is not asked again until the history has grown: asking every
            // step spends a model call per step to rediscover the same failure. Said once, not every step.
            if (!EngineContext.ShouldRetrySummariser(estimated, _summariserFailedAt))
            {
                if (!_summariserFailureReported)
                {
                    _summariserFailureReported = true;

                    await ReportAsync(
                        "The summariser failed earlier in this run and the history has not grown much since, so it "
                        + "is not being asked again yet: a run should not spend a model call per step "
                        + "rediscovering the same failure.",
                        string.Empty, string.Empty, false).ConfigureAwait(false);
                }

                return history;
            }

            if (!EngineContext.SplitForCompaction(
                    history.Messages,
                    EngineContext.KEEP_RECENT_MESSAGES,
                    out List<ChatMessage> opening,
                    out List<ChatMessage> middle,
                    out List<ChatMessage> tail))
            {
                // The prompt, the memory, the pinned skills and the ask fill the window between them, so
                // there is nothing to summarise. Saying that is more use than a summary of nothing.
                await ReportAsync(
                    $"Context is at about {estimated} tokens of a {window}-token window, but there is nothing "
                    + "worth summarising yet: the agent's prompt, its memory, its pinned skills and the ask fill "
                    + "it between them. A smaller pinned set, or a bigger window, is the fix.",
                    string.Empty, string.Empty, false).ConfigureAwait(false);

                return history;
            }

            await ReportAsync(
                $"Context at about {estimated} tokens of {window} ({estimated * 100 / window}%): summarising "
                + $"{middle.Count} earlier message(s) towards {targetPercent}%.",
                string.Empty, string.Empty, true).ConfigureAwait(false);

            // Before spending a model call: is there enough in the middle to be worth it? Everything that must be
            // kept stays put, so a middle that is a small share of the history would cost a call and change
            // nothing — and then fire again on the next step.
            long middleTokens = EngineContext.EstimateTokens(middle);

            if (!EngineContext.MiddleIsWorthSummarising(estimated, middleTokens))
            {
                await ReportAsync(
                    $"Context is at about {estimated} tokens of {window}, but the part that could be summarised is "
                    + $"only about {middleTokens} of them — too little of the whole to be worth a model call. "
                    + "Carrying on with the full history; a bigger window or a smaller pinned set is the fix if "
                    + "this run needs the room.",
                    string.Empty, string.Empty, false).ConfigureAwait(false);

                return history;
            }

            string summary = await SummariseAsync(proxy, connectionId, middle, targetPercent, window, token).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(summary))
            {
                // Remembered, so the next step does not ask again: the middle has barely changed, and the
                // answer will be the same.
                _summariserFailedAt = estimated;

                await ReportAsync(
                    "The summariser produced nothing, so this run carries on with its full history. If the "
                    + "window is genuinely full, the next model call is the thing that will fail.",
                    string.Empty, string.Empty, false).ConfigureAwait(false);

                return history;
            }

            ChatHistory compacted = new ChatHistory() { Id = history.Id, Model = history.Model };

            compacted.Messages.AddRange(opening);
            compacted.Messages.Add(EngineContext.BuildSummaryMessage(summary, middle.Count));
            compacted.Messages.AddRange(tail);

            long after = EngineContext.EstimateTokens(compacted.Messages);

            // The count we were carrying described the history BEFORE this compaction. Leaving it in place
            // would compact again on the very next step, on a number that no longer describes anything.
            _lastPromptTokens = 0;

            // The summary itself goes into the log. It is what the agent now believes about its own earlier
            // work, and a reader of the session should be able to see what it was told.
            await ReportAsync(
                $"Summarised {middle.Count} message(s): about {estimated} → {after} tokens "
                + (after < estimated ? $"(freed {estimated - after})" : $"(and it grew by {after - estimated} — the brief was longer than what it replaced)")
                + $".\n\n{summary}",
                string.Empty, string.Empty, after < estimated).ConfigureAwait(false);

            return compacted;
        }

        /// <summary>
        /// The model's context window, asked of the proxy that owns the model.
        ///
        /// The proxy detects it from the model's own API and stores it on the connection, so this is a read.
        /// The engine's value for the same model is the fallback, for endpoints that do not report one.
        ///
        /// A failure here is not an error worth failing a run over — it is the fallback doing its job — so it
        /// is logged and the caller's value stands.
        /// </summary>
        private static int WindowFromProxy(ILLMProxyClient proxy, string connectionId, int engineValue)
        {
            try
            {
                LLMConnection connection = proxy.GetLLMConnection(connectionId);

                if (connection != null && connection.Contextwindow > 0)
                    return connection.Contextwindow;
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to read the context window from the LLM proxy for connection [{connectionId}]", exc);
            }

            return engineValue;
        }

        /// <summary>The outcome of a capability question about one connection.</summary>
        private sealed class VisionCheck
        {
            /// <summary>True only when the connection DECLARED that it accepts image input.</summary>
            public bool CanSee { get; set; }

            /// <summary>The plain sentence saying why not — shown to the agent and to whoever reads the session.</summary>
            public string Reason { get; set; }
        }

        /// <summary>
        /// Does this connection declare that it can SEE an image?
        ///
        /// Read off the PROXY, which is the authority for what a connection is, exactly as the context window is
        /// (<see cref="WindowFromProxy"/> above). Never guessed from the model's name.
        ///
        /// ⚠️ THREE STATES, because proto3 cannot tell `false` from "nobody said". Declared-blind and
        /// UNDETERMINED are different facts and owe different sentences, so they are reported differently here:
        /// absence is never read as "cannot see" (the distinction ES.KB's KbVisionDescriber draws), and it is
        /// never assumed away either — an undeclared connection is not handed an image we cannot promise the
        /// backend will accept, but nobody is told the model is blind when nothing was ever recorded about it.
        ///
        /// Null-safe and warn-don't-throw like WindowFromProxy: a proxy that will not answer a capability
        /// question is not worth failing a run over, it is worth logging and continuing without the picture.
        /// </summary>
        private static VisionCheck CheckVision(ILLMProxyClient proxy, string connectionId)
        {
            string id = string.IsNullOrWhiteSpace(connectionId) ? "(none)" : connectionId;

            try
            {
                LLMConnection connection = proxy?.GetLLMConnection(connectionId);

                if (connection == null)
                    return new VisionCheck()
                    {
                        CanSee = false,
                        Reason = $"this engine could not read connection [{id}] from the LLM proxy, so nothing is "
                                 + "known about what it accepts"
                    };

                Capabilities capabilities = connection.Capabilities;

                // THE GATE: declared AND vision. Anything less leaves it closed.
                if (capabilities != null && capabilities.Declared && capabilities.Vision)
                    return new VisionCheck() { CanSee = true, Reason = string.Empty };

                if (capabilities != null && capabilities.Declared)
                    return new VisionCheck()
                    {
                        CanSee = false,
                        Reason = $"the LLM connection [{id}] ({connection.Model ?? "?"}) DECLARES NO VISION "
                                 + "capability, so it cannot take an image"
                    };

                // UNDETERMINED: the connection answered but published nothing about itself. Saying "cannot see"
                // would be a claim we have no evidence for.
                return new VisionCheck()
                {
                    CanSee = false,
                    Reason = $"nothing has been declared about the capabilities of the LLM connection [{id}] ("
                             + $"{connection.Model ?? "?"}), so whether it takes image input is UNKNOWN rather "
                             + "than known to be no — undeclared is not the same as cannot-see, and the engine "
                             + "will not send an image it cannot promise will be accepted"
                };
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to read the vision capability from the LLM proxy for connection [{connectionId}]", exc);

                return new VisionCheck()
                {
                    CanSee = false,
                    Reason = $"reading the capabilities of connection [{id}] failed ({exc.Message}), so nothing is "
                             + "known about what it accepts"
                };
            }
        }

        /// <summary>
        /// The middle, flattened into one readable transcript for the summariser.
        ///
        /// ⚠️ Plain text, and one message, on purpose — **not** the messages themselves. A model handed a
        /// transcript full of tool-call JSON answers with a tool call of its own: that is not a brief, it is
        /// the pattern it was shown, and the run then throws it away and asks again. Flattening removes the
        /// pattern to imitate, and it reads better besides — the summariser does not need the structure, it
        /// needs to know what was asked, what was run, and what came back.
        ///
        /// Learned from a live run: with the raw messages as the primer, the local model replied with a tool
        /// call on every attempt from step 8 onwards.
        /// </summary>
        /// <param name="middle">The messages being summarised.</param>
        /// <param name="images">
        /// Their image references, copied out in order. The CALLER decides what becomes of them, because only the
        /// summariser's OWN connection knows whether it can see (SummariseAsync) — references onto the brief when
        /// it can, plain-text markers when it cannot.
        /// </param>
        private static ChatHistory BuildSummaryPrimer(List<ChatMessage> middle, out List<ContentPart> images)
        {
            System.Text.StringBuilder transcript = new System.Text.StringBuilder();

            // ⚠️ COPIES of the references, never the live parts: the middle belongs to the conversation and its
            // parts are resolved-and-cleared once per model call. Copying keeps this method free of side effects
            // on the history it was handed, and lets the caller decide — from the SUMMARISER's own capability —
            // whether those references travel as parts at all or as plain-text markers.
            images = new List<ContentPart>();

            foreach (ChatMessage message in middle)
            {
                if (message == null)
                    continue;

                transcript.Append('[')
                          .Append(string.IsNullOrEmpty(message.Role) ? "message" : message.Role)
                          .Append("] ");

                if (!string.IsNullOrWhiteSpace(message.Content))
                    transcript.Append(message.Content.Trim());

                // ✅ THE PRIMER'S HALF OF THE IMAGE GAP. Flattening content alone meant a picture made or read
                // mid-run reached the summariser as NOTHING — a brief written from no account of the picture,
                // which is worse than being told so. Every image part in these messages is therefore carried out
                // structurally, and the transcript gets a line naming the file either way so a reader of the log
                // can see what was there.
                foreach (ContentPart part in message.Parts)
                {
                    if (part == null || !string.Equals(part.Type, "image", StringComparison.OrdinalIgnoreCase))
                        continue;

                    images.Add(part);

                    transcript.Append("\n[image attached: ")
                              .Append(string.IsNullOrWhiteSpace(part.Path) ? "(no file)" : part.Path)
                              .Append("]\n");
                }

                if (message.ToolCalls != null)
                {
                    foreach (ToolCall call in message.ToolCalls)
                    {
                        if (call == null || call.Function == null)
                            continue;

                        transcript.Append("\n[tool call] ")
                                  .Append(call.Function.Name)
                                  .Append(' ')
                                  .Append(call.Function.Arguments);
                    }
                }

                transcript.Append("\n\n");
            }

            ChatMessage brief = new ChatMessage() { Role = "user", Content = transcript.ToString() };

            ChatHistory primer = new ChatHistory() { Id = Guid.NewGuid().ToString() };

            primer.Messages.Add(brief);

            return primer;
        }

        /// <summary>
        /// Have an LLM write the brief. Returns "" when it could not, and the caller says so.
        /// </summary>
        private async Task<string> SummariseAsync(
            ILLMProxyClient proxy,
            string connectionId,
            List<ChatMessage> middle,
            int targetPercent,
            int window,
            CancellationToken token)
        {
            string summaryConnection = connectionId;

            // The agent's own connection is the default: the model doing the work is the one that knows what
            // matters in it, and it is already reachable and paid for. The setting exists for the day that
            // stops being true.
            string named = ESEngineImpl.SummariseModelSetting();

            if (!string.IsNullOrWhiteSpace(named))
            {
                if (TryResolveSummaryConnection(proxy, named, out string resolved))
                {
                    summaryConnection = resolved;
                }
                else
                {
                    await ReportAsync(
                        $"The summariser is set to use model [{named}], which this agent's proxy does not offer. "
                        + "Using the agent's own connection instead.",
                        string.Empty, string.Empty, false).ConfigureAwait(false);
                }
            }

            ChatHistory primer = BuildSummaryPrimer(middle, out List<ContentPart> images);

            // ✅ The other half of the image gap: the brief now carries what the middle messages hold about
            // pictures, and this is where that becomes a decision rather than an accident. Made against the
            // SUMMARISER's own connection — which may NOT be the agent's (see `summarise model` above), so
            // reading the agent's capability would answer the wrong question entirely.
            if (images.Count > 0)
                await ApplyImagesToPrimerAsync(primer, images, proxy, summaryConnection).ConfigureAwait(false);

            try
            {
                ChatReply reply;

                try
                {
                    reply = await Task.Run(
                        () => proxy.Chat(primer, summaryConnection, new Prompt()
                        {
                            Text = EngineContext.BuildSummaryInstruction(targetPercent, window),
                            Tag = "Summarise",
                            Id = Guid.NewGuid().ToString()
                        }),
                        token).ConfigureAwait(false);
                }
                finally
                {
                    // The bytes have done their work: a brief holding base64 megabytes is a record nobody wanted,
                    // and the session drags records around. Cleared whether the call succeeded or threw — the same
                    // rule the step path applies to its wire.
                    AgentWorkerThread.StripPrimerBytes(primer);
                }

                if (reply == null || reply.Status == null || !reply.Status.Success || reply.ChatResponse == null)
                {
                    string why = reply?.Status == null || reply.Status.Messages.Count == 0
                        ? "no reply from the proxy"
                        : string.Join(" ", reply.Status.Messages);

                    await ReportAsync($"The summariser call failed: {why}", string.Empty, string.Empty, false).ConfigureAwait(false);

                    return string.Empty;
                }

                // A summariser that answers with a tool call is not summarising, and feeding a tool call into
                // the history as if it were a brief would be worse than not summarising at all.
                string summary = LastContent(reply.ChatResponse);

                if (string.IsNullOrWhiteSpace(summary))
                {
                    await ReportAsync(
                        "The summariser replied with nothing usable (an empty reply, or a tool call where a "
                        + "brief was asked for).",
                        string.Empty, string.Empty, false).ConfigureAwait(false);

                    return string.Empty;
                }

                return summary;
            }
            catch (Exception exc)
            {
                Logging.Warn("Context summarisation failed", exc);

                await ReportAsync($"The summariser call failed: {exc.Message}", string.Empty, string.Empty, false).ConfigureAwait(false);

                return string.Empty;
            }
        }

        /// <summary>
        /// Put the middle messages' images on the brief — or say plainly that they are there and cannot be seen.
        ///
        /// ⚠️ BOTH OUTCOMES ARE LOUD. Never an empty part, never a silently dropped image: a summariser given
        /// nothing about a picture it is holding invents one, and a summariser handed a reference that cannot be
        /// read gets the SAME refusal the step path applies — same helper, same policy, same sentence about a
        /// file that moved or vanished — because a brief is written from what arrives or from the transcript alone.
        /// </summary>
        private async Task ApplyImagesToPrimerAsync(ChatHistory primer, List<ContentPart> images,
            ILLMProxyClient proxy, string summaryConnection)
        {
            VisionCheck vision = CheckVision(proxy, summaryConnection);

            if (!vision.CanSee)
            {
                // Plain-text markers and NO part: "[image attached: <path> — you cannot see it]". A part travelling
                // to a backend that refuses image input is worse than a sentence naming the file.
                System.Text.StringBuilder markers = new System.Text.StringBuilder();

                foreach (ContentPart part in images)
                {
                    markers.Append("\n[image attached: ")
                           .Append(string.IsNullOrWhiteSpace(part.Path) ? "(no file)" : part.Path)
                           .Append(" \u2014 you cannot see it: ")
                           .Append(vision.Reason)
                           .Append(']');
                }

                primer.Messages[0].Content += markers.ToString();

                await ReportAsync($"{images.Count} image(s) in the conversation being summarised are described by "
                                  + $"path instead of sent as pictures: {vision.Reason}.",
                                  string.Empty, string.Empty, false).ConfigureAwait(false);

                return;
            }

            primer.Messages[0].Parts.AddRange(images);

            // Resolved HERE, immediately before the summariser call, through the same helper every other
            // attachment goes through — and cleared right after, in the caller's finally. A failure refuses the
            // PICTURE rather than sending it missing; the transcript keeps its "[image attached: …]" line either
            // way, so the brief is still told something true.
            List<string> errors = EngineAttachments.ResolveAll(primer, ESEngineImpl.ImageMaxBytesSetting());

            if (errors.Count > 0)
            {
                // Whatever did resolve is stripped too: half-resolved is still bytes nobody asked to keep.
                StripPrimerBytes(primer);

                await ReportAsync("An image in the conversation being summarised could not be read, so the brief "
                                  + "is written from the transcript alone: " + string.Join(" ", errors),
                                  string.Empty, string.Empty, false).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Clear the resolved bytes from a primer, leaving the references intact — the same in-place rule
        /// WireFormat.StripPartBytes documents for the step path. Kept as a named seam so both call sites read
        /// the same and a test can watch it happen.
        /// </summary>
        internal static int StripPrimerBytes(ChatHistory primer)
        {
            return ES.LLM.Shared.WireFormat.StripPartBytes(primer);
        }

        /// <summary>
        /// The proxy connection to summarise with, by the model name the engine names.
        ///
        /// The engine's entry for a proxy carries the model's NAME; the proxy identifies a connection by GUID
        /// and chooses the model from the connection, ignhost-twog any model a caller names. So a named model is
        /// resolved against the proxy's own connection list, which is the only place the two meet.
        /// </summary>
        private static bool TryResolveSummaryConnection(ILLMProxyClient proxy, string model, out string connectionId)
        {
            connectionId = null;

            try
            {
                IList<string> ids = proxy.GetLLMConnectionList();

                if (ids == null)
                    return false;

                foreach (string id in ids)
                {
                    LLMConnection connection = proxy.GetLLMConnection(id);

                    if (connection != null
                        && string.Equals((connection.Model ?? string.Empty).Trim(), model.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        connectionId = id;

                        return true;
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to resolve the summariser model [{model}]", exc);
            }

            return false;
        }
        #endregion

        private static string LastContent(ChatHistory history)
        {
            if (history == null || history.Messages.Count == 0)
                return string.Empty;

            ChatMessage last = history.Messages[history.Messages.Count - 1];

            return last == null || last.Content == null ? string.Empty : last.Content;
        }

        /// <summary>The last message itself, for a caller that needs more than its content.</summary>
        private static ChatMessage LastMessage(ChatHistory history)
        {
            if (history == null || history.Messages.Count == 0)
                return null;

            return history.Messages[history.Messages.Count - 1];
        }

        /// <summary>
        /// A tool call's arguments rendered deterministically, for the no-progress fingerprint. The
        /// protobuf <c>ToString()</c> would do, but an explicit render of the pairs in order is stable
        /// across runtimes and reads as the call did — which matters, because this string is compared to
        /// decide whether to end a run.
        /// </summary>
        private static string RenderArguments(Configuration arguments)
        {
            if (arguments == null || arguments.Pairs == null || arguments.Pairs.Count == 0)
                return string.Empty;

            StringBuilder sb = new StringBuilder();

            foreach (ConfigPair pair in arguments.Pairs)
            {
                if (sb.Length > 0)
                    sb.Append(", ");

                sb.Append(pair.Key).Append('=').Append(pair.Value);
            }

            return sb.ToString();
        }

        #endregion

        #region Tools
        /// <summary>
        /// A tool together with the MCP server that serves it.
        /// </summary>
        internal sealed class ToolBinding
        {
            public string McpId;
            public Tool Tool;
        }

        /// <summary>
        /// Collect every tool the LLM proxy knows about, keyed by the tool's own
        /// name (what a model will actually emit).
        /// </summary>
        private Dictionary<string, ToolBinding> LoadTools(ILLMProxyClient proxy)
        {
            Dictionary<string, ToolBinding> tools = new Dictionary<string, ToolBinding>(StringComparer.OrdinalIgnoreCase);

            try
            {
                IList<string> mcpIds = proxy.GetMCPList();

                if (mcpIds == null)
                    return tools;

                foreach (string mcpId in mcpIds)
                {
                    MCPInfo mcpInfo = proxy.GetMCPInfo(mcpId);

                    if (mcpInfo == null)
                        continue;

                    foreach (Tool tool in mcpInfo.Tools)
                    {
                        if (tool == null || string.IsNullOrEmpty(tool.Name))
                            continue;

                        if (!tools.ContainsKey(tool.Name))
                        {
                            tools.Add(tool.Name, new ToolBinding() { McpId = mcpId, Tool = tool });
                        }
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Warn("Failed to enumerate tools from the LLM proxy", exc);
            }

            return tools;
        }

        /// <param name="producedPaths">
        /// The images a generate_image call wrote, STRUCTURALLY (EngineImageGeneration.ImageRunResult). Empty for
        /// every other tool: generate_image is the only channel that produces an image, so it is the only one the
        /// loop has to be able to show the agent afterwards. Never re-parsed from <paramref name="output"/>.
        /// </param>
        private bool ExecuteToolCall(ILLMProxyClient proxy, Dictionary<string, ToolBinding> tools, string toolName,
            Configuration inputs, CancellationToken token, out string output, out List<string> producedPaths)
        {
            output = string.Empty;
            producedPaths = new List<string>();

            ToolBinding binding;

            if (!tools.TryGetValue(toolName, out binding))
            {
                // "Not permitted" and "does not exist" are different problems, and telling an
                // operator which one it is costs one line here and saves an afternoon.
                output = _withheldTools.Contains(toolName)
                    ? $"The tool '{toolName}' exists on this engine but is not permitted for agent '{_agent?.Id}'. "
                      + "Its tool list does not include it — tick it on the agent page, and save."
                    : $"No tool named '{toolName}' is available";

                return false;
            }

            try
            {
                // A binding under the local host is ours to run: skills live on the
                // engine, so there is no MCP server to forward to.
                if (string.Equals(binding.McpId, LOCAL_TOOL_HOST, StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(toolName, GENERATE_IMAGE_TOOL, StringComparison.OrdinalIgnoreCase))
                    {
                        // The proxy above is the agent's CHAT client. Resolve a different client from the
                        // image id and this engine's catalogue; never silently reuse the chat connection.
                        string fallback = ESEngineImpl.ConfigurationValue(ESEngineImpl.AGENT_IMAGE_FALLBACK, string.Empty);

                        if (!EngineImageGeneration.TryResolveClient(_agent, fallback, ESEngineImpl.Proxies,
                                out ILLMProxyClient imageProxy, out string imageConnectionId, out output))
                            return false;

                        return ExecuteLocalTool(imageProxy, toolName, inputs, token, out output, out producedPaths,
                                                imageConnectionId);
                    }

                    return ExecuteLocalTool(proxy, toolName, inputs, token, out output, out producedPaths);
                }

                return proxy.CallMCP(binding.McpId, toolName, inputs ?? new Configuration(), out output);
            }
            catch (Exception exc)
            {
                Logging.Error($"Exception while calling tool '{toolName}'", exc);

                output = exc.Message;

                return false;
            }
        }

        /// <summary>The outcome of one turn's native calls, for the run's consecutive-failure counters.</summary>
        private sealed class NativeCallOutcome
        {
            public int Successes { get; set; }

            public List<string> Failures { get; } = new List<string>();

            /// <summary>
            /// The tool whose successful call repeated one time too many — null when none did. The loop turns
            /// this into the no-progress stop, exactly as the text path did for a repeated text call.
            /// </summary>
            public string RepeatedTool { get; set; }

            /// <summary>How many of the calls were <c>wait</c>, and how long they took together.</summary>
            public int Waits { get; set; }

            public TimeSpan Waited { get; set; }
        }

        /// <summary>
        /// Run the native tool calls on a turn and answer each with a <c>role="tool"</c> result.
        ///
        /// ⚠️ The result turn is not optional. An assistant turn that carries <c>tool_calls</c> must be
        /// followed by one <c>tool</c> message per call carrying that call's id, or the backend refuses the
        /// history the engine hands back — and the engine hands its own history back on every step.
        ///
        /// The outcome is returned rather than folded in here because the run's failure counters are locals
        /// of the loop; the caller applies them the same way the text path does, so a native call that fails
        /// is the same observation it always was.
        /// </summary>
        private async Task<NativeCallOutcome> AnswerNativeToolCallsAsync(ChatHistory history, ChatMessage turn,
            ILLMProxyClient proxy, Dictionary<string, ToolBinding> tools, string connectionId, CancellationToken token)
        {
            NativeCallOutcome outcome = new NativeCallOutcome();

            // What this turn's generate_image calls wrote, collected as it is written and attached only AFTER
            // every role="tool" result of the turn has been appended (AttachGeneratedImagesAsync explains why an
            // image rides a follow-up USER TURN and never the tool result itself).
            List<string> producedImagePaths = new List<string>();

            foreach (ToolCall call in turn.ToolCalls)
            {
                if (call == null)
                    continue;

                string name = call.Function == null ? string.Empty : (call.Function.Name ?? string.Empty);
                string arguments = call.Function == null ? string.Empty : (call.Function.Arguments ?? string.Empty);

                // ⚠️ The CALL is reported before the result, because the console's transcript pairs them: a
                // result that arrives with no call of that name is still shown, but as a bare row with no
                // arguments — which is what native calls looked like until this line existed. The prefix and the
                // arguments-in-the-message shape are the contract with SessionTree (ES.Web.Central/Services/
                // SessionTree.cs), which matches both channels' literals in one place.
                await ReportAsync($"Native tool call -> {name}", string.Empty, arguments, true,
                                  EventKind.ToolCall, name).ConfigureAwait(false);

                string output;
                bool ok;

                Configuration inputs;
                string parseError;

                DateTime callStartedAt = DateTime.UtcNow;

                if (EngineToolDefinition.TryParseArguments(arguments, out inputs, out parseError))
                {
                    List<string> produced;

                    ok = ExecuteToolCall(proxy, tools, name, inputs, token, out output, out produced);

                    producedImagePaths.AddRange(produced);
                }
                else
                {
                    ok = false;

                    output = $"The arguments for '{name}' were not valid JSON ({parseError}), so the call was "
                           + "not run. Send them as a JSON object matching the tool's schema.";
                }

                await ReportAsync(
                    $"{(ok ? "Result" : "Refusal")} of native tool '{name}': {output}",
                    string.Empty, string.Empty, ok,
                    ok ? EventKind.ToolResult : EventKind.ToolRefusal, name).ConfigureAwait(false);

                if (ok)
                    outcome.Successes++;
                else
                    outcome.Failures.Add(output ?? string.Empty);

                // ⚠️ Waiting is IDLE, not work — the rule the text path kept, kept here for native calls. Time
                // inside `wait` is credited back onto the run's deadline and the wait is not counted as a step,
                // so a parent that waits on a dispatched child does not pay for the child's wall clock out of
                // its own budget. The hard wall-clock cap is what keeps "free" from meaning "forever".
                if (string.Equals(name, WAIT_TOOL, StringComparison.OrdinalIgnoreCase))
                {
                    outcome.Waits++;

                    outcome.Waited = outcome.Waited.Add(DateTime.UtcNow - callStartedAt);
                }
                // ⚠️ A call that RAN GREEN and returned the SAME result as an earlier one is not work, it is a
                // loop: nothing changed, so the next turn asks the same thing again. This is the failure the
                // no-progress guard exists for (Software II on the MoE re-issued an identical `git status` 40+
                // times and every one succeeded), and native calls must be caught by it exactly as text calls
                // were — the guard covered spoken turns only, which is no cover at all once tools are the
                // channel. `wait` is exempt: polling is what waiting IS, and its time is already free.
                else if (ok && outcome.RepeatedTool == null
                         && NoteTurn(AgentProgress.Signature(
                                name + "(" + RenderArguments(inputs) + ")", output), name))
                {
                    outcome.RepeatedTool = name;
                }

                // ⚠️ The result must name the call it answers, and an EMPTY id is refused just as firmly as a
                // missing one ("must include a non-empty string tool_call_id"). Providers normally send an id;
                // one that does not would otherwise poison the whole conversation from this turn on — so mint
                // one, and stamp it on the call as well, because the assistant message in the history is this
                // same object and both sides have to agree.
                if (string.IsNullOrWhiteSpace(call.Id))
                    call.Id = "call_" + Guid.NewGuid().ToString("N");

                history.Messages.Add(new ChatMessage()
                {
                    Role = "tool",
                    Content = string.IsNullOrWhiteSpace(output) ? "The tool returned no output." : output,
                    ToolCallId = call.Id
                });
            }

            // ⚠️ Only now: after EVERY role="tool" message of this turn is in the history. A tool call must be
            // answered before anything else joins the history, or the backend refuses the history we hand back.
            await AttachGeneratedImagesAsync(history, producedImagePaths, proxy, connectionId).ConfigureAwait(false);

            return outcome;
        }

        /// <summary>
        /// Let the agent SEE what it just generated — on the next turn, not inside this one.
        ///
        /// ⚠️ THE SHAPE IS DELIBERATE, AND IT IS NOT "put a part on the tool message". Two reasons:
        ///
        ///   * WireFormat.ToOpenAIBody rewrites `content` into an OpenAI CONTENT ARRAY for every message carrying
        ///     parts whatever its role, and `role="tool"` with array content is REFUSED by OpenAI-compatible
        ///     backends. ToOpenAIBody now throws NotSupportedException on exactly that shape, so it cannot come
        ///     back silently.
        ///   * A follow-up user turn carrying the parts is precisely what a person attaching a file produces — the
        ///     shape the engine already handles (`ask.Parts`, earlier in this file), so there is nothing new for
        ///     any model in the estate to learn.
        ///
        /// ⚠️ GATED ON DECLARED VISION (CheckVision). When the gate is closed the agent is told PLAINLY that it
        /// cannot look at what it made, and WHICH of the two reasons applies. The FILE is written either way —
        /// card #30's path-returning behaviour is untouched; only looking back is refused.
        /// </summary>
        private async Task AttachGeneratedImagesAsync(ChatHistory history, List<string> paths,
            ILLMProxyClient proxy, string connectionId)
        {
            if (paths == null || paths.Count == 0)
                return;

            VisionCheck vision = CheckVision(proxy, connectionId);

            string what = paths.Count == 1 ? $"an image" : $"{paths.Count} images";

            if (!vision.CanSee)
            {
                // ⚠️ Plain text, honest about WHICH question went unanswered, and never an empty part or silence:
                // an agent that assumes it saw the picture describes a picture that was never shown to it.
                history.Messages.Add(new ChatMessage()
                {
                    Role = "user",
                    // ⚠️ The PATHS are named here because they are nowhere else a model can read them from: with
                    // the gate shut there is no part carrying them, and an agent told only "you cannot see it" has
                    // nothing to describe from and nothing to show a person.
                    Content = $"You generated {what} ({string.Join(", ", paths)}), but you cannot look at "
                              + $"{(paths.Count == 1 ? "it" : "them")} on this run: {vision.Reason}. The file(s) "
                              + "are on disk — describe from those names, or ask the owner to declare this "
                              + "connection's capabilities."
                });

                await ReportAsync($"Generated {what} are on disk, but this connection declares no usable vision so "
                                  + $"they are NOT attached: {vision.Reason}",
                                  string.Empty, string.Empty, false).ConfigureAwait(false);

                Logging.Info($"generate_image produced {paths.Count} image(s) but showing them was refused: "
                             + vision.Reason);

                return;
            }

            ChatMessage followUp = new ChatMessage()
            {
                Role = "user",
                Content = paths.Count == 1
                    ? "The image you just generated is attached below."
                    : $"The {paths.Count} images you just generated are attached below."
            };

            // REFERENCES ONLY — EngineImageGeneration.BuildParts sets type/path/mime and leaves the bytes out. They
            // are resolved into bytes for the NEXT model call by the same EngineAttachments.ResolveAll the rest of
            // the run uses, and cleared straight after, so this session keeps a reference and not megabytes.
            followUp.Parts.AddRange(EngineImageGeneration.BuildParts(paths));

            history.Messages.Add(followUp);

            await ReportAsync($"Attached {paths.Count} generated image(s) to this conversation so the model can see "
                              + "what it produced.",
                              string.Empty, string.Empty, true).ConfigureAwait(false);
        }

        #region Skills

        /// <summary>
        /// Read this engine's skill library, and the bodies of the skills this
        /// agent pins. A pinned skill that is not on the engine is a warning, not
        /// a failure: an agent definition moves between engines, and a missing
        /// procedure should not stop a run.
        /// </summary>
        private void LoadSkills()
        {
            try
            {
                SkillStore store = ESEngineImpl.Skills;

                if (store == null)
                    return;

                _skillLibrary = store.Library();

                foreach (string pinned in _agent.SkillIds)
                {
                    if (string.IsNullOrWhiteSpace(pinned))
                        continue;

                    string skillId = pinned.Trim();

                    Skill skill = store.Get(skillId, false);

                    if (skill == null || !skill.Valid)
                    {
                        Logging.Warn($"Agent [{_agent.Id}] pins skill [{skillId}], which this engine does not have");

                        continue;
                    }

                    _pinnedSkills.Add(skill);
                    _loadedSkills.Add(skill.Id);
                }
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to load skills for agent [{_agent.Id}]", exc);
            }
        }

        /// <summary>
        /// The engine's own tools. Built in one place so the table the worker hands
        /// the model and the checklist the console shows cannot drift apart.
        /// </summary>
        internal static Dictionary<string, ToolBinding> LocalToolBindings(bool anySkills, bool anyScripts)
        {
            Dictionary<string, ToolBinding> local = new Dictionary<string, ToolBinding>(StringComparer.OrdinalIgnoreCase);

            // ⚠️ Only the TWO skill tools depend on there being a skill library — and that dependency is
            // real, because they read it. Everything built BELOW this block is unconditional, and that is
            // a correction: this method once held these two tools alone, and an early
            // `if (!anySkills) return local;` was right then. Every acting tool added after it
            // (run_command, run_on_host, patch_on_host, dispatch_agent, wait, the four file tools) landed
            // below that return, so on an engine whose skill directory was missing or empty **every agent
            // silently lost its hands** — no shell, no estate, no dispatch — and the console offered
            // nothing to tick, which reads as a UI bug rather than as a missing engine. A shell has
            // nothing to do with skills.
            //
            // ⚠️ A tool not built here cannot be granted to anyone (the console ticks from this same
            // table), so anything added later belongs BELOW this block, never inside it.
            if (anySkills)
            {
                local[LOAD_SKILL_TOOL] = new ToolBinding()
                {
                    McpId = LOCAL_TOOL_HOST,
                    Tool = new Tool()
                    {
                        Id = LOAD_SKILL_TOOL,
                        Name = LOAD_SKILL_TOOL,
                        Description = "Read the full text of one of this engine's procedures, by skill id.",
                        Inputs = new Configuration()
                        {
                            Pairs =
                            {
                                new ConfigPair() { Key = "name", Value = "the skill id to load" }
                            }
                        }
                    }
                };

                if (anyScripts)
                {
                    local[RUN_SKILL_SCRIPT_TOOL] = new ToolBinding()
                    {
                        McpId = LOCAL_TOOL_HOST,
                        Tool = new Tool()
                        {
                            Id = RUN_SKILL_SCRIPT_TOOL,
                            Name = RUN_SKILL_SCRIPT_TOOL,
                            Description = "Run a script shipped with a skill on the engine, and return its output. Use `input` for any content the script should read (a message body, a document, a payload): `args` is split on whitespace, so it can only carry single words.",
                            Inputs = new Configuration()
                            {
                                Pairs =
                                {
                                    new ConfigPair() { Key = "skill", Value = "the skill id" },
                                    new ConfigPair() { Key = "script", Value = "the script file name" },
                                    new ConfigPair() { Key = "args", Value = "optional arguments, space separated — single words only" },
                                    new ConfigPair() { Key = "input", Value = "optional content for the script to read on stdin, preserving spaces and line breaks" }
                                }
                            }
                        }
                    };
                }
            }

            // Always built below the skill-only block. The model cannot name a connection: the
            // agent's image field, then the engine setting, chooses it at execution time.
            local[GENERATE_IMAGE_TOOL] = EngineImageGeneration.Binding();

            // ⚠️ The cap is NOT baked into this description. It is built ONCE, with no agent in scope, so a
            // number here would be a second source of truth that goes stale the moment an agent overrides
            // the engine setting — and the refusal names the real numbers per call instead. This text says
            // only that the size is capped in BYTES and that the refusal says how big.
            local[WRITE_MEMORY_TOOL] = new ToolBinding()
            {
                McpId = LOCAL_TOOL_HOST,
                Tool = new Tool()
                {
                    Id = WRITE_MEMORY_TOOL,
                    Name = WRITE_MEMORY_TOOL,
                    Description = "Replace your OWN memory file wholesale: the text you pass becomes the "
                                  + "entire file, and anything not in it is gone. There is no agent id "
                                  + "argument — it is always your own memory, and never another agent's. "
                                  + "It takes effect at the START of a FUTURE run: this thread keeps the "
                                  + "memory it began with, and changing the memory mid-run would cost a full "
                                  + "re-prefill of the history it sits at the front of. The size is capped "
                                  + "in BYTES per agent (the engine's memory cap setting, or the agent's own "
                                  + "override) and a write over the cap is refused WHOLE — never trimmed — "
                                  + "with the refusal naming the current size, the attempted size and the "
                                  + "cap. Passing empty text deletes the file. The owner can see and edit "
                                  + "the same file, and their edit WINS.",
                    Inputs = new Configuration()
                    {
                        Pairs =
                        {
                            new ConfigPair() { Key = EngineMemory.TEXT_PARAM, Value = "the WHOLE new memory, replacing what is there; empty deletes the file" }
                        }
                    }
                }
            };

            // Always built, even for an agent with no terminal granted: the console offers
            // ticks from this same table, and a tool that does not exist here cannot be
            // granted to anyone. WHO may use it is decided by the agent's tool list.
            local[RUN_COMMAND_TOOL] = new ToolBinding()
            {
                McpId = LOCAL_TOOL_HOST,
                Tool = new Tool()
                {
                    Id = RUN_COMMAND_TOOL,
                    Name = RUN_COMMAND_TOOL,
                    Description = "Run a command in a shell on the engine host and return its output. Use it to build, "
                                  + "test, inspect or operate. It runs where the repositories live; the environment is "
                                  + "stripped of secrets, and anything that would take the host down is refused. A push to "
                                  + "a branch that DEPLOYS (`main`/`master`) is refused too — it is a production release — "
                                  + "unless you hold the `terminal_push_main` grant, which is the CTO's and nobody else's. "
                                  + "A force-push is refused whatever you hold. Long output is truncated — redirect to a "
                                  + "file and read it. "
                                  + "For work that outlives one run (a long build, a deploy), pass `background: true`: it "
                                  + "returns a job handle at once and you collect it later with `wait` (process <id>), "
                                  + "reading its output file meanwhile.",
                    Inputs = new Configuration()
                    {
                        Pairs =
                        {
                            new ConfigPair() { Key = COMMAND_PARAM, Value = "the command line to run" },
                            new ConfigPair() { Key = CWD_PARAM, Value = "optional directory to run in, inside the allowed roots" },
                            new ConfigPair() { Key = INPUT_PARAM, Value = "optional content for the command to read on stdin" },
                            new ConfigPair() { Key = EngineTerminal.BACKGROUND_PARAM, Value = "`true` to start it and return at once with a job handle instead of waiting (default false)" }
                        }
                    }
                }
            };

            // Always built, like run_command: the console offers ticks from this same table, and a
            // tool that is not here cannot be granted to anyone. WHO may use it is the agent's
            // tool list — and like run_command it is never granted by the empty-list default.
            local[RUN_ON_HOST_TOOL] = new ToolBinding()
            {
                McpId = LOCAL_TOOL_HOST,
                Tool = new Tool()
                {
                    Id = RUN_ON_HOST_TOOL,
                    Name = RUN_ON_HOST_TOOL,
                    Description = "Run a command on another machine in the home estate, by host name, and return its output. "
                                  + "TWO MODES. `probe` (the default) is READ-ONLY: only read verbs are accepted (systemctl "
                                  + "status/list, journalctl, df, du, ls, cat, ss, ip, nginx -t, docker ps, dpkg -l, apt list) and no "
                                  + "shell metacharacters, so it cannot change a host. `exec` CHANGES a host — any command — but only "
                                  + "on a host the owner has opened to change, and it takes an /etc snapshot first, refuses the "
                                  + "exposed surface and the PKI outright, and requires a `verify` command when it touches a service. "
                                  + "Prefer probe; use exec when the owner has asked for a change. For work that outlives "
                                  + "one run (a long scan, a deploy), pass `background: true`: it returns a job handle at "
                                  + "once, having still taken the snapshot first, and the job's script runs the `verify` "
                                  + "after the change — collect it with `wait` (process <id>) and the log holds both parts.",
                    Inputs = new Configuration()
                    {
                        Pairs =
                        {
                            new ConfigPair() { Key = EngineEstate.HOST_PARAM, Value = "the estate host name, e.g. host-one (a name, never an address)" },
                            new ConfigPair() { Key = EngineEstate.COMMAND_PARAM, Value = "the command to run there, e.g. `systemctl is-active nginx`" },
                            new ConfigPair() { Key = EngineEstate.MODE_PARAM, Value = "`probe` (default, read-only) or `exec` (change a host the owner has opened)" },
                            new ConfigPair() { Key = EngineEstate.VERIFY_PARAM, Value = "exec only: a read-only command proving the change worked; required when the change touches a service" },
                            new ConfigPair() { Key = EngineTerminal.BACKGROUND_PARAM, Value = "`true` to start it and return a job handle instead of waiting (default false)" }
                        }
                    }
                }
            };

            local[PATCH_ON_HOST_TOOL] = new ToolBinding()
            {
                McpId = LOCAL_TOOL_HOST,
                Tool = new Tool()
                {
                    Id = PATCH_ON_HOST_TOOL,
                    Name = PATCH_ON_HOST_TOOL,
                    Description = "Change ONE piece of text in ONE file on an estate host: give the file, the exact text to replace "
                                  + "(as it appears — read it first with run_on_host probe mode) and what to put there. The text must "
                                  + "match EXACTLY ONCE, or the change is refused: no match means the file moved on, two matches means "
                                  + "you were not specific enough. It takes an /etc snapshot first, writes atomically, leaves a copy "
                                  + "beside the file, prints the diff and the undo, and reads the file back to confirm. Use it instead of "
                                  + "`sed -i` over exec, which has no such checks.",
                    Inputs = new Configuration()
                    {
                        Pairs =
                        {
                            new ConfigPair() { Key = EngineEstate.HOST_PARAM, Value = "the estate host name, e.g. host-one (a name, never an address)" },
                            new ConfigPair() { Key = EngineEstate.PATH_PARAM, Value = "the absolute path of the file to change, e.g. /etc/systemd/system/liquidsteel.service" },
                            new ConfigPair() { Key = EngineEstate.OLD_PARAM, Value = "the exact text to replace, as it appears in the file" },
                            new ConfigPair() { Key = EngineEstate.NEW_PARAM, Value = "what to put in its place (empty removes it)" }
                        }
                    }
                }
            };

            // The agent roster is the CTO's to spend: a dispatch starts a run with its own powers,
            // its own run slot and its own cost. Refusals live in EngineDispatch; who may is the
            // agent's tool list, and like run_command this is never granted by the empty-list default.
            local[DISPATCH_AGENT_TOOL] = new ToolBinding()
            {
                McpId = LOCAL_TOOL_HOST,
                Tool = new Tool()
                {
                    Id = DISPATCH_AGENT_TOOL,
                    Name = DISPATCH_AGENT_TOOL,
                    Description = "Hand a job to another agent on this engine and START it running now. "
                                  + "Give the agent id and the work as a WORK PACKAGE (goal, interface, files, "
                                  + "acceptance evidence, limits) — the dispatched agent cannot ask you anything, "
                                  + "so a vague brief comes back as a vague job. It runs as its own session and "
                                  + "this call RETURNS IMMEDIATELY with the thread id: it does NOT wait for the "
                                  + "child. Collect the report with `wait` on that thread (waiting is free and "
                                  + "does not stop the child), or read the session. A child that finishes and "
                                  + "FAILS is a result to read, not a broken tool — dispatch a replacement "
                                  + "yourself if its report says the job did not get done. Review the artefact "
                                  + "before treating its report as done.",
                    Inputs = new Configuration()
                    {
                        Pairs =
                        {
                            new ConfigPair() { Key = EngineDispatch.AGENT_PARAM, Value = "the agent id to dispatch, e.g. software-3 (must be on the dispatch list)" },
                            new ConfigPair() { Key = EngineDispatch.TASK_PARAM, Value = "the work package: goal, interface, files, acceptance evidence, limits, out of scope" }
                        }
                    }
                }
            };

            // Waiting, and collecting a run this agent started. Built here like every other tool so the
            // console can offer it as a tick, and never granted by the empty-list default — it spends the
            // caller's time and reads another agent's work, which is the owner's decision to give.
            local[WAIT_TOOL] = new ToolBinding()
            {
                McpId = LOCAL_TOOL_HOST,
                Tool = new Tool()
                {
                    Id = WAIT_TOOL,
                    Name = WAIT_TOOL,
                    Description = "Wait, then report. THREE TARGETS, give exactly one: `seconds` (1 to 600) lets the "
                                  + "clock pass; `thread` (an id a dispatch returned) waits for that run to finish "
                                  + "and returns its report; `process` (a job handle from `run_command` with "
                                  + "`background: true`) waits for that job to exit and returns its exit status and "
                                  + "output tail. Add `peek` with a thread to read its latest state WITHOUT blocking. "
                                  + "Waiting is FREE — it does not spend your run's deadline — and it never stops the "
                                  + "run or job being waited on: one still going when the wait ends is reported as "
                                  + "still running, not failed. Prefer this to sleeping in a shell or polling in a loop.",
                    Inputs = new Configuration()
                    {
                        Pairs =
                        {
                            new ConfigPair() { Key = "seconds", Value = "how long to let the clock pass, 1 to 600 (give this OR thread OR process)" },
                            new ConfigPair() { Key = "thread", Value = "the id of a run to wait for, as a dispatch returned it (give this OR seconds OR process)" },
                            new ConfigPair() { Key = "process", Value = "the job handle from a background `run_command`, to wait for that job (give this OR seconds OR thread)" },
                            new ConfigPair() { Key = "peek", Value = "`true` with a thread: read its state now instead of waiting" }
                        }
                    }
                }
            };

            // Reading and editing a checkout. Two grants, four tools: read/search for anyone who works in
            // the tree, write/patch only for the agents whose job is to change code. Not granted by the
            // empty-list default, like every other tool that acts.
            local[EngineFiles.READ_TOOL] = new ToolBinding()
            {
                McpId = LOCAL_TOOL_HOST,
                Tool = new Tool()
                {
                    Id = EngineFiles.READ_TOOL,
                    Name = EngineFiles.READ_TOOL,
                    Description = "Read a file as numbered lines, with paging. Prefer this to `cat` through "
                                  + "run_command: you get line numbers to quote and a page size you choose, instead "
                                  + "of a whole file in the conversation. Use `offset` and `limit` to read a region; "
                                  + "the result says how many lines there are and where to continue.",
                    Inputs = new Configuration()
                    {
                        Pairs =
                        {
                            new ConfigPair() { Key = "path", Value = "the file to read, relative to the roots (~/repos, /tmp) or absolute inside them" },
                            new ConfigPair() { Key = "offset", Value = "1-based line to start at (default 1)" },
                            new ConfigPair() { Key = "limit", Value = "how many lines to return (default 2000, max 4000)" }
                        }
                    }
                }
            };

            local[EngineFiles.SEARCH_TOOL] = new ToolBinding()
            {
                McpId = LOCAL_TOOL_HOST,
                Tool = new Tool()
                {
                    Id = EngineFiles.SEARCH_TOOL,
                    Name = EngineFiles.SEARCH_TOOL,
                    Description = "Search inside files (or for file names) and come back with file:line: text. "
                                  + "This is how to find where something is defined, who calls it, or which config "
                                  + "mentions it — before reading anything. `target: \"files\"` searches names "
                                  + "instead of contents; `file_glob` narrows by name (e.g. *.cs); `output_mode: "
                                  + "\"count\"` counts per file instead of listing matches.",
                    Inputs = new Configuration()
                    {
                        Pairs =
                        {
                            new ConfigPair() { Key = "pattern", Value = "the text or regex to look for" },
                            new ConfigPair() { Key = "path", Value = "where to search (default: the first root, ~/repos)" },
                            new ConfigPair() { Key = "target", Value = "`content` (default) or `files` to match names" },
                            new ConfigPair() { Key = "file_glob", Value = "only files matching this, e.g. *.cs" },
                            new ConfigPair() { Key = "output_mode", Value = "`content` (default), `files_only`, or `count`" }
                        }
                    }
                }
            };

            local[EngineFiles.WRITE_TOOL] = new ToolBinding()
            {
                McpId = LOCAL_TOOL_HOST,
                Tool = new Tool()
                {
                    Id = EngineFiles.WRITE_TOOL,
                    Name = EngineFiles.WRITE_TOOL,
                    Description = "Write a file, replacing it entirely, and create the directory if it is not "
                                  + "there. Use it for a NEW file. To change part of an existing file use "
                                  + "`patch`, which cannot lose the rest of it.",
                    Inputs = new Configuration()
                    {
                        Pairs =
                        {
                            new ConfigPair() { Key = "path", Value = "the file to write (inside the roots)" },
                            new ConfigPair() { Key = "content", Value = "the complete new contents" }
                        }
                    }
                }
            };

            local[EngineFiles.PATCH_TOOL] = new ToolBinding()
            {
                McpId = LOCAL_TOOL_HOST,
                Tool = new Tool()
                {
                    Id = EngineFiles.PATCH_TOOL,
                    Name = EngineFiles.PATCH_TOOL,
                    Description = "Change ONE piece of text in ONE file: give the exact text to replace and what "
                                  + "to put there. The text must match EXACTLY ONCE or the edit does not happen — "
                                  + "no match means the file moved on, two means you were not specific enough and the "
                                  + "wrong line was about to change. Indentation differences are tolerated on a "
                                  + "second try. Pass `replace_all` when you mean every occurrence. Use this instead "
                                  + "of `sed` over run_command; it prints what it changed.",
                    Inputs = new Configuration()
                    {
                        Pairs =
                        {
                            new ConfigPair() { Key = "path", Value = "the file to change" },
                            new ConfigPair() { Key = "old_string", Value = "the exact text to replace, as the file has it" },
                            new ConfigPair() { Key = "new_string", Value = "what to put in its place (empty removes it)" },
                            new ConfigPair() { Key = "replace_all", Value = "`true` to replace every occurrence (default false)" }
                        }
                    }
                }
            };

            return local;
        }

        /// <summary>
        /// The GRANTS, as rows for the console's checklist.
        ///
        /// ⚠️ A grant is not a tool. `file_read` covers <c>read_file</c> and <c>search_files</c>,
        /// `file_edit` covers <c>write_file</c> and <c>patch</c>, and
        /// <see cref="EngineTerminal.MAIN_PUSH_GRANT"/> is a permission that no tool answers to at all —
        /// it decides whether the terminal's branch rule refuses a push.
        ///
        /// They are listed here because **the console can only tick what
        /// <see cref="ESEngineImpl.GetToolList"/> reports**: a permission that is not offered as a row can
        /// be withheld but never given, which is what "a capability that only exists by hand-editing
        /// agents.json" means in practice. Before this, a grant appeared in the console only once it was
        /// already set — under "set but not currently offered" — so a NEW permission was invisible.
        /// </summary>
        internal static List<Tool> GrantChecklist()
        {
            return new List<Tool>()
            {
                new Tool()
                {
                    Id = EngineFiles.READ_GRANT,
                    Name = EngineFiles.READ_GRANT,
                    Description = "Read inside the agent's roots — `read_file` and `search_files`."
                },
                new Tool()
                {
                    Id = EngineFiles.EDIT_GRANT,
                    Name = EngineFiles.EDIT_GRANT,
                    Description = "Change files inside the agent's roots — `write_file` and `patch`."
                },
                new Tool()
                {
                    Id = EngineTerminal.MAIN_PUSH_GRANT,
                    Name = EngineTerminal.MAIN_PUSH_GRANT,
                    Description = "Push to a branch that DEPLOYS (`main`/`master`). A push to those branches is a "
                                  + "production release in one of these repositories, so every other agent is refused "
                                  + "outright and a person merges instead. A force push is refused for everyone."
                }
            };
        }

        /// <summary>
        /// Add the engine's own tools to the tool table, so the model sees them on
        /// the same footing as MCP tools and calls them the same way.
        /// </summary>
        private Dictionary<string, ToolBinding> WithBuiltInTools(Dictionary<string, ToolBinding> tools)
        {
            foreach (KeyValuePair<string, ToolBinding> pair in LocalToolBindings(
                _skillLibrary.Count > 0,
                _skillLibrary.Any(s => s.Scriptcount > 0)))
            {
                tools[pair.Key] = pair.Value;
            }

            return tools;
        }

        /// <summary>
        /// Everything this agent may not use. Kept so a call to one can say "not permitted"
        /// rather than "no such tool" — those two send an operator to different places.
        /// </summary>
        private HashSet<string> _withheldTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Whether THIS run's agent holds <see cref="EngineTerminal.MAIN_PUSH_GRANT"/> — permission to
        /// push to a branch that deploys.
        ///
        /// It lives here rather than being threaded through the tool call because it is a property of the
        /// RUN, resolved once from the agent's own tool list — and because the branch rule is the one
        /// terminal rule that is per agent. Every other refusal in the terminal is the same for everyone.
        /// </summary>
        private bool _allowMainPush;

        /// <summary>
        /// Drop every tool the agent is not allowed to use.
        ///
        /// An EMPTY tool list means all of them, which is what every agent had before this
        /// existed, so nothing changes for an agent nobody has ticked.
        ///
        /// ⚠️ With TEN deliberate exceptions: <see cref="RUN_COMMAND_TOOL"/>,
        /// <see cref="RUN_ON_HOST_TOOL"/>, <see cref="PATCH_ON_HOST_TOOL"/>,
        /// <see cref="DISPATCH_AGENT_TOOL"/>, <see cref="WAIT_TOOL"/>, <see cref="GENERATE_IMAGE_TOOL"/>,
        /// <see cref="WRITE_MEMORY_TOOL"/>, <see cref="EngineFiles.READ_GRANT"/>,
        /// <see cref="EngineFiles.EDIT_GRANT"/> and <see cref="EngineTerminal.MAIN_PUSH_GRANT"/> are NOT
        /// granted by that default. A shell is not like the
        /// other tools — "all of them" would hand one to every agent on the engine, including the ones
        /// that only read mail — and a shell *on the rest of the estate*, the power to rewrite a file on
        /// it, the power to start another agent and spend its run slot, the power to sit on the clock (or
        /// read another agent's run) and wait, the power to generate images, the power to write what every
        /// future run of an agent BELIEVES, the power to write inside the
        /// workspace, or **the power to publish to production by pushing a deploys branch** are that same
        /// decision one level up. All ten have to be ticked explicitly, and that is the only way any of
        /// them is granted.
        /// (`MAIN_PUSH_GRANT` is a permission rather than a tool — nothing in the table answers to it —
        /// which is why it is resolved here and read by the terminal.)
        /// </summary>
        private Dictionary<string, ToolBinding> PermittedTools(Dictionary<string, ToolBinding> tools)
        {
            _withheldTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            List<string> configured = _agent?.ToolIds?.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).ToList()
                                      ?? new List<string>();

            bool grantAll = configured.Count == 0;

            HashSet<string> allowed = new HashSet<string>(configured, StringComparer.OrdinalIgnoreCase);

            bool terminalGranted = allowed.Contains(RUN_COMMAND_TOOL);
            bool estateGranted = allowed.Contains(RUN_ON_HOST_TOOL);
            bool patchGranted = allowed.Contains(PATCH_ON_HOST_TOOL);
            bool dispatchGranted = allowed.Contains(DISPATCH_AGENT_TOOL);
            bool waitGranted = allowed.Contains(WAIT_TOOL);
            bool imageGranted = allowed.Contains(GENERATE_IMAGE_TOOL);
            bool memoryGranted = allowed.Contains(WRITE_MEMORY_TOOL);

            // A GRANT rather than a tool: nothing in the table above answers to this id, but it decides
            // whether the terminal's branch rule refuses this agent's push to main.
            _allowMainPush = allowed.Contains(EngineTerminal.MAIN_PUSH_GRANT);
            bool fileReadGranted = allowed.Contains(EngineFiles.READ_GRANT);
            bool fileEditGranted = allowed.Contains(EngineFiles.EDIT_GRANT);

            Dictionary<string, ToolBinding> kept = new Dictionary<string, ToolBinding>(StringComparer.OrdinalIgnoreCase);

            foreach (KeyValuePair<string, ToolBinding> pair in tools)
            {
                bool terminal = string.Equals(pair.Key, RUN_COMMAND_TOOL, StringComparison.OrdinalIgnoreCase);
                bool estate = string.Equals(pair.Key, RUN_ON_HOST_TOOL, StringComparison.OrdinalIgnoreCase);
                bool patch = string.Equals(pair.Key, PATCH_ON_HOST_TOOL, StringComparison.OrdinalIgnoreCase);
                bool dispatch = string.Equals(pair.Key, DISPATCH_AGENT_TOOL, StringComparison.OrdinalIgnoreCase);
                bool wait = string.Equals(pair.Key, WAIT_TOOL, StringComparison.OrdinalIgnoreCase);
                bool image = string.Equals(pair.Key, GENERATE_IMAGE_TOOL, StringComparison.OrdinalIgnoreCase);
                bool memory = string.Equals(pair.Key, WRITE_MEMORY_TOOL, StringComparison.OrdinalIgnoreCase);

                // Reading and editing are two grants over four tools: an agent that should look at code is
                // not thereby an agent that should rewrite it.
                bool reads = string.Equals(pair.Key, EngineFiles.READ_TOOL, StringComparison.OrdinalIgnoreCase)
                          || string.Equals(pair.Key, EngineFiles.SEARCH_TOOL, StringComparison.OrdinalIgnoreCase);

                bool edits = string.Equals(pair.Key, EngineFiles.WRITE_TOOL, StringComparison.OrdinalIgnoreCase)
                          || string.Equals(pair.Key, EngineFiles.PATCH_TOOL, StringComparison.OrdinalIgnoreCase);

                bool permitted = terminal ? terminalGranted
                               : estate ? estateGranted
                               : patch ? patchGranted
                               : dispatch ? dispatchGranted
                               : wait ? waitGranted
                               : image ? imageGranted
                               : memory ? memoryGranted
                               : reads ? fileReadGranted
                               : edits ? fileEditGranted
                               : grantAll || allowed.Contains(pair.Key);

                if (permitted)
                    kept[pair.Key] = pair.Value;
                else
                    _withheldTools.Add(pair.Key);
            }

            return kept;
        }

        /// <summary>
        /// Run a tool that belongs to the engine rather than to an MCP server.
        /// </summary>
        private bool ExecuteLocalTool(string toolName, Configuration inputs, CancellationToken token, out string output)
        {
            List<string> produced;

            return ExecuteLocalTool(null, toolName, inputs, token, out output, out produced);
        }

        /// <summary>
        /// Run a local tool with the client its call requires. For generate_image this is the resolved IMAGE
        /// client and connection id, never the chat proxy supplied for MCP calls.
        /// </summary>
        /// ⚠️ <paramref name="producedPaths"/> is filled ONLY by generate_image, and only with images that exist
        /// on disk now. Nothing else changes because of it: card #30's behaviour — the path returned in the text
        /// the model reads — stands exactly as it was, because WRITING the file is not gated on vision. Showing
        /// it back is.
        /// </summary>
        private bool ExecuteLocalTool(ILLMProxyClient client, string toolName, Configuration inputs,
            CancellationToken token, out string output, out List<string> producedPaths, string imageConnectionId = null)
        {
            producedPaths = new List<string>();

            if (string.Equals(toolName, GENERATE_IMAGE_TOOL, StringComparison.OrdinalIgnoreCase))
            {
                EngineImageGeneration.ImageRunResult result =
                    EngineImageGeneration.RunResult(client, imageConnectionId, inputs);

                // Every image written stays listed even when the CALL failed — a partial write is still on disk
                // and the report says where it is. Success decides whether they are attached.
                producedPaths.AddRange(result.ProducedPaths);

                output = result.Output;

                return result.Success;
            }

            // ⚠️ The cap is resolved from THIS run's agent plus the engine setting, here and not inside
            // EngineMemory: the worker holds the agent, the engine holds the setting, and the write itself
            // must not go looking for policy. The write is the engine's own WriteMemory, so the tool and
            // the owner's save cannot drift into two write paths with two caps.
            if (string.Equals(toolName, WRITE_MEMORY_TOOL, StringComparison.OrdinalIgnoreCase))
                return EngineMemory.Run(_agent?.Id, inputs,
                    AgentLimits.MemoryMaxBytes(_agent, ESEngineImpl.MemoryMaxBytesSetting()), out output);

            if (string.Equals(toolName, LOAD_SKILL_TOOL, StringComparison.OrdinalIgnoreCase))
                return LoadSkill(inputs, out output);

            if (string.Equals(toolName, RUN_SKILL_SCRIPT_TOOL, StringComparison.OrdinalIgnoreCase))
                return RunSkillScript(inputs, out output);

            if (string.Equals(toolName, WAIT_TOOL, StringComparison.OrdinalIgnoreCase))
                return EngineWait.Run(inputs, token, out output);

            if (string.Equals(toolName, RUN_COMMAND_TOOL, StringComparison.OrdinalIgnoreCase))
                return EngineTerminal.RunCommand(inputs, _allowMainPush, out output);

            if (string.Equals(toolName, RUN_ON_HOST_TOOL, StringComparison.OrdinalIgnoreCase))
                return EngineEstate.RunOnHost(inputs, out output);

            if (string.Equals(toolName, PATCH_ON_HOST_TOOL, StringComparison.OrdinalIgnoreCase))
                return EngineEstate.PatchOnHost(inputs, out output);

            if (string.Equals(toolName, DISPATCH_AGENT_TOOL, StringComparison.OrdinalIgnoreCase))
                return EngineDispatch.DispatchAgent(_agent?.Id, inputs, out output);

            if (string.Equals(toolName, EngineFiles.READ_TOOL, StringComparison.OrdinalIgnoreCase))
                return EngineFiles.ReadFile(inputs, out output);

            if (string.Equals(toolName, EngineFiles.SEARCH_TOOL, StringComparison.OrdinalIgnoreCase))
                return EngineFiles.SearchFiles(inputs, out output);

            if (string.Equals(toolName, EngineFiles.WRITE_TOOL, StringComparison.OrdinalIgnoreCase))
                return EngineFiles.WriteFile(inputs, out output);

            if (string.Equals(toolName, EngineFiles.PATCH_TOOL, StringComparison.OrdinalIgnoreCase))
                return EngineFiles.PatchFile(inputs, out output);

            output = $"No built-in tool named '{toolName}'";

            return false;
        }

        /// <summary>
        /// Whether this agent may use a skill at all.
        ///
        /// ⚠️ A PIN IS A PERMISSION, NOT AN ADVERTISEMENT. Until 2026-10-29 the agent's
        /// <c>SkillIds</c> only decided what was LISTED; both <see cref="LoadSkill"/> and
        /// <see cref="RunSkillScript"/> resolved an id straight out of the engine's store, so an agent
        /// could load — and run the scripts of — any skill that happened to sit on the box. Pruning the
        /// directory was the only control, and the seed re-installed what had been pruned on the next
        /// deploy, so a capability removed on purpose came back silently.
        ///
        /// The rule now lives where a model cannot argue with it: no grant, no skill. An agent with an
        /// empty list gets nothing, which is the honest reading of "granted none".
        /// </summary>
        private bool IsSkillGranted(string skillId)
        {
            if (string.IsNullOrWhiteSpace(skillId) || _agent?.SkillIds == null)
                return false;

            foreach (string granted in _agent.SkillIds)
                if (string.Equals((granted ?? string.Empty).Trim(), skillId, StringComparison.OrdinalIgnoreCase))
                    return true;

            return false;
        }

        /// <summary>The set this agent may use, for a refusal a model can act on.</summary>
        private string GrantedSkills()
        {
            if (_pinnedSkills == null || _pinnedSkills.Count == 0)
                return "(none — no skill is granted to this agent)";

            List<string> ids = new List<string>();
            foreach (Skill pinned in _pinnedSkills)
                ids.Add(pinned.Id);

            ids.Sort(StringComparer.OrdinalIgnoreCase);

            return string.Join(", ", ids);
        }

        private bool LoadSkill(Configuration inputs, out string output)
        {
            output = string.Empty;

            string skillId = GetInput(inputs, "name");

            if (string.IsNullOrWhiteSpace(skillId))
                skillId = GetInput(inputs, "skill");

            SkillStore store = ESEngineImpl.Skills;

            if (store == null)
            {
                output = "Skills are not available on this engine";

                return false;
            }

            if (!SkillStore.IsValidId(skillId))
            {
                output = $"Invalid skill id [{skillId}]";

                return false;
            }

            Skill skill = store.Get(skillId, false);

            if (skill == null || !skill.Valid)
            {
                output = $"No skill named '{skillId}' on this engine. Available: {AvailableSkills()}";

                return false;
            }

            if (!IsSkillGranted(skill.Id))
            {
                output = $"The skill '{skill.Id}' is not granted to this agent, so it cannot be loaded. "
                       + $"Skills this agent may use: {GrantedSkills()}";

                return false;
            }

            _loadedSkills.Add(skill.Id);

            StringBuilder sb = new StringBuilder();

            sb.AppendLine($"Skill: {skill.Name} ({skill.Id})");

            if (!string.IsNullOrWhiteSpace(skill.Description))
                sb.AppendLine(skill.Description);

            sb.AppendLine();
            sb.AppendLine(skill.Body);

            if (skill.Scripts.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Scripts shipped with this skill (run with run_skill_script):");

                foreach (SkillScript script in skill.Scripts)
                    sb.AppendLine($"- {script.Name} ({script.Language})");
            }

            output = sb.ToString();

            return true;
        }

        /// <summary>
        /// Run a script that ships with a skill.
        ///
        /// This executes code on the engine host. That is intended: engines are
        /// internal tooling, only the business writes skills, and only the
        /// business talks to an engine — so a skill's script is trusted input in a
        /// way a client-supplied payload never would be. The script is invoked
        /// through an interpreter named by its extension rather than by its
        /// executable bit, because a skill directory shipped into an image does not
        /// carry file modes.
        /// </summary>
        private bool RunSkillScript(Configuration inputs, out string output)
        {
            output = string.Empty;

            string skillId = GetInput(inputs, "skill");
            string scriptName = GetInput(inputs, "script");
            string args = GetInput(inputs, "args");

            // Content the script should read on standard input. `args` can only carry
            // single tokens — the engine splits it on whitespace before the script sees
            // it — so anything with a space, a newline or a signature block has to come
            // through here instead. Without it a skill cannot be handed a document, a
            // message body or a JSON payload at all.
            string input = GetInput(inputs, "input");
            string workingDirectory;

            SkillStore store = ESEngineImpl.Skills;

            if (store == null)
            {
                output = "Skills are not available on this engine";

                return false;
            }

            if (!SkillStore.IsValidId(skillId))
            {
                output = $"Invalid skill id [{skillId}]";

                return false;
            }

            if (!SkillStore.IsValidScriptName(scriptName))
            {
                output = $"Invalid script name [{scriptName}]";

                return false;
            }

            Skill skill = store.Get(skillId, false);

            if (skill == null || !skill.Valid)
            {
                output = $"No skill named '{skillId}' on this engine. Available: {AvailableSkills()}";

                return false;
            }

            // ⚠️ THE GRANT IS CHECKED HERE TOO, and it is the one that matters most: this handler used
            // to resolve any skill id on the engine and run its script, with no reference to the agent
            // at all — so a model that guessed an id could execute code from a skill it was never given.
            if (!IsSkillGranted(skill.Id))
            {
                output = $"The skill '{skill.Id}' is not granted to this agent, so its scripts cannot be run. "
                       + $"Skills this agent may use: {GrantedSkills()}";

                return false;
            }

            SkillScript script = skill.Scripts.FirstOrDefault(
                s => string.Equals(s.Name, scriptName, StringComparison.OrdinalIgnoreCase));

            if (script == null)
            {
                string available = skill.Scripts.Count == 0
                    ? "it ships no scripts"
                    : "it ships: " + string.Join(", ", skill.Scripts.Select(s => s.Name));

                output = $"Skill '{skillId}' has no script named '{scriptName}' — {available}";

                return false;
            }

            if (!script.Executable)
            {
                output = $"'{scriptName}' is not runnable on this engine (no interpreter for '{script.Language}')";

                return false;
            }

            workingDirectory = skill.Directory;

            // ⚠️ The command line is built from TOKENS, not from a sentence. See ScriptArguments: `args`
            // may be an argv array (exact, spaces and all), and an object-shaped `input` is a set of
            // flags rather than something to write to standard input.
            List<string> arguments = ScriptArguments.Parse(args);
            List<string> flags = ScriptArguments.FromInput(input);

            if (flags != null)
            {
                arguments.AddRange(flags);

                // It was a flag set, not content: leaving it on stdin would hand the script a second,
                // contradictory copy of its own arguments.
                input = null;
            }

            return ExecuteScriptProcess(skill.Id, _agent?.Id, workingDirectory, script, arguments, input, out output);
        }

        /// <summary>
        /// The environment variable a skill script is handed so it can say WHO is running it.
        ///
        /// ⚠️ Why this exists: the board's CLI takes its actor from `BOARD_ACTOR`, which a shell sets with a
        /// prefix (`BOARD_ACTOR=x board.py …`). `run_skill_script` builds an argv, so a prefix like that arrives
        /// as a stray token and the command fails — and without an actor the history records the CLI's default,
        /// `software-1`, whatever agent actually ran. A reserved name, set by the engine, so a credential file
        /// cannot spoof it.
        /// </summary>
        public const string AGENT_ID_ENVIRONMENT = "ES_AGENT_ID";

        private static bool ExecuteScriptProcess(string skillId, string agentId, string workingDirectory,
                                                 SkillScript script, List<string> arguments, string input,
                                                 out string output)
        {
            output = string.Empty;

            string interpreter;

            switch ((script.Language ?? "").ToLowerInvariant())
            {
                case "sh": interpreter = "/bin/sh"; break;
                case "bash": interpreter = "/bin/bash"; break;
                case "py": interpreter = "python3"; break;
                case "js": interpreter = "node"; break;
                case "ps1": interpreter = "pwsh"; break;

                default:
                    output = $"No interpreter configured for '{script.Name}' ({script.Language})";

                    return false;
            }

            string scriptPath = Path.Combine(workingDirectory, SkillStore.SCRIPTS_DIRECTORY_NAME, script.Name);

            if (!File.Exists(scriptPath))
            {
                output = $"Script file is missing: {scriptPath}";

                return false;
            }

            int timeoutSeconds = ScriptTimeoutSeconds();

            try
            {
                ProcessStartInfo start = new ProcessStartInfo()
                {
                    FileName = interpreter,
                    // Scripts may read files shipped beside them, so they run from
                    // their own skill directory.
                    WorkingDirectory = workingDirectory,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                };

                // ⚠️ Quoted token by token. ProcessStartInfo.ArgumentList does not exist on
                // netstandard2.0 (ES.Engine is that target because the same DLL runs on the Pi), so the
                // line is built here — but from TOKENS, so an argument with a space or a quote survives
                // as one argument instead of being split into two.
                start.Arguments = BuildArgumentLine(scriptPath, arguments);

                // Where this skill's configuration lives, if it has any. The PATH is set,
                // never the contents: a value in this environment would be visible to
                // `systemctl show` and could be echoed into a session transcript, which
                // is exactly what keeping it in a 0600 file avoids.
                SkillConfigStore configs = ESEngineImpl.SkillConfigs;

                // Who is running this script. Set BEFORE the credential files, which may add their own names
                // but may never set this one (SkillEnvironment.RESERVED).
                if (!string.IsNullOrWhiteSpace(agentId))
                {
                    start.Environment[AGENT_ID_ENVIRONMENT] = agentId;
                }

                if (configs != null && SkillStore.IsValidId(skillId))
                {
                    try
                    {
                        start.Environment[SkillConfigStore.SKILL_ID_ENVIRONMENT] = skillId;
                        start.Environment[SkillConfigStore.SECRETS_ENVIRONMENT] = configs.PathFor(skillId);

                        // Box-wide credentials first, then this skill's own, so a skill can override
                        // one box-wide value. Per-child only: the terminal tool builds its own
                        // environment from an allow-list, so an agent's shell still sees none of this.
                        SkillEnvironment.Apply(start.Environment, configs, skillId);
                    }
                    catch (Exception exc)
                    {
                        Logging.Warn($"Failed to pass the configuration path to [{skillId}]", exc);
                    }
                }

                using (Process process = new Process() { StartInfo = start })
                {
                    process.Start();

                    // Content in on stdin, closed immediately afterwards so a script that
                    // never reads it is not left waiting on a pipe. Written on its own
                    // task: a body larger than the pipe buffer would otherwise block here
                    // before the script had started reading, and deadlock.
                    Task feedInput = Task.Run(() =>
                    {
                        try
                        {
                            if (!string.IsNullOrEmpty(input))
                                process.StandardInput.Write(input);

                            process.StandardInput.Close();
                        }
                        catch (Exception exc)
                        {
                            // A script that exits without reading its input is normal.
                            Logging.Warn($"Failed to write input to script '{script.Name}'", exc);
                        }
                    });

                    // Read both pipes before waiting, or a script that fills one
                    // buffer blocks forever while we wait for it to exit.
                    Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                    Task<string> stderr = process.StandardError.ReadToEndAsync();

                    if (!process.WaitForExit(timeoutSeconds * 1000))
                    {
                        try
                        {
                            process.Kill();
                        }
                        catch (Exception exc)
                        {
                            Logging.Warn($"Failed to kill timed-out script [{script.Name}]", exc);
                        }

                        output = $"Script '{script.Name}' exceeded {timeoutSeconds}s and was killed";

                        return false;
                    }

                    Task.WaitAll(new Task[] { stdout, stderr, feedInput }, 5000);

                    StringBuilder result = new StringBuilder();

                    result.AppendLine($"Script {script.Name} exited with code {process.ExitCode}");

                    string outText = stdout.IsCompleted ? stdout.Result : "";
                    string errText = stderr.IsCompleted ? stderr.Result : "";

                    if (!string.IsNullOrWhiteSpace(outText))
                    {
                        result.AppendLine();
                        result.AppendLine("stdout:");
                        result.AppendLine(Truncate(outText, MAX_SCRIPT_OUTPUT));
                    }

                    if (!string.IsNullOrWhiteSpace(errText))
                    {
                        result.AppendLine();
                        result.AppendLine("stderr:");
                        result.AppendLine(Truncate(errText, MAX_SCRIPT_OUTPUT));
                    }

                    output = result.ToString();

                    return process.ExitCode == 0;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to run script '{script.Name}' from [{workingDirectory}]", exc);

                output = $"Failed to run '{script.Name}': {exc.Message}";

                return false;
            }
        }

        /// <summary>
        /// One command line from tokens, each quoted only when it has to be.
        ///
        /// The counterpart of ScriptArguments.Parse: whatever arrived as one argument must reach the
        /// script as one argument, so `--title "two words"` stays a single token.
        /// </summary>
        private static string BuildArgumentLine(string scriptPath, IEnumerable<string> arguments)
        {
            StringBuilder line = new StringBuilder(Quote(scriptPath));

            foreach (string argument in arguments)
                line.Append(' ').Append(Quote(argument));

            return line.ToString();
        }

        private static string Quote(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "\"\"";

            bool needs = value.IndexOfAny(new[] { ' ', '\t', '\n', '\r', '"' }) >= 0;

            if (!needs)
                return value;

            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        private static string Truncate(string text, int max)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= max)
                return text;

            return text.Substring(0, max) + $"\n... [truncated, {text.Length - max} more characters]";
        }

        private static int ScriptTimeoutSeconds()
        {
            try
            {
                int configured = ESEngineImpl.ConfigurationValue(ESEngineImpl.SKILL_SCRIPT_TIMEOUT, DEFAULT_SCRIPT_TIMEOUT_SECONDS);

                return configured > 0 ? configured : DEFAULT_SCRIPT_TIMEOUT_SECONDS;
            }
            catch (Exception)
            {
                return DEFAULT_SCRIPT_TIMEOUT_SECONDS;
            }
        }

        private string AvailableSkills()
        {
            if (_skillLibrary.Count == 0)
                return "(none)";

            return string.Join(", ", _skillLibrary.Select(s => s.Id));
        }

        /// <summary>
        /// Read a named input, tolerating the case a model happens to use.
        /// </summary>
        private static string GetInput(Configuration inputs, string key)
        {
            if (inputs == null || inputs.Pairs == null)
                return null;

            foreach (ConfigPair pair in inputs.Pairs)
            {
                if (pair != null && string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value;
            }

            return null;
        }

        #endregion

        #endregion

        #region Reporting
        /// <summary>
        /// Push an update to the calling client. Never throws: a closed stream
        /// must not abort the run.
        /// </summary>
        private async Task ReportAsync(string state, string context, string message, bool success,
                                       EventKind kind = EventKind.Unspecified, string toolName = null)
        {
            // Record first. A session is the log of the thread, so it must not
            // depend on a client still being attached to watch it.
            try
            {
                if (_sessionRecorder != null)
                    // The token counts ride every event: the console polls the session, so the last event
                    // written is the freshest thing it can read, and a step that learned the prompt size
                    // must carry it or the number would lag a whole step behind.
                    _sessionRecorder(state, context, message, success, _currentStep, kind, toolName,
                                     (int)_lastPromptTokens, (int)_lastCachedTokens);
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to record a session event for operation [{_info?.Operationid}]", exc);
            }

            if (_streamClosed || _progressReporter == null)
                return;

            try
            {
                await _progressReporter.WriteAsync(new OperationStatusUpdate()
                {
                    Status = new Fe.Proto.Clients.Status()
                    {
                        Messages = { state },
                        Success = success
                    },
                    Progress = new OperationProgress()
                    {
                        Agentcontext = context ?? string.Empty,
                        Agentmsg = message ?? string.Empty,
                        Info = _info,
                        State = state,
                        Step = _currentStep,
                        Kind = kind,
                        Toolname = toolName ?? string.Empty,
                        Timestamp = Proto.Utilities.Now()
                    }
                }).ConfigureAwait(false);
            }
            catch (Exception exc)
            {
                _streamClosed = true;

                Logging.Warn($"Progress stream for operation [{_info?.Operationid}] is no longer writable", exc);
            }
        }
        #endregion
    }
}
