using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Central.Ui;
using ES.Proto.Engine;
using ES.Proto.Skills;
using Fe.Proto.Clients;
using Fe.Proto.TimeKeeping;

namespace ES.Engine.CenterConsole.Services
{
    /// <summary>
    /// The phone's answer to <see cref="ICredentialsHost"/>: the engine's skill credentials and its certificate
    /// authority, dialled straight from the device over TLS.
    ///
    /// ⚠️ IT MIRRORS THE WEB HOST ONE-FOR-ONE, deliberately, for the same reason the KB host does: the engine's
    /// rules about what a caller may do stay in one place PER HOST rather than being re-derived in a page. The
    /// page cannot tell the two apart, which is the point.
    ///
    /// ⚠️ VALUES ARE WRITE-ONLY. Nothing here reads a value back — the engine does not offer one — so the page's
    /// vocabulary is set / rotate / remove on both hosts.
    /// </summary>
    public sealed class DeviceCredentialsHost : ICredentialsHost
    {
        private readonly DeviceCentralHost _central;

        public DeviceCredentialsHost(DeviceCentralHost central) => _central = central;

        private static ClientId NewClient() => new() { Id = "centerconsole" };

        private static TimeStamp Now() => new() { Unixtime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() };

        /// <summary>The engine's stub, or a refusal in words the page can show.</summary>
        private esengine.esengineClient Engine()
        {
            Grpc.Net.Client.GrpcChannel channel = _central.ChannelTo(ServiceKind.Engine, out string error);

            if (channel == null)
                throw new InvalidOperationException(error);

            return new esengine.esengineClient(channel);
        }

        public async Task<List<SkillCredentialRow>> SkillsAsync()
        {
            esengine.esengineClient engine = Engine();

            SkillListReply list = await Task.Run(() => engine.GetSkillList(
                new SkillListRequest { Clientid = NewClient(), Timestamp = Now() }));

            Require(list?.Status, "list the skills");

            var rows = new List<SkillCredentialRow>
            {
                new(CredentialSkills.BoxWide, await CountAsync(CredentialSkills.BoxWide),
                    "Box-wide — loaded into every skill's environment")
            };

            foreach (SkillSummary skill in list?.Skills ?? Enumerable.Empty<SkillSummary>())
                rows.Add(new SkillCredentialRow(skill.Id, await CountAsync(skill.Id),
                                                $"{skill.Name} — {skill.Description}"));

            return rows;
        }

        private async Task<int> CountAsync(string skillId)
        {
            try
            {
                return (await ReadAsync(skillId)).Keys.Count;
            }
            catch
            {
                // A skill whose config cannot be read holds no credentials as far as this page is concerned;
                // the row still appears, so the skill is not silently missing.
                return 0;
            }
        }

        public async Task<SkillCredentials> ReadAsync(string skillId)
        {
            esengine.esengineClient engine = Engine();

            SkillConfigReply reply = await Task.Run(() => engine.GetSkillConfig(
                new SkillConfigRequest { Clientid = NewClient(), Skillid = skillId ?? string.Empty, Timestamp = Now() }));

            Require(reply?.Status, $"read {skillId}");

            return View(reply);
        }

        public async Task<SkillCredentials> SetAsync(string skillId, string key, string value)
        {
            esengine.esengineClient engine = Engine();

            SkillConfigReply reply = await Task.Run(() => engine.SetSkillConfig(new SkillConfigEntry
            {
                Clientid = NewClient(), Skillid = skillId ?? string.Empty, Key = key,
                Value = value ?? string.Empty, Timestamp = Now()
            }));

            Require(reply?.Status, $"set {key}");

            return View(reply);
        }

        public async Task<SkillCredentials> DeleteAsync(string skillId, string key)
        {
            esengine.esengineClient engine = Engine();

            SkillConfigReply reply = await Task.Run(() => engine.DeleteSkillConfig(new SkillConfigEntry
            {
                Clientid = NewClient(), Skillid = skillId ?? string.Empty, Key = key, Timestamp = Now()
            }));

            Require(reply?.Status, $"remove {key}");

            return View(reply);
        }

        public async Task<SkillCredentials> UploadFileAsync(string skillId, string name, byte[] content)
        {
            esengine.esengineClient engine = Engine();

            SkillConfigReply reply = await Task.Run(() => engine.SetSkillFile(new SkillFileEntry
            {
                Clientid = NewClient(), Skillid = skillId ?? string.Empty, Name = name,
                Content = Google.Protobuf.ByteString.CopyFrom(content ?? Array.Empty<byte>()), Timestamp = Now()
            }));

            Require(reply?.Status, $"store {name}");

            return View(reply);
        }

        public async Task<SkillCredentials> DeleteFileAsync(string skillId, string name)
        {
            esengine.esengineClient engine = Engine();

            SkillConfigReply reply = await Task.Run(() => engine.DeleteSkillFile(new SkillFileEntry
            {
                Clientid = NewClient(), Skillid = skillId ?? string.Empty, Name = name, Timestamp = Now()
            }));

            Require(reply?.Status, $"remove {name}");

            return View(reply);
        }

        public async Task<EngineCertificateAuthority> AuthorityAsync()
        {
            esengine.esengineClient engine = Engine();

            SkillCertificateReply reply = await Task.Run(() => engine.GetCertificateAuthority(
                new SkillConfigRequest { Clientid = NewClient(), Timestamp = Now() }));

            return Authority(reply);
        }

        public async Task<EngineCertificateAuthority> CreateAuthorityAsync()
        {
            esengine.esengineClient engine = Engine();

            SkillCertificateReply reply = await Task.Run(() => engine.CreateCertificateAuthority(
                new SkillConfigRequest { Clientid = NewClient(), Timestamp = Now() }));

            Require(reply?.Status, "create the authority");

            return Authority(reply);
        }

        public async Task<IssuedSshCertificate> IssueSshAsync(string skillId, string keyName, string principals,
                                                              int ttlMinutes)
        {
            esengine.esengineClient engine = Engine();

            var request = new SkillCertificateRequest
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

            SkillCertificateReply reply = await Task.Run(() => engine.IssueSshCertificate(request));

            Require(reply?.Status, "issue the certificate");

            // ⚠️ Principals comes back as ONE string, not a repeated field, so it is split rather than ToList()'d.
            return new IssuedSshCertificate(reply.Path,
                                            (reply.Principals ?? string.Empty)
                                                .Split(',', ';', ' ')
                                                .Select(p => p.Trim())
                                                .Where(p => p.Length > 0)
                                                .ToList(),
                                            reply.Serial, reply.Validfrom, reply.Validto, reply.Keyid,
                                            Authority(reply));
        }

        public async Task<IssuedDeviceCertificate> IssueDeviceAsync(string name, int days)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidOperationException("a certificate needs a name");

            esengine.esengineClient engine = Engine();

            DeviceCertReply reply = await Task.Run(() => engine.IssueDeviceCertificate(
                new DeviceCertRequest { Clientid = NewClient(), Name = name.Trim(), Days = days }));

            Require(reply?.Status, "issue the device certificate");

            // ⚠️ The password is here and nowhere else — the engine keeps only the name, fingerprint and expiry.
            return new IssuedDeviceCertificate(name.Trim(), reply.Fingerprint, reply.P12Base64, reply.Password);
        }

        private static void Require(Status status, string what)
        {
            if (status == null)
                throw new InvalidOperationException($"{what}: the engine returned nothing");

            if (!status.Success)
                throw new InvalidOperationException($"{what}: " + string.Join("; ", status.Messages));
        }

        private static EngineCertificateAuthority Authority(SkillCertificateReply reply) =>
            new(reply?.Authority?.Available == true, reply?.Authority?.Publickey, reply?.Authority?.Fingerprint,
                reply?.Authority?.Path, reply?.Authority?.Detail);

        private static SkillCredentials View(SkillConfigReply reply) =>
            new(reply.Skillid, reply.Path, reply.Filemode, reply.Searchenvironment,
                reply.Keys.Select(k => new CredentialKey(k.Key, k.Isset)).ToList(),
                reply.Files.Select(f => new CredentialFile(f.Name, f.Sha, f.Bytes, f.Path, f.Kind, f.Mode)).ToList());
    }
}
