using System;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using ES.Proto;
using Fe.Proto.Clients;
using Grpc.Net.Client;
using ES.Central.Ui;

namespace ES.Web.Central.Harness
{
    /// <summary>
    /// One way to ask "is this service there?", shared by /services and the overview.
    ///
    /// The console talks to five kinds of service and they do not all answer the same protocol:
    /// the board and the KB are HTTP+JSON, the rest are gRPC with a Ping. Probing them uniformly
    /// would report two healthy services as broken, which is exactly the confusion this file
    /// exists to stop — the previous overview hardcoded the three gRPC ones by their LOCAL
    /// addresses, so a console driving a remote engine reported on nothing it was actually using.
    ///
    /// The address always comes from a <see cref="ConsoleService"/> row: the mesh is whatever the
    /// directory says, never what this process happens to have configured for itself.
    /// </summary>
    public static class ServiceProbe
    {
        /// <summary>These two speak HTTP+JSON, not gRPC — a Ping RPC would always fail.</summary>
        public static bool IsHttpKind(ServiceKind kind) => ServiceKinds.IsHttpKind(kind);

        /// <summary>
        /// Each HTTP service publishes its liveness check at its own path: the board under
        /// /api/v1/health, the KB at /health. Probing the board at /health returned 404 and the
        /// overview reported a perfectly healthy board as refused — the path is part of the contract,
        /// so it belongs here beside the kind and not as a guess in a page.
        /// </summary>
        public static string HealthPath(ServiceKind kind) => ServiceKinds.HealthPath(kind);

        public static string KindTitle(ServiceKind kind) => ServiceKinds.Title(kind);

        public static async Task<ProbeResult> ProbeAsync(HarnessClients clients, ServiceKind kind,
                                                         ConsoleService service, int timeoutSeconds = 8)
        {
            try
            {
                if (IsHttpKind(kind))
                {
                    using HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };

                    HttpResponseMessage response =
                        await http.GetAsync($"http://{service.Host}:{service.Port}{HealthPath(kind)}");

                    return response.IsSuccessStatusCode
                        ? new ProbeResult("up", "ok", $"HTTP {(int)response.StatusCode} on {HealthPath(kind)}")
                        : new ProbeResult("refused", "bad", $"HTTP {(int)response.StatusCode} on {HealthPath(kind)}");
                }

                using GrpcChannel channel = clients.ChannelFor(service.Host, service.Port);
                PingReply reply;

                switch (kind)
                {
                    case ServiceKind.Engine:
                        reply = await new ES.Proto.Engine.esengine.esengineClient(channel)
                            .PingAsync(new PingRequest(), deadline: DateTime.UtcNow.AddSeconds(timeoutSeconds));
                        break;

                    case ServiceKind.Routine:
                        reply = await new ES.Proto.Routine.esroutine.esroutineClient(channel)
                            .PingAsync(new PingRequest(), deadline: DateTime.UtcNow.AddSeconds(timeoutSeconds));
                        break;

                    default:
                        reply = await new ES.Proto.LLM.LLMRPC.LLMRPCClient(channel)
                            .PingAsync(new PingRequest(), deadline: DateTime.UtcNow.AddSeconds(timeoutSeconds));
                        break;
                }

                bool ok = reply?.Status?.Success == true;

                return new ProbeResult(
                    ok ? "up" : "refused",
                    ok ? "ok" : "bad",
                    ok ? "answered as a " + KindTitle(kind).ToLowerInvariant().TrimEnd('s')
                       : string.Join(" ", reply?.Status?.Messages ?? Enumerable.Empty<string>()));
            }
            catch (Exception exc)
            {
                return new ProbeResult("down", "bad", (exc.GetType().Name + ": " + exc.Message).Split('\n')[0]);
            }
        }
    }
}
