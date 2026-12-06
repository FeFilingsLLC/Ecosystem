using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Proto.Engine;
using ES.Proto.Skills;
using Fe.Proto.Clients;
using Fe.Proto.TimeKeeping;

namespace ES.Web.Central.Harness
{
    /// <summary>What the engine says about one skill's configuration file and its files.</summary>
    public sealed record SkillSecretsView(string SkillId, string Path, string FileMode, string Environment,
                                          List<SkillSecretKey> Keys, List<SkillFileInfo> Files);

    public sealed record SkillSecretKey(string Key, bool IsSet);

    /// <summary>The engine's SSH user CA, as far as this console may know it.</summary>
    public sealed record CertificateAuthority(bool Available, string PublicKey, string Fingerprint, string Path, string Detail);

    /// <summary>A certificate that was just issued. The certificate is a file on the engine, not material here.</summary>
    public sealed record IssuedCertificate(string Path, string Principals, string Serial, string ValidFrom,
                                           string ValidTo, string KeyId, CertificateAuthority Authority);

    /// <summary>
    /// A skill's credentials, as the engine holds them.
    ///
    /// ⚠️ THIS IS A THIN WRAPPER ON PURPOSE. Values are write-only across the engine's own API —
    /// `GetSkillConfig` answers key NAMES and whether each is set, and no request can read a value back
    /// (engine.proto says so in as many words). The console therefore must not pretend it can show one:
    /// the page offers set, rotate and remove, and never a reveal.
    ///
    /// It also means the credentials page needs no filesystem access to the engine's box: it works over
    /// the same gRPC channel every other page uses, which is why it is identical on the Pi, in the
    /// estate container stack and in the isolated delivery.
    /// </summary>
    public sealed class SkillSecrets
    {
        private readonly HarnessClients _clients;

        public SkillSecrets(HarnessClients clients) => _clients = clients;

        public esengine.esengineClient Engine => _clients.Engine;

        public static ClientId NewClient() => new() { Id = "es-web-central" };

        public static TimeStamp Now() => new() { Unixtime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() };

        public async Task<List<SkillSummary>> ListSkillsAsync()
        {
            SkillListReply reply = await Task.Run(() => Engine.GetSkillList(
                new SkillListRequest { Clientid = NewClient(), Timestamp = Now() }));

            return reply.Status?.Success == false
                ? throw new InvalidOperationException(string.Join("; ", reply.Status.Messages))
                : reply.Skills.ToList();
        }

        public async Task<SkillSecretsView> ReadAsync(string skillId)
        {
            SkillConfigReply reply = await Task.Run(() => Engine.GetSkillConfig(
                new SkillConfigRequest
                {
                    Clientid = NewClient(), Skillid = skillId ?? string.Empty, Timestamp = Now()
                }));

            if (reply.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", reply.Status.Messages));

            return View(reply);
        }

        /// <summary>Set or replace ONE value. The engine never returns it, and the page never shows it.</summary>
        public async Task<SkillSecretsView> SetAsync(string skillId, string key, string value)
        {
            SkillConfigReply reply = await Task.Run(() => Engine.SetSkillConfig(
                new SkillConfigEntry
                {
                    Clientid = NewClient(), Skillid = skillId ?? string.Empty, Key = key, Value = value ?? string.Empty,
                    Timestamp = Now()
                }));

            if (reply.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", reply.Status.Messages));

            return View(reply);
        }

        public async Task<SkillSecretsView> DeleteAsync(string skillId, string key)
        {
            SkillConfigReply reply = await Task.Run(() => Engine.DeleteSkillConfig(
                new SkillConfigEntry
                {
                    Clientid = NewClient(), Skillid = skillId ?? string.Empty, Key = key, Timestamp = Now()
                }));

            if (reply.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", reply.Status.Messages));

            return View(reply);
        }

        /// <summary>
        /// Store key or certificate material as a file the skill can point at. The bytes go
        /// one way: what comes back is a size, a sha and the path, never the material.
        /// </summary>
        public async Task<SkillSecretsView> SetFileAsync(string skillId, string name, byte[] content)
        {
            SkillConfigReply reply = await Task.Run(() => Engine.SetSkillFile(
                new SkillFileEntry
                {
                    Clientid = NewClient(), Skillid = skillId ?? string.Empty, Name = name,
                    Content = Google.Protobuf.ByteString.CopyFrom(content ?? Array.Empty<byte>()),
                    Timestamp = Now()
                }));

            if (reply.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", reply.Status.Messages));

            return View(reply);
        }

        public async Task<SkillSecretsView> DeleteFileAsync(string skillId, string name)
        {
            SkillConfigReply reply = await Task.Run(() => Engine.DeleteSkillFile(
                new SkillFileEntry
                {
                    Clientid = NewClient(), Skillid = skillId ?? string.Empty, Name = name, Timestamp = Now()
                }));

            if (reply.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", reply.Status.Messages));

            return View(reply);
        }

        /// <summary>What the engine's SSH CA is. Reading this never creates one.</summary>
        public async Task<CertificateAuthority> AuthorityAsync()
        {
            SkillCertificateReply reply = await Task.Run(() => Engine.GetCertificateAuthority(
                new SkillConfigRequest { Clientid = NewClient(), Timestamp = Now() }));

            return Authority(reply);
        }

        /// <summary>Create the engine's SSH CA if it has none. Deliberate: nothing exists until this runs.</summary>
        public async Task<CertificateAuthority> CreateAuthorityAsync()
        {
            SkillCertificateReply reply = await Task.Run(() => Engine.CreateCertificateAuthority(
                new SkillConfigRequest { Clientid = NewClient(), Timestamp = Now() }));

            if (reply.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", reply.Status.Messages));

            return Authority(reply);
        }

        /// <summary>
        /// Sign a stored public key into a short-lived SSH user certificate. The engine writes
        /// it beside the key; this returns where, and the window sshd will enforce.
        /// </summary>
        public async Task<IssuedCertificate> IssueCertificateAsync(string skillId, string keyName,
                                                                   string principals, int ttlMinutes)
        {
            SkillCertificateRequest request = new SkillCertificateRequest
            {
                Clientid = NewClient(), Skillid = skillId ?? string.Empty, Keyname = keyName ?? string.Empty,
                Ttlminutes = ttlMinutes, Timestamp = Now()
            };

            foreach (string principal in (principals ?? string.Empty).Split(',', ';', ' '))
            {
                string clean = principal.Trim();

                if (clean.Length > 0)
                    request.Principals.Add(clean);
            }

            SkillCertificateReply reply = await Task.Run(() => Engine.IssueSshCertificate(request));

            if (reply.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", reply.Status.Messages));

            return new IssuedCertificate(reply.Path, reply.Principals, reply.Serial, reply.Validfrom,
                                         reply.Validto, reply.Keyid, Authority(reply));
        }

        private static CertificateAuthority Authority(SkillCertificateReply reply) =>
            new(reply.Authority?.Available == true, reply.Authority?.Publickey, reply.Authority?.Fingerprint,
                reply.Authority?.Path, reply.Authority?.Detail);

        private static SkillSecretsView View(SkillConfigReply reply) =>
            new(reply.Skillid, reply.Path, reply.Filemode, reply.Searchenvironment,
                reply.Keys.Select(k => new SkillSecretKey(k.Key, k.Isset)).ToList(),
                reply.Files.ToList());
    }
}
