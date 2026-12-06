using ES.Proto.Agents;
using ES.Proto.Engine;
using Fe.Proto.Clients;
using Grpc.Net.Client;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ES.Projects
{
    public sealed class LaunchOutcome
    {
        public bool Success { get; set; }
        public string State { get; set; }
        public string Message { get; set; }
    }

    public sealed class LaunchHandle
    {
        public string ThreadId { get; }
        public Task<LaunchOutcome> Completion { get; }

        internal LaunchHandle(string threadId, Task<LaunchOutcome> completion)
        {
            ThreadId = threadId;
            Completion = completion;
        }
    }

    public interface IAgentLauncher
    {
        Task<LaunchHandle> StartAsync(string engineId, string agentId, string prompt, IReadOnlyCollection<string> tags);
    }

    /// <summary>
    /// Starts an agent thread on the engine named by the card.
    ///
    /// ⚠️ The StartAgent stream must be DRAINED, not cancelled: cancelling it orphans the engine's
    /// run (the agent keeps working with nobody listening). StartAsync reads only far enough to
    /// learn the thread id, then hands the still-open stream to a background task that carries it
    /// to the end. If the board service stops first, the stream dies with it and the run is
    /// orphaned — the engine's own deadline is the backstop, and the agent writes its own card note.
    ///
    /// ⚠️ The engine is resolved ONCE, when the run starts, and the thread id it returns is the only
    /// handle afterwards. A card re-pointed at another engine mid-run still finishes on the engine that
    /// started it — the run belongs to that engine, exactly as a continuation belongs to its session.
    /// </summary>
    public sealed class EngineLauncher : IAgentLauncher
    {
        readonly EngineClients _clients;

        public EngineLauncher(EngineClients clients)
        {
            _clients = clients;
        }

        public async Task<LaunchHandle> StartAsync(string engineId, string agentId, string prompt,
                                                   IReadOnlyCollection<string> tags)
        {
            esengine.esengineClient client = _clients.Client(engineId);

            StartAgentRequest request = new StartAgentRequest
            {
                Clientid = new ClientId { Id = "es-projects" },
                Agentid = agentId,
                Prompt = new Prompt { Id = Guid.NewGuid().ToString(), Tag = "user", Text = prompt },
                Timestamp = ES.Proto.Utilities.Now()
            };

            foreach (string tag in tags)
                request.Tags.Add(tag);

            var call = client.StartAgent(request);

            string threadId = null;

            using (var startTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            {
                try
                {
                    while (await call.ResponseStream.MoveNext(startTimeout.Token))
                    {
                        OperationStatusUpdate update = call.ResponseStream.Current;

                        if (update.Progress?.Info != null
                            && !string.IsNullOrWhiteSpace(update.Progress.Info.Operationid))
                        {
                            threadId = update.Progress.Info.Operationid;
                            break;
                        }

                        if (update.Status != null && !update.Status.Success)
                        {
                            string message = string.Join("; ", update.Status.Messages);
                            call.Dispose();
                            throw new InvalidOperationException("the engine refused the launch: " + message);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    call.Dispose();
                    throw new TimeoutException("the engine did not return a thread id within 30 seconds");
                }
            }

            if (string.IsNullOrWhiteSpace(threadId))
            {
                call.Dispose();
                throw new InvalidOperationException("the engine closed the stream without a thread id");
            }

            Task<LaunchOutcome> completion = Task.Run(async () =>
            {
                LaunchOutcome outcome = new LaunchOutcome { Success = true };

                try
                {
                    while (await call.ResponseStream.MoveNext(CancellationToken.None))
                    {
                        OperationStatusUpdate update = call.ResponseStream.Current;

                        if (update.Progress != null)
                        {
                            if (!string.IsNullOrWhiteSpace(update.Progress.State))
                                outcome.State = update.Progress.State;

                            if (!string.IsNullOrWhiteSpace(update.Progress.Agentmsg))
                                outcome.Message = update.Progress.Agentmsg;
                        }

                        if (update.Status != null)
                        {
                            // Only the LAST status is the run's outcome; earlier ones can carry
                            // success=false for a failed tool call the loop carried on from.
                            outcome.Success = update.Status.Success;
                            outcome.Message = string.Join("; ", update.Status.Messages);
                        }
                    }
                }
                catch (Exception exc)
                {
                    outcome.Success = false;
                    outcome.Message = exc.Message;
                }
                finally
                {
                    call.Dispose();
                }

                return outcome;
            });

            return new LaunchHandle(threadId, completion);
        }
    }
}
