using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ES.Proto.Engine;
using Grpc.Core;
using ProtoStatus = Fe.Proto.Clients.Status;

namespace ES.Engine.Service
{
    /// <summary>
    /// The engine's own TLS identity, as a .pem file a client can save and import.
    ///
    /// ⚠️ WHY THE ENGINE OWNS THIS. The keyring lives beside the service on ITS box (`/rt/keys`), so the
    /// engine is the only process that can read its own certificate and edit its own trust list without
    /// SSH. The console asks over gRPC and offers the bytes as a download; no page ever reads the keyring.
    ///
    /// ⚠️ PUBLIC MATERIAL ONLY. `.crt` is read and returned; `.key` is never opened by this file. A verb
    /// that could return the private key would turn "export the certificate" into "export the identity".
    ///
    /// ⚠️ THE TRUST LIST IS READ AT START-UP. <see cref="HarnessTls"/> builds the server's accepted-peer
    /// bundle once, so an add or remove returns <c>restartrequired</c> and the engine must be restarted
    /// before it takes effect. That is the one place this is weaker than SSH, and the reply says so.
    /// </summary>
    public partial class ESEngineImpl
    {
        private static readonly Regex PemBlock =
            new Regex("-----BEGIN CERTIFICATE-----.*?-----END CERTIFICATE-----",
                      RegexOptions.Singleline | RegexOptions.Compiled);

        /// <summary>Where the keyring lives. Same variable the CLI and the transport read.</summary>
        private static string KeyringRoot() =>
            Environment.GetEnvironmentVariable("HARNESS_KEY_DIR") is string dir && dir.Length > 0
                ? dir
                : "/rt/keys";

        /// <summary>
        /// Which keyring entry is THIS service. The engine's listener starts as "engine" in Program.cs;
        /// HARNESS_SERVICE overrides it for a deployment that names its instances differently.
        /// </summary>
        private static string KeyringService() =>
            Environment.GetEnvironmentVariable("HARNESS_SERVICE") is string name && name.Length > 0
                ? name
                : "engine";

        private static string ServerCertPath() => Path.Combine(KeyringRoot(), KeyringService() + ".crt");
        private static string AuthorizedPath() => Path.Combine(KeyringRoot(), KeyringService() + ".authorized");

        /// <summary>
        /// When this process started. The TLS listener builds its accepted-peer bundle once, at start-up, so a
        /// trust file newer than this instant is NOT what the listener is enforcing.
        /// </summary>
        private static readonly DateTime StartedUtc = DateTime.UtcNow;

        /// <summary>The estate TLS CA, beside the secrets the rest of the engine already uses.</summary>
        private static string TlsCaPath() => Path.Combine(SecretsRoot(), "ca", "tls-ca.crt");

        // ---------------------------------------------------------------- reading

        public override Task<TlsCertReply> GetTlsCertificate(TlsCertRequest request, ServerCallContext context)
        {
            try
            {
                TlsCertificate server = Describe(ServerCertPath());

                if (server == null)
                {
                    return Task.FromResult(new TlsCertReply
                    {
                        Status = new ProtoStatus
                        {
                            Success = false,
                            Messages = { $"no server certificate at {ServerCertPath()} — this engine is not serving TLS" }
                        }
                    });
                }

                return Task.FromResult(new TlsCertReply
                {
                    Status = new ProtoStatus { Success = true },
                    Server = server,
                    Authority = Describe(TlsCaPath())
                });
            }
            catch (Exception exc)
            {
                return Task.FromResult(new TlsCertReply
                {
                    Status = new ProtoStatus { Success = false, Messages = { "could not read the TLS certificate: " + exc.Message } }
                });
            }
        }

        public override Task<TlsTrustListReply> ListTrustedClients(TlsCertRequest request, ServerCallContext context)
        {
            try
            {
                return Task.FromResult(TrustList());
            }
            catch (Exception exc)
            {
                return Task.FromResult(new TlsTrustListReply
                {
                    Status = new ProtoStatus { Success = false, Messages = { "could not read the trust list: " + exc.Message } }
                });
            }
        }

        // ---------------------------------------------------------------- writing

        public override Task<TlsTrustListReply> AddTrustedClient(TlsTrustEntry request, ServerCallContext context)
        {
            try
            {
                string pem = request?.Pem ?? string.Empty;

                List<string> blocks = PemBlock.Matches(pem).Cast<Match>().Select(m => m.Value).ToList();

                if (blocks.Count == 0)
                    return Task.FromResult(Refuse("that is not a PEM certificate — expected a -----BEGIN CERTIFICATE----- block"));

                // Parse FIRST: a malformed block appended to the trust file would be skipped by the
                // transport at start-up, so the operator would believe a peer was trusted when it was not.
                List<X509Certificate2> incoming = new List<X509Certificate2>();

                foreach (string block in blocks)
                {
                    try
                    {
                        incoming.Add(new X509Certificate2(CertificatePem.DerFromPem(block)));
                    }
                    catch (CryptographicException)
                    {
                        return Task.FromResult(Refuse("one of the PEM blocks is not a readable certificate"));
                    }
                }

                string path = AuthorizedPath();
                string existing = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
                List<string> known = PemBlock.Matches(existing).Cast<Match>().Select(m => m.Value).ToList();

                List<string> added = new List<string>();

                foreach (X509Certificate2 cert in incoming)
                {
                    string der = Convert.ToBase64String(cert.RawData);

                    bool already = known.Any(k =>
                    {
                        try { return Convert.ToBase64String(new X509Certificate2(CertificatePem.DerFromPem(k)).RawData) == der; }
                        catch (CryptographicException) { return false; }
                    });

                    if (!already)
                    {
                        known.Add(cert.ExportCertificatePemCompat());
                        added.Add(cert.Subject);
                    }

                    cert.Dispose();
                }

                if (added.Count == 0)
                {
                    // ⚠️ NOT A SILENT SUCCESS. The file is unchanged, so saying "imported" would tell an operator a
                    // trust decision was made when nothing moved — and the next dial would still be refused with
                    // no clue why. Say what actually happened.
                    TlsTrustListReply unchanged = TrustList();
                    unchanged.Status.Messages.Add("nothing added — every certificate in that file is already in the trust list");
                    return Task.FromResult(unchanged);
                }

                StringBuilder bundle = new StringBuilder();

                foreach (string block in known)
                    bundle.AppendLine(block.Trim());

                AtomicFile.Write(path, bundle.ToString());

                TlsTrustListReply reply = TrustList();
                reply.Restartrequired = true;
                reply.Status.Messages.Add("added " + added.Count + " certificate(s); restart the engine for its TLS listener to accept them");

                return Task.FromResult(reply);
            }
            catch (Exception exc)
            {
                return Task.FromResult(new TlsTrustListReply
                {
                    Status = new ProtoStatus { Success = false, Messages = { "could not add the certificate: " + exc.Message } }
                });
            }
        }

        public override Task<TlsTrustListReply> RemoveTrustedClient(TlsTrustEntry request, ServerCallContext context)
        {
            try
            {
                string fingerprint = (request?.Fingerprint ?? string.Empty).Trim();

                if (fingerprint.Length == 0)
                    return Task.FromResult(Refuse("a fingerprint is needed to remove a peer"));

                string path = AuthorizedPath();

                if (!File.Exists(path))
                    return Task.FromResult(Refuse("this engine has no trust list to remove from"));

                List<string> kept = new List<string>();
                bool removed = false;

                foreach (Match match in PemBlock.Matches(File.ReadAllText(path)))
                {
                    try
                    {
                        using (X509Certificate2 cert = new X509Certificate2(CertificatePem.DerFromPem(match.Value)))
                        {
                            if (string.Equals(Fingerprint(cert), fingerprint, StringComparison.Ordinal))
                            {
                                removed = true;
                                continue;
                            }
                        }
                    }
                    catch (CryptographicException)
                    {
                        // An unreadable block is kept: dropping it here would be a silent edit nobody asked for.
                    }

                    kept.Add(match.Value.Trim());
                }

                if (!removed)
                    return Task.FromResult(Refuse("no peer in the trust list has fingerprint " + fingerprint));

                AtomicFile.Write(path, string.Join(Environment.NewLine, kept) + Environment.NewLine);

                TlsTrustListReply reply = TrustList();
                reply.Restartrequired = true;
                reply.Status.Messages.Add("removed " + fingerprint + "; restart the engine for its TLS listener to drop it");

                return Task.FromResult(reply);
            }
            catch (Exception exc)
            {
                return Task.FromResult(new TlsTrustListReply
                {
                    Status = new ProtoStatus { Success = false, Messages = { "could not remove the certificate: " + exc.Message } }
                });
            }
        }

        // ---------------------------------------------------------------- helpers

        private TlsTrustListReply TrustList()
        {
            TlsTrustListReply reply = new TlsTrustListReply { Status = new ProtoStatus { Success = true } };
            string path = AuthorizedPath();

            if (!File.Exists(path))
                return reply;

            // ⚠️ THE NOTICE MUST SURVIVE A PAGE RELOAD. `restartrequired` on the add/remove reply is only true for
            // that one response: navigate away and back and the page would read a plain list and say nothing,
            // while the listener is still enforcing the bundle it built at start-up. Comparing the file's write
            // time with this process's start time is the fact that stays true, and it clears itself on restart.
            reply.Restartrequired = File.GetLastWriteTimeUtc(path) > StartedUtc;

            foreach (Match match in PemBlock.Matches(File.ReadAllText(path)))
            {
                try
                {
                    using (X509Certificate2 cert = new X509Certificate2(CertificatePem.DerFromPem(match.Value)))
                        reply.Peers.Add(Describe(cert));
                }
                catch (CryptographicException)
                {
                    // The transport ignores an unparseable block too; the list shows what can be read.
                }
            }

            return reply;
        }

        private static TlsCertificate Describe(string path)
        {
            if (!File.Exists(path))
                return null;

            try
            {
                using (X509Certificate2 cert = new X509Certificate2(path))
                    return Describe(cert);
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        private static TlsCertificate Describe(X509Certificate2 cert)
        {
            return new TlsCertificate
            {
                Subject = cert.Subject,
                Commonname = CommonName(cert.Subject),
                Fingerprint = Fingerprint(cert),
                Notafterunix = new DateTimeOffset(DateTime.SpecifyKind(cert.NotAfter.ToUniversalTime(), DateTimeKind.Utc)).ToUnixTimeSeconds(),
                Isca = cert.Extensions["2.5.29.19"] is X509BasicConstraintsExtension constraints && constraints.CertificateAuthority,
                Pem = cert.ExportCertificatePemCompat()
            };
        }

        private static string CommonName(string subject)
        {
            if (string.IsNullOrEmpty(subject))
                return string.Empty;

            foreach (string part in subject.Split(','))
            {
                string trimmed = part.Trim();

                if (trimmed.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
                    return trimmed.Substring(3).Trim('"');
            }

            return string.Empty;
        }

        /// <summary>The fingerprint form the keyring and the deny list print: SHA256: + base64.</summary>
        private static string Fingerprint(X509Certificate2 cert)
        {
            using (SHA256 sha = SHA256.Create())
                return "SHA256:" + Convert.ToBase64String(sha.ComputeHash(cert.RawData)).TrimEnd('=');
        }

        private static TlsTrustListReply Refuse(string message)
        {
            return new TlsTrustListReply
            {
                Status = new ProtoStatus { Success = false, Messages = { message } }
            };
        }
    }

    /// <summary>
    /// PEM export for netstandard2.0, which predates X509Certificate2.ExportCertificatePem (net5+).
    /// </summary>
    internal static class CertificatePem
    {
        /// <summary>
        /// PEM to DER. netstandard2.0's X509Certificate2 constructor takes DER, and this project cannot
        /// take a net5+ PEM import, so the base64 body is decoded here.
        /// </summary>
        public static byte[] DerFromPem(string pem)
        {
            string body = pem ?? string.Empty;

            body = body.Replace("-----BEGIN CERTIFICATE-----", string.Empty)
                       .Replace("-----END CERTIFICATE-----", string.Empty);

            return Convert.FromBase64String(body.Trim());
        }

        public static string ExportCertificatePemCompat(this X509Certificate2 cert)
        {
            return "-----BEGIN CERTIFICATE-----\n"
                 + Convert.ToBase64String(cert.RawData, Base64FormattingOptions.InsertLineBreaks)
                 + "\n-----END CERTIFICATE-----\n";
        }
    }
}
