using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using ES.Central.Ui;
using Grpc.Net.Client;

namespace ES.Engine.CenterConsole.Services
{
    /// <summary>
    /// The phone's answer to <see cref="ICentralHost"/>: everything the pages ask for, dialled straight from the
    /// device over TLS with a certificate the estate CA signed.
    ///
    /// ⚠️ THIS IS THE A2 ARCHITECTURE IN CODE. There is no console in the path and no VPN: the app presents its
    /// certificate, the service's `authorized` bundle holds the CA, and the transport decides. The proxy host adds
    /// nothing the phone cannot do itself.
    ///
    /// ⚠️ UNREACHABLE IS A STATE. `ProbeAsync` never throws; a dial that fails comes back as a
    /// <see cref="ProbeResult"/> saying so, because a phone with flippy Wi-Fi must still render its pages.
    ///
    /// Only the services surface is implemented so far — that is what the Overview page needs. The rest throw a
    /// message naming the phase, so a page wired up early fails loudly rather than silently showing nothing.
    /// </summary>
    public sealed class DeviceCentralHost : ICentralHost, IDisposable
    {
        private readonly DeviceProfileStore _profiles;
        private readonly DeviceCertificateStore _certificates;

        private readonly ConcurrentDictionary<string, GrpcChannel> _channels = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, HttpClient> _http = new(StringComparer.Ordinal);

        private X509Certificate2 _certificate;

        /// <summary>
        /// Load this profile's certificate and the CA root, before anything dials. Called at startup and on a
        /// profile switch; the transports then read fields instead of awaiting the keystore mid-render.
        /// </summary>
        public async Task PrepareAsync()
        {
            _certificate = string.IsNullOrWhiteSpace(Profile.CertificateName)
                ? null
                : await _certificates.LoadAsync(Profile.CertificateName);
        }

        public DeviceCentralHost(DeviceProfileStore profiles, DeviceCertificateStore certificates)
        {
            _profiles = profiles;
            _certificates = certificates;
        }

        private DeviceProfile Profile => _profiles.Active;

        // ---- the service directory ----

        public IReadOnlyList<ConsoleService> Services(ServiceKind kind) =>
            DeviceProfileStore.Rows(Profile, kind);

        public ConsoleService Active(ServiceKind kind) =>
            DeviceProfileStore.ActiveRow(Profile, kind);

        public void Select(ServiceKind kind, string id)
        {
            Profile.Active[kind.ToString()] = id;
            _profiles.Save();
            InvalidateRows(kind);
        }

        public void Add(ServiceKind kind, ConsoleService service)
        {
            if (string.IsNullOrWhiteSpace(service.Id))
                service.Id = Guid.NewGuid().ToString("n")[..8];

            DeviceProfileStore.Rows(Profile, kind).Add(service);
            _profiles.Save();
        }

        public void Remove(ServiceKind kind, string id)
        {
            DeviceProfileStore.Rows(Profile, kind).RemoveAll(r => r.Id == id);
            _profiles.Save();
            InvalidateRows(kind);
        }

        public void Save() => _profiles.Save();

        public void Invalidate(ConsoleService service)
        {
            string key = ChannelKey(service);

            if (_channels.TryRemove(key, out GrpcChannel channel))
                channel.Dispose();

            if (_http.TryRemove(key, out HttpClient client))
                client.Dispose();
        }

        private void InvalidateRows(ServiceKind kind)
        {
            foreach (ConsoleService row in Services(kind))
                Invalidate(row);
        }

        // ---- reachability ----

        /// <summary>
        /// Ask a service whether it is there, as its own kind. Never throws.
        ///
        /// The two HTTP kinds publish liveness at different paths (the board under /api/v1/health, the KB at
        /// /health), and the three gRPC kinds answer a Ping — asking all five the same way reports healthy services
        /// as broken, which is the confusion this exists to stop.
        /// </summary>
        public async Task<ProbeResult> ProbeAsync(ServiceKind kind, ConsoleService service)
        {
            if (service == null)
                return new ProbeResult("no row", "bad", "nothing is configured for this kind");

            try
            {
                return ServiceKinds.IsHttpKind(kind)
                    ? await ProbeHttpAsync(kind, service)
                    : await ProbeGrpcAsync(kind, service);
            }
            catch (Exception exc)
            {
                return new ProbeResult("failed", "bad", Short(exc));
            }
        }

        private async Task<ProbeResult> ProbeHttpAsync(ServiceKind kind, ConsoleService service)
        {
            HttpClient client = HttpFor(service);

            if (client == null)
                return new ProbeResult("unauthorised", "bad", "no certificate: import one on the setup screen");

            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(8));

            using HttpResponseMessage response =
                await client.GetAsync($"https://{service.Endpoint}{ServiceKinds.HealthPath(kind)}", timeout.Token);

            int code = (int)response.StatusCode;

            return response.IsSuccessStatusCode
                ? new ProbeResult("up", "ok", $"HTTP {code} on {ServiceKinds.HealthPath(kind)}")
                : new ProbeResult("refused", "bad", $"HTTP {code} on {ServiceKinds.HealthPath(kind)}");
        }

        private async Task<ProbeResult> ProbeGrpcAsync(ServiceKind kind, ConsoleService service)
        {
            GrpcChannel channel = ChannelFor(service);

            if (channel == null)
                return new ProbeResult("unauthorised", "bad", "no certificate: import one on the setup screen");

            DateTime deadline = DateTime.UtcNow.AddSeconds(8);

            try
            {
                // All three services answer the SAME PingReply (clients.proto), so the only thing that differs is
                // which stub makes the call — which is the whole point of "answered as the right KIND".
                Fe.Proto.Clients.PingRequest request = new();

                Fe.Proto.Clients.PingReply reply = kind switch
                {
                    ServiceKind.Engine => await new ES.Proto.Engine.esengine.esengineClient(channel)
                        .PingAsync(request, deadline: deadline),
                    ServiceKind.Routine => await new ES.Proto.Routine.esroutine.esroutineClient(channel)
                        .PingAsync(request, deadline: deadline),
                    _ => await new ES.Proto.LLM.LLMRPC.LLMRPCClient(channel)
                        .PingAsync(request, deadline: deadline)
                };

                string role = kind switch
                {
                    ServiceKind.Engine => "an engine",
                    ServiceKind.Routine => "a routine manager",
                    _ => "an LLM proxy"
                };

                return reply == null
                    ? new ProbeResult("no answer", "bad", $"nothing answered as {role}")
                    : new ProbeResult("up", "ok", $"answered as {role}{NameNote(reply.Name)}");
            }
            catch (Grpc.Core.RpcException exc)
            {
                return new ProbeResult(StateFor(exc.StatusCode), "bad", exc.Status.Detail ?? exc.StatusCode.ToString());
            }
        }

        /// <summary>
        /// A refusal is more useful than "down": a caller with no certificate and a caller with the wrong one are
        /// different problems, and the setup screen sends people to different places for each.
        /// </summary>
        private static string StateFor(Grpc.Core.StatusCode code) => code switch
        {
            Grpc.Core.StatusCode.PermissionDenied => "revoked",
            Grpc.Core.StatusCode.Unauthenticated => "unauthorised",
            Grpc.Core.StatusCode.Unavailable => "unreachable",
            Grpc.Core.StatusCode.DeadlineExceeded => "timeout",
            _ => "refused"
        };

        private static string NameNote(string name) =>
            string.IsNullOrWhiteSpace(name) ? " (unnamed)" : $" ({name})";

        // ---- transport ----

        private static string ChannelKey(ConsoleService service) =>
            $"{service.Host}:{service.TlsPort ?? service.Port}";

        /// <summary>
        /// A channel to this profile's service of a kind, or a refusal in words the user can act on. Used by the
        /// capability hosts (routines, skills) so none of them builds its own channel or its own trust.
        /// </summary>
        public GrpcChannel ChannelTo(ServiceKind kind, out string error)
        {
            ConsoleService service = DeviceProfileStore.ActiveRow(Profile, kind);

            if (service == null)
            {
                error = $"no {kind} in this profile — add one during setup";

                return null;
            }

            error = null;

            return ChannelFor(service);
        }

        /// <summary>
        /// A channel to an arbitrary address inside this profile's trust — a proxy service taken from the
        /// engine's catalogue, say, which may live on a box that is not one of the profile's own rows. Trust
        /// still comes from the profile's CA root and the device's certificate: there is no second way in.
        /// </summary>
        public GrpcChannel ChannelToAddress(string host, int port, out string error)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                error = "no address to dial";

                return null;
            }

            GrpcChannel channel = ChannelFor(new ConsoleService { Host = host, Port = port });

            error = channel == null ? "no CA root in this profile: paste the estate CA root during setup" : null;

            return channel;
        }

        private GrpcChannel ChannelFor(ConsoleService service)
        {
            string key = ChannelKey(service);

            if (_channels.TryGetValue(key, out GrpcChannel cached))
                return cached;

            HttpClientHandler handler = BuildHandler(out string error);

            if (handler == null)
                return null;

            GrpcChannel channel = GrpcChannel.ForAddress($"https://{service.Endpoint}", new GrpcChannelOptions
            {
                HttpHandler = handler,
                MaxReceiveMessageSize = 32 * 1024 * 1024,
                MaxSendMessageSize = 32 * 1024 * 1024
            });

            return _channels.GetOrAdd(key, channel);
        }

        private HttpClient HttpFor(ConsoleService service)
        {
            string key = ChannelKey(service);

            if (_http.TryGetValue(key, out HttpClient cached))
                return cached;

            HttpClientHandler handler = BuildHandler(out _);

            if (handler == null)
                return null;

            HttpClient client = new(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(15) };

            return _http.GetOrAdd(key, client);
        }

        /// <summary>
        /// The handler both transports use: present this device's certificate, and accept a server only if it
        /// chains to the profile's CA root.
        ///
        /// ⚠️ NAME MATCHING IS NOT USED, deliberately. The estate's services answer on LAN addresses and the CA's
        /// server certificates carry IP SANs; the console's own client pins the chain for the same reason. What
        /// this does NOT do is accept a certificate from any other authority — an unset CA root means nothing is
        /// trusted, which is the correct failure for a fresh profile.
        /// </summary>
        /// <summary>
        /// An HttpClient to <paramref name="service"/> that presents this profile's certificate and accepts the
        /// server only if it chains to the profile's CA. Every service the app dials goes through here, so trust
        /// has one definition rather than one per page.
        /// </summary>
        public HttpClient CreateHttpClient(ConsoleService service, out string error)
        {
            HttpClientHandler handler = BuildHandler(out error);

            if (handler == null)
                return null;

            return new HttpClient(handler, disposeHandler: true)
            {
                BaseAddress = new Uri($"https://{service.Host}:{service.Port}"),
                Timeout = TimeSpan.FromSeconds(30)
            };
        }

        private HttpClientHandler BuildHandler(out string error)
        {
            error = null;

            // ⚠️ Prepared ahead of time, never awaited here. Building a channel happens on a Blazor render, and a
            // blocking wait on SecureStorage from the UI thread is exactly the deadlock this avoids.
            X509Certificate2 certificate = _certificate;

            X509Certificate2 authority = ParseAuthority(Profile.CaRootPem);

            if (authority == null)
            {
                error = "no CA root in this profile: paste the estate CA root during setup";

                return null;
            }

            HttpClientHandler handler = new();

            if (certificate != null)
                handler.ClientCertificates.Add(certificate);

            handler.ServerCertificateCustomValidationCallback = (_, presented, _, _) =>
            {
                if (presented == null)
                    return false;

                using X509Certificate2 peer = presented as X509Certificate2 ?? new X509Certificate2(presented);

                using X509Chain chain = new();

                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
                chain.ChainPolicy.CustomTrustStore.Add(authority);

                return chain.Build(peer);
            };

            return handler;
        }

        private static X509Certificate2 ParseAuthority(string pem)
        {
            if (string.IsNullOrWhiteSpace(pem))
                return null;

            try
            {
                return X509Certificate2.CreateFromPem(pem);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string Short(Exception exc) =>
            (exc.GetType().Name + ": " + exc.Message).Split('\n')[0];

        public void Dispose()
        {
            foreach (GrpcChannel channel in _channels.Values)
                channel.Dispose();

            foreach (HttpClient client in _http.Values)
                client.Dispose();

            _channels.Clear();
            _http.Clear();
        }

        // ---- not on the device yet ----

        private static Exception Later(string what) =>
            new NotSupportedException($"{what} is not wired into the device host yet — the Overview page is the " +
                                      "first surface, and the rest follow per page");

        public Task<SkillSecretsSummary> GetSkillSecretsSummaryAsync() => throw Later("the skill-credentials count");

        public Task<FileListing> ListDirectoryAsync(string path) => throw Later("the file manager");
        public Task<FileOpResult> UploadFileAsync(string path, byte[] content) => throw Later("file upload");
        public Task<FileOpResult> DeleteFileAsync(string path) => throw Later("file delete");
        public Task<ImageGenerationResult> GenerateImagesAsync(ImageGenerationRequest request)
            => throw Later("direct image generation");

        public IBoardHost OpenBoard() => throw Later("the project board");
        public Task<ConnectionLocality> DescribeConnectionAsync(string connectionId) => throw Later("the LLM proxy");

        public BoardTokenStatus ReadBoardToken(string secret) => throw Later("the board token");
        public BoardTokenStatus SaveBoardToken(string secret, string token) => throw Later("the board token");
        public BoardTokenStatus ClearBoardToken(string secret) => throw Later("the board token");

        public Task<List<SkillRow>> ListSkillsAsync() => throw Later("skills");
        public Task<SkillPackageView> InspectSkillPackageAsync(byte[] package) => throw Later("skill packages");

        public Task<SkillOpResult> ImportSkillPackageAsync(byte[] package, string onConflict, string confirm)
            => throw Later("skill packages");
        public Task<SkillDetail> GetSkillAsync(string id) => throw Later("skills");
        public Task<SkillOpResult> UpdateSkillAsync(SkillDetail skill) => throw Later("skills");
        public Task<SkillOpResult> DeleteSkillAsync(string id) => throw Later("skills");
        public Task<SkillConfigView> GetSkillConfigAsync(string skillId) => throw Later("skill configuration");
        public Task<SkillOpResult> SetSkillConfigAsync(string skillId, string key, string value) => throw Later("skill configuration");
        public Task<SkillOpResult> DeleteSkillConfigAsync(string skillId, string key) => throw Later("skill configuration");

        public Task<List<SessionRow>> ListSessionsAsync(string agentId, bool includeHidden, IEnumerable<string> tags) => throw Later("sessions");
        public Task<SessionDetail> GetSessionAsync(string id) => throw Later("sessions");
        public Task<SessionOpResult> DeleteSessionAsync(string id) => throw Later("sessions");
        public Task<SessionOpResult> DeleteSessionsByTagAsync(string tag) => throw Later("sessions");
        public Task<List<TagCountRow>> ListSessionTagsAsync() => throw Later("sessions");
        public Task<SessionOpResult> SetSessionTagsAsync(string sessionId, IEnumerable<string> tags) => throw Later("sessions");
        public Task<List<AgentRow>> ListAgentsAsync() => throw Later("agents");
        public Task<AgentRow> GetAgentAsync(string agentId) => throw Later("agents");

        public IAsyncEnumerable<RunUpdate> StartAgentAsync(string agentId, string prompt,
                                                          IReadOnlyList<string> attachmentPaths, string threadId,
                                                          CancellationToken cancellationToken) => throw Later("starting a run");

        public Task<SessionOpResult> StopOperationAsync(string operationId) => throw Later("stopping a run");
    }
}
