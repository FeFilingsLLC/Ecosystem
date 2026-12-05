using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Central.Ui;
using ES.Proto.Engine;
using Fe.Proto.Clients;
using ProtoTls = ES.Proto.Engine.TlsCertificate;

namespace ES.Web.Central.Harness
{
    /// <summary>
    /// The web console's answer to <see cref="IEngineTlsHost"/>: the engine's TLS certificate and trust list.
    ///
    /// ⚠️ NOTHING HERE TOUCHES A FILE. The keyring lives on the engine's box, so every read and write is a
    /// gRPC call. The same host works against a Pi, a container, or a delivery bundle.
    /// </summary>
    public sealed class ServerEngineTlsHost : IEngineTlsHost
    {
        private readonly HarnessClients _clients;

        public ServerEngineTlsHost(HarnessClients clients) => _clients = clients;

        private static ClientId NewClient() => new() { Id = "es-web-central" };

        public async Task<EngineTlsIdentity> GetAsync()
        {
            TlsCertReply reply = await Task.Run(() => _clients.Engine.GetTlsCertificate(
                new TlsCertRequest { Clientid = NewClient() }));

            Require(reply?.Status, "read the TLS certificate");

            return new EngineTlsIdentity(View(reply.Server), View(reply.Authority), reply.Restartrequired);
        }

        public async Task<EngineTrustList> ListAsync()
        {
            TlsTrustListReply reply = await Task.Run(() => _clients.Engine.ListTrustedClients(
                new TlsCertRequest { Clientid = NewClient() }));

            Require(reply?.Status, "read the trusted clients");

            return View(reply);
        }

        public async Task<EngineTrustList> AddAsync(string pem)
        {
            if (string.IsNullOrWhiteSpace(pem))
                throw new InvalidOperationException("a PEM certificate is needed");

            TlsTrustListReply reply = await Task.Run(() => _clients.Engine.AddTrustedClient(
                new TlsTrustEntry { Clientid = NewClient(), Pem = pem }));

            Require(reply?.Status, "add the certificate");

            return View(reply);
        }

        public async Task<EngineTrustList> RemoveAsync(string fingerprint)
        {
            if (string.IsNullOrWhiteSpace(fingerprint))
                throw new InvalidOperationException("a fingerprint is needed");

            TlsTrustListReply reply = await Task.Run(() => _clients.Engine.RemoveTrustedClient(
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
