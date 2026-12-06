using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Central.Ui;
using ES.Proto.Engine;
using Fe.Proto.Clients;
using ProtoTls = ES.Proto.Engine.TlsCertificate;

namespace ES.Engine.CenterConsole.Services
{
    /// <summary>
    /// The phone's answer to <see cref="IEngineTlsHost"/>: the engine's TLS certificate and trust list,
    /// dialled straight from the device over TLS.
    ///
    /// ⚠️ IT MIRRORS THE WEB HOST ONE-FOR-ONE, deliberately. The engine's rules about what a caller may do
    /// stay in one place PER HOST rather than being re-derived in a page. The page cannot tell the two apart.
    /// </summary>
    public sealed class DeviceEngineTlsHost : IEngineTlsHost
    {
        private readonly DeviceCentralHost _central;

        public DeviceEngineTlsHost(DeviceCentralHost central) => _central = central;

        private static ClientId NewClient() => new() { Id = "centerconsole" };

        private esengine.esengineClient Engine()
        {
            Grpc.Net.Client.GrpcChannel channel = _central.ChannelTo(ServiceKind.Engine, out string error);

            if (channel == null)
                throw new InvalidOperationException(error);

            return new esengine.esengineClient(channel);
        }

        public async Task<EngineTlsIdentity> GetAsync()
        {
            esengine.esengineClient engine = Engine();

            TlsCertReply reply = await Task.Run(() => engine.GetTlsCertificate(
                new TlsCertRequest { Clientid = NewClient() }));

            Require(reply?.Status, "read the TLS certificate");

            return new EngineTlsIdentity(View(reply.Server), View(reply.Authority), reply.Restartrequired);
        }

        public async Task<EngineTrustList> ListAsync()
        {
            esengine.esengineClient engine = Engine();

            TlsTrustListReply reply = await Task.Run(() => engine.ListTrustedClients(
                new TlsCertRequest { Clientid = NewClient() }));

            Require(reply?.Status, "read the trusted clients");

            return View(reply);
        }

        public async Task<EngineTrustList> AddAsync(string pem)
        {
            if (string.IsNullOrWhiteSpace(pem))
                throw new InvalidOperationException("a PEM certificate is needed");

            esengine.esengineClient engine = Engine();

            TlsTrustListReply reply = await Task.Run(() => engine.AddTrustedClient(
                new TlsTrustEntry { Clientid = NewClient(), Pem = pem }));

            Require(reply?.Status, "add the certificate");

            return View(reply);
        }

        public async Task<EngineTrustList> RemoveAsync(string fingerprint)
        {
            if (string.IsNullOrWhiteSpace(fingerprint))
                throw new InvalidOperationException("a fingerprint is needed");

            esengine.esengineClient engine = Engine();

            TlsTrustListReply reply = await Task.Run(() => engine.RemoveTrustedClient(
                new TlsTrustEntry { Clientid = NewClient(), Fingerprint = fingerprint }));

            Require(reply?.Status, "remove the certificate");

            return View(reply);
        }

        private static void Require(Status status, string what)
        {
            if (status == null)
                throw new InvalidOperationException($"{what}: the engine returned nothing");

            if (!status.Success)
                throw new InvalidOperationException($"{what}: " + string.Join("; ", status.Messages));
        }

        private static EngineTlsCertificate View(ProtoTls cert) =>
            cert == null
                ? null
                : new EngineTlsCertificate(cert.Subject, cert.Commonname, cert.Fingerprint,
                                           DateTimeOffset.FromUnixTimeSeconds(cert.Notafterunix).UtcDateTime,
                                           cert.Isca, cert.Pem);

        private static EngineTrustList View(TlsTrustListReply reply) =>
            new(reply.Peers.Select(View).Where(p => p != null).ToList(),
                reply.Restartrequired,
                string.Join("; ", reply.Status?.Messages ?? Enumerable.Empty<string>()));
    }
}
