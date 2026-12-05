using ES.Proto.Agents;
using ES.Proto.Engine;
using Fe.Core;
using Fe.Proto.Clients;
using Fe.Proto.Config;
using Fe.Proto.TimeKeeping;
using Grpc.Net.Client;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;

namespace ES.Engine.Service
{
    /// <summary>
    /// Handing a job to another agent on this engine, and how the caller collects the answer.
    ///
    /// This is how the CTO gets a team. It holds the plan, writes the work package and reviews what
    /// comes back; without this it can only do the work itself, or a person has to carry the brief
    /// to a console by hand. The run it starts is an ordinary run — its own thread, its own session,
    /// its own tool list — which is the point: the worker is judged by what it can reach, not by
    /// being told what it may do.
    ///
    /// Why a tool and not a script or a prompt: a dispatch spends money, occupies a run slot, and
    /// starts an agent with powers of its own. Those are the owner's decisions, so they are a
    /// grant — the tool is ticked per agent, never handed out by the empty-tool-list default, and
    /// the same rule as every other acting tool here.
    ///
    /// ⚠️ <b>This call does NOT wait for the child.</b> It returns as soon as the engine says the run
    /// has started, with the thread id. Waiting is the caller's decision and its own tool: a parent
    /// that blocked here would pay the child's whole wall clock out of its own run deadline, which
    /// is exactly what this replaced (measured: a 1,660s session spent 907s of it inside two
    /// synchronous dispatches). The child is not abandoned by the early return — a run belongs to
    /// the engine, not to this connection, so dropping the stream leaves it running as its own
    /// session, to be collected by thread id.
    ///
    /// The refusals, all of them in code:
    ///
    ///   * **nothing is dispatchable from an agent until the owner names it on THAT agent**
    ///     (<c>dispatchable_agent_ids</c>). The estate's rule for reachability is that nothing declared
    ///     means nothing reachable, and an agent id is no different from a host name — but the list is
    ///     the CALLER's own, so the direction of a dispatch is a property of the two agents, not of one
    ///     engine-wide config file;
    ///   * **an agent cannot dispatch itself**, which is the one dispatch that is never work;
    ///   * a name that is not on the CALLER's list is refused, whether or not some other agent may
    ///     dispatch it — so one agent's list never opens another's;
    ///   * the target must exist on this engine, and a refusal says which ones do.
    ///
    /// ⚠️ There is deliberately NO cycle guard: two agents may each name the other and dispatch each
    /// other. Dispatch chains are legitimate here — the Operations Officer hands the CTO a job, the CTO
    /// hands its team a work package — so the old flat rule (an agent that holds this tool is never
    /// dispatched) is gone. What bounds a chain is the concurrency cap and each run's own deadline; what
    /// keeps it sensible is the owner's list and the model under it.
    ///
    /// ⚠️ A child that finishes and FAILS is a RESULT, not a tool failure. This call reports that the
    /// run started; what the child then does is read from its session (or collected with `wait`),
    /// and a report saying the job did not get done is information the parent acts on — not a broken
    /// tool, and not one of the parent's three consecutive failures. Returning a child's failure as
    /// a tool error is what made the orchestrator have to guess last time.
    ///
    /// ⚠️ What this is not: a boundary against a hostile model. The child runs with the powers its
    /// own agent definition grants it, and a dispatch adds no rule the child did not already have.
    /// </summary>
    internal static class EngineDispatch
    {
        #region Constants

        public const string AGENT_PARAM = "agent";
        public const string TASK_PARAM = "task";

        /// <summary>
        /// How long this call waits for the run to be ACCEPTED — its first status — before giving up.
        ///
        /// ⚠️ This is NOT a wait for the child to finish, and it is deliberately short. It exists only
        /// so a wedged engine cannot hang the caller's step; the child's own run deadline is what
        /// bounds the work. (The old DISPATCHTIMEOUTSECONDS key, a 600s wait for the run to complete,
        /// is no longer read — nothing waits for a child inside a dispatch any more.)
        /// </summary>
        const string START_TIMEOUT_SETTING = "DISPATCHSTARTTIMEOUTSECONDS";

        /// <summary>Where this engine's own RPC answers. Same default the routine handler uses.</summary>
        const string URL_SETTING = "ENGINEURL";

        const string DEFAULT_ENGINE_URL = "http://127.0.0.1:9797";

        const int DEFAULT_START_TIMEOUT_SECONDS = 60;

        /// <summary>Marks a dispatched thread, so a session list shows where a run came from.</summary>
        const string DISPATCHED_TAG = "dispatched";

        #endregion

        #region Entry

        /// <summary>
        /// Start <paramref name="callerAgentId"/>'s work on another agent and return at once with the
        /// thread id. Never waits for the child.
        /// </summary>
        internal static bool DispatchAgent(string callerAgentId, Configuration inputs, out string output)
        {
            output = string.Empty;

            string target = ReadValue(inputs, AGENT_PARAM);
            string task = ReadValue(inputs, TASK_PARAM);

            // The rule is per agent, so it is the CALLER's own list that decides — not one list for the
            // whole engine. Both sides are read here and handed to the pure rule below, which is what
            // keeps every refusal testable without a running engine.
            Agent caller = string.IsNullOrWhiteSpace(callerAgentId) ? null : ESEngineImpl.FindAgent(callerAgentId);
            Agent agent = string.IsNullOrWhiteSpace(target) ? null : ESEngineImpl.FindAgent(target);

            string refusal = RefuseDispatch(callerAgentId, target, task, caller, agent);

            if (refusal != null)
            {
                Logging.Warn($"Refused a dispatch from [{callerAgentId}] to [{target}]: {refusal}");

                output = $"Refused: {refusal}";

                return false;
            }

            DispatchOutcome outcome = StartRun(target.Trim(), task, callerAgentId);

            Logging.Info($"Dispatch [{callerAgentId}] -> [{target}] thread [{outcome.ThreadId}] "
                         + $"started={outcome.Started} {outcome.ElapsedSeconds:0.0}s");

            output = outcome.Report;

            // A dispatch that was ACCEPTED is not a failure, even though the child has not finished:
            // the caller collects it later, and a child that then fails is a result to read. Only a
            // dispatch the engine declined to start is a failure here.
            return outcome.Started;
        }

        #endregion

        #region Rules

        /// <summary>
        /// Why this dispatch must not happen, or null.
        ///
        /// Separate from the call itself so the whole rule set is testable without a running engine —
        /// the things that must be refused are the parts worth pinning, and a rule that only holds
        /// when a live agent happens to exist is not pinned at all.
        /// </summary>
        internal static string RefuseDispatch(string callerAgentId, string target, string task,
            Agent caller, Agent agent)
        {
            if (string.IsNullOrWhiteSpace(target))
                return $"'{AGENT_PARAM}' is required: name the agent to dispatch"
                       + (caller != null && caller.DispatchableAgentIds.Count > 0
                            ? $" — one of {string.Join(", ", caller.DispatchableAgentIds)}"
                            : string.Empty);

            if (string.IsNullOrWhiteSpace(task))
                return $"'{TASK_PARAM}' is required: give the agent the work, as a work package it can "
                       + "execute without asking you anything";

            if (caller == null)
                return $"no agent named [{callerAgentId}] on this engine, so there is no dispatch list to read";

            if (caller.DispatchableAgentIds.Count == 0)
                return $"[{caller.Id}] may dispatch nobody yet. Name the agents it may dispatch in its own "
                       + "Dispatchable agents list in the console — nothing declared means nothing reachable";

            if (string.Equals(target.Trim(), callerAgentId, StringComparison.OrdinalIgnoreCase))
                return "an agent cannot dispatch itself. Do the work, or dispatch a different agent";

            if (!caller.DispatchableAgentIds.Contains(target.Trim(), StringComparer.OrdinalIgnoreCase))
                return $"[{target.Trim()}] is not on [{caller.Id}]'s dispatch list. It may dispatch: "
                       + $"{string.Join(", ", caller.DispatchableAgentIds)}";

            if (agent == null)
                return $"no agent named [{target.Trim()}] on this engine. Known agents: "
                       + $"{(ESEngineImpl.AgentIds().Count > 0 ? string.Join(", ", ESEngineImpl.AgentIds()) : "none")}";

            return null;
        }

        #endregion

        #region The run

        /// <summary>
        /// Start the child run on this engine's own RPC and return as soon as it is accepted.
        ///
        /// Deliberately the same door a routine uses: a dispatched run is an ordinary run, so it is
        /// recorded, resumable and stoppable exactly like one a person started.
        ///
        /// ⚠️ Only the FIRST status is read. Everything after it belongs to the child's own session,
        /// which the caller reads by thread id — and dropping the stream here does NOT stop the child:
        /// the run belongs to the engine, not to this connection (see the note in the StartAgent
        /// handler). The first status is also the answer to "did this run start at all?", which is
        /// what distinguishes an accepted dispatch from one the engine refused (at its concurrency
        /// limit, or a target that vanished between the check and the call).
        /// </summary>
        private static DispatchOutcome StartRun(string target, string task, string callerAgentId)
        {
            DispatchOutcome outcome = new DispatchOutcome();

            string url = ESEngineImpl.ConfigurationValue(URL_SETTING, DEFAULT_ENGINE_URL);
            int startTimeoutSeconds = ESEngineImpl.ConfigurationValue(START_TIMEOUT_SETTING, DEFAULT_START_TIMEOUT_SECONDS);

            Stopwatch clock = Stopwatch.StartNew();

            try
            {
                using (GrpcChannel channel = GrpcChannel.ForAddress(url))
                {
                    esengine.esengineClient client = new esengine.esengineClient(channel);

                    StartAgentRequest request = new StartAgentRequest()
                    {
                        Clientid = new ClientId() { Id = $"EngineDispatch_{Guid.NewGuid()}" },
                        Agentid = target,
                        Prompt = new Prompt()
                        {
                            Id = Guid.NewGuid().ToString(),
                            Tag = "user",
                            Text = task
                        },
                        Timestamp = new TimeStamp() { Unixtime = (ulong)DateTime.UtcNow.Ticks }
                    };

                    // Tags only apply to a new thread, which this always is. They carry no authority —
                    // they are how a person reading the session list sees where a run came from.
                    request.Tags.Add(DISPATCHED_TAG);

                    if (!string.IsNullOrWhiteSpace(callerAgentId))
                        request.Tags.Add($"by:{callerAgentId}");

                    using (CancellationTokenSource cancel = new CancellationTokenSource(TimeSpan.FromSeconds(startTimeoutSeconds)))
                    using (var stream = client.StartAgent(request, cancellationToken: cancel.Token))
                    {
                        // One frame is the whole answer. A run that starts reports Success=true from
                        // the worker before it does anything; every refusal the engine makes writes
                        // exactly one frame and returns. So the first status decides it, and reading
                        // further would be waiting again.
                        if (stream.ResponseStream.MoveNext(cancel.Token).GetAwaiter().GetResult())
                        {
                            OperationStatusUpdate update = stream.ResponseStream.Current;

                            if (update.Progress != null && update.Progress.Info != null)
                                outcome.ThreadId = update.Progress.Info.Operationid;

                            outcome.Message = update.Status == null ? string.Empty : string.Join("; ", update.Status.Messages);

                            // Accepted means: the engine said so AND it named the thread. A run with no
                            // id cannot be collected, so it is not a usable dispatch whatever the status
                            // claims — say so rather than handing back a handle that points at nothing.
                            bool accepted = update.Status != null && update.Status.Success;

                            if (accepted && string.IsNullOrWhiteSpace(outcome.ThreadId))
                            {
                                accepted = false;

                                outcome.Message = "the engine reported the run as started but named no thread id, "
                                                  + "so there is nothing to collect it by";
                            }

                            outcome.Started = accepted;
                        }
                        else
                        {
                            outcome.Message = "the engine closed the dispatch without reporting a status";
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The stream was cut before the first status arrived. The child is NOT stopped by
                // that — if the engine got as far as minting a thread it is still running — so this
                // says what happened rather than calling the work failed.
                outcome.Message = $"the engine did not report the run as started within {startTimeoutSeconds}s. "
                                  + "It may still be running: check the sessions list for a thread tagged "
                                  + $"[{DISPATCHED_TAG}] for [{target}] before dispatching again";
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to dispatch [{target}]", exc);

                outcome.Message = exc.Message;
            }

            clock.Stop();

            outcome.ElapsedSeconds = clock.Elapsed.TotalSeconds;
            outcome.Target = target;
            outcome.Report = BuildReport(outcome);

            return outcome;
        }

        /// <summary>
        /// What the caller is told after a dispatch. Pure, so the two shapes — started, and not
        /// started — are pinned by a test rather than inferred from a live engine.
        /// </summary>
        internal static string BuildReport(DispatchOutcome outcome)
        {
            StringBuilder report = new StringBuilder();

            if (outcome.Started)
            {
                report.AppendLine($"Dispatched [{outcome.Target}] on thread [{outcome.ThreadId}] — started, and still running.");
                report.AppendLine();
                report.AppendLine("It runs as its own session and has NOT been waited for: collect it with `wait` on thread "
                                  + $"[{outcome.ThreadId}], which returns its report when it finishes and does not stop it. "
                                  + "The full record is the session for that thread.");
                report.AppendLine();
                report.AppendLine("(A child that finishes and FAILS is a result to read, not a broken tool — dispatch a "
                                  + "replacement yourself if its report says the job did not get done. Verify the artefact "
                                  + "— the diff, the file, the run, the journal line — before treating its report as done.)");

                return report.ToString().TrimEnd();
            }

            string why = string.IsNullOrWhiteSpace(outcome.Message) ? "the engine gave no reason" : outcome.Message;

            report.AppendLine($"Dispatch to [{outcome.Target}] did not start a run: {why}");

            if (!string.IsNullOrWhiteSpace(outcome.ThreadId))
                report.AppendLine($"The engine named thread [{outcome.ThreadId}] anyway — read it if you need its history.");

            return report.ToString().TrimEnd();
        }

        #endregion

        #region Helpers

        private static string ReadValue(Configuration config, string key)
        {
            if (config == null || string.IsNullOrWhiteSpace(key))
                return string.Empty;

            foreach (ConfigPair pair in config.Pairs)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value;
            }

            return string.Empty;
        }

        #endregion
    }

    /// <summary>
    /// What one dispatch produced. ThreadId is the handle to collect or continue the run.
    /// </summary>
    internal class DispatchOutcome
    {
        public string Target { get; set; }

        /// <summary>The thread id of the started run, or the id the engine named when it refused.</summary>
        public string ThreadId { get; set; }

        /// <summary>Why a run did not start, or the engine's first message.</summary>
        public string Message { get; set; }

        /// <summary>True when the engine accepted the run and named its thread. Not "finished".</summary>
        public bool Started { get; set; }

        public double ElapsedSeconds { get; set; }
        public string Report { get; set; }
    }
}
