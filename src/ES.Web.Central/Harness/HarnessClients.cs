using System;
using System.Collections.Concurrent;
using ES.Proto.Engine;
using ES.Proto.LLM;
using ES.Proto.Routine;
using Grpc.Net.Client;
using ES.Central.Ui;

namespace ES.Web.Central.Harness
{
    /// <summary>
    /// One gRPC channel per service instance, created on first use and kept for the life of the process.
    ///
    /// A channel is a connection pool with its own HTTP/2 state; building one per request would add a
    /// handshake to every click and leak sockets when a page throws.
    /// </summary>
    public sealed class ServiceClientFactory : IDisposable
    {
        private readonly ConcurrentDictionary<string, GrpcChannel> _channels =
            new ConcurrentDictionary<string, GrpcChannel>(StringComparer.Ordinal);

        /// <summary>
        /// A row with a keyed port is spoken to over TLS, presenting the console's own certificate and
        /// refusing any server whose certificate is not in the console's known list. A row without one keeps
        /// using plaintext, which is what makes the rollout per-service instead of all-at-once.
        /// </summary>
        public GrpcChannel For(ConsoleService service)
        {
            string key = service.TlsEndpoint ?? $"{service.Host}:{service.Port}";

            return _channels.GetOrAdd(key, _ =>
                service.TlsPort.HasValue && ES.Harness.Transport.HarnessTls.CanServe("console")
                    ? ES.Harness.Transport.HarnessTls.ClientChannel(service.TlsEndpoint, "console", service.Label)
                    : GrpcChannel.ForAddress($"http://{service.Host}:{service.Port}", new GrpcChannelOptions
                    {
                        MaxReceiveMessageSize = HarnessClients.MaxMessageBytes,
                        MaxSendMessageSize = HarnessClients.MaxMessageBytes
                    }));
        }

        public void Invalidate(ConsoleService service)
        {
            if (_channels.TryRemove($"{service.Host}:{service.Port}", out GrpcChannel channel))
                channel.Dispose();
        }

        public void Dispose()
        {
            foreach (GrpcChannel channel in _channels.Values)
                channel.Dispose();

            _channels.Clear();
        }
    }

    /// <summary>
    /// The clients for whichever instance is currently selected FOR EACH KIND.
    ///
    /// The property names are unchanged from the single-harness version on purpose — every existing page keeps
    /// working untouched — but each now resolves its own kind's selection, so the Proxy page and the Engine
    /// page can be looking at different boxes at the same time.
    /// </summary>
    public sealed class HarnessClients
    {
        public const int MaxMessageBytes = 32 * 1024 * 1024;

        private readonly ServiceClientFactory _factory;
        private readonly ServiceDirectory _directory;

        public HarnessOptions Options { get; }

        public HarnessClients(ServiceDirectory directory, ServiceClientFactory factory,
                              Microsoft.Extensions.Options.IOptions<HarnessOptions> options)
        {
            _directory = directory;
            _factory = factory;
            Options = options.Value;
        }

        public ConsoleService Selected(ServiceKind kind) => _directory.Active(kind);

        public esengine.esengineClient Engine => Build(_directory.Active(ServiceKind.Engine));

        public esroutine.esroutineClient Routines => BuildRoutine(_directory.Active(ServiceKind.Routine));

        public LLMRPC.LLMRPCClient LlmProxy => BuildProxy(_directory.Active(ServiceKind.LlmProxy));

        private esengine.esengineClient Build(ConsoleService service) =>
            service == null ? null : new esengine.esengineClient(_factory.For(service));

        private esroutine.esroutineClient BuildRoutine(ConsoleService service) =>
            service == null ? null : new esroutine.esroutineClient(_factory.For(service));

        private LLMRPC.LLMRPCClient BuildProxy(ConsoleService service) =>
            service == null ? null : new LLMRPC.LLMRPCClient(_factory.For(service));

        /// <summary>A channel to an arbitrary endpoint — the Services page uses this to TEST before saving.</summary>
        public GrpcChannel ChannelFor(string host, int port) =>
            GrpcChannel.ForAddress($"http://{host}:{port}", new GrpcChannelOptions
            {
                MaxReceiveMessageSize = MaxMessageBytes,
                MaxSendMessageSize = MaxMessageBytes
            });
    }
}
