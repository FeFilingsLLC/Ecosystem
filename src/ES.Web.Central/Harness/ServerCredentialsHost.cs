using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Central.Ui;
using ES.Proto.Engine;
using ES.Proto.Skills;
using Fe.Proto.Clients;
using Fe.Proto.TimeKeeping;

namespace ES.Web.Central.Harness
{
    /// <summary>
    /// The web console's answer to <see cref="ICredentialsHost"/>: the engine's skill credentials and its
    /// certificate authority.
    ///
    /// ⚠️ EVERYTHING HERE IS gRPC. No page needs filesystem access to the engine's box, which is why the same page
    /// is identical on a Pi, in the container stack, and in an isolated delivery.
    /// </summary>
    public sealed class ServerCredentialsHost : ICredentialsHost
    {
        /// <summary>
        /// The box-wide file is not a skill, so it is not in GetSkillList — but it is a row on the page.
        /// ⚠️ It is the ENGINE's marker ("*"), not a label the console made up: see <see cref="CredentialSkills"/>.
        /// </summary>
        public const string BoxWideId = CredentialSkills.BoxWide;

        private readonly HarnessClients _clients;

        public ServerCredentialsHost(HarnessClients clients) => _clients = clients;

        private static ClientId NewClient() => new() { Id = "es-web-central" };

        private static TimeStamp Now() => new() { Unixtime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() };

        public async Task<List<SkillCredentialRow>> SkillsAsync()
        {
            SkillListReply list = await Task.Run(() => _clients.Engine.GetSkillList(
                new SkillListRequest { Clientid = NewClient(), Timestamp = Now() }));

            if (list?.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", list.Status.Messages));

            // One call per skill for its key names: a handful of skills on a Pi, and the count is the only way
            // this page can say which skill holds credentials without opening each one.
            var rows = new List<SkillCredentialRow>
            {
                new(BoxWideId, await CountAsync(BoxWideId), "Box-wide — loaded into every skill's environment")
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
            SkillConfigReply reply = await Task.Run(() => _clients.Engine.GetSkillConfig(
                new SkillConfigRequest { Clientid = NewClient(), Skillid = skillId ?? string.Empty, Timestamp = Now() }));

            Require(reply?.Status, $"read {skillId}");

            return View(reply);
        }

        public async Task<SkillCredentials> SetAsync(string skillId, string key, string value)
        {
            SkillConfigReply reply = await Task.Run(() => _clients.Engine.SetSkillConfig(
                new SkillConfigEntry
                {
                    Clientid = NewClient(), Skillid = skillId ?? string.Empty, Key = key,
                    Value = value ?? string.Empty, Timestamp = Now()
                }));

            Require(reply?.Status, $"set {key}");

            return View(reply);
        }

        public async Task<SkillCredentials> DeleteAsync(string skillId, string key)
        {
            SkillConfigReply reply = await Task.Run(() => _clients.Engine.DeleteSkillConfig(
                new SkillConfigEntry
                {
                    Clientid = NewClient(), Skillid = skillId ?? string.Empty, Key = key, Timestamp = Now()
                }));

            Require(reply?.Status, $"remove {key}");

            return View(reply);
        }

        public async Task<SkillCredentials> UploadFileAsync(string skillId, string name, byte[] content)
        {
            SkillConfigReply reply = await Task.Run(() => _clients.Engine.SetSkillFile(
                new SkillFileEntry
                {
                    Clientid = NewClient(), Skillid = skillId ?? string.Empty, Name = name,
                    Content = Google.Protobuf.ByteString.CopyFrom(content ?? Array.Empty<byte>()), Timestamp = Now()
                }));

            Require(reply?.Status, $"store {name}");

            return View(reply);
        }

        public async Task<SkillCredentials> DeleteFileAsync(string skillId, string name)
        {
            SkillConfigReply reply = await Task.Run(() => _clients.Engine.DeleteSkillFile(
                new SkillFileEntry
                {
                    Clientid = NewClient(), Skillid = skillId ?? string.Empty, Name = name, Timestamp = Now()
                }));

            Require(reply?.Status, $"remove {name}");

            return View(reply);
        }

        public async Task<EngineCertificateAuthority> AuthorityAsync()
        {
            SkillCertificateReply reply = await Task.Run(() => _clients.Engine.GetCertificateAuthority(
                new SkillConfigRequest { Clientid = NewClient(), Timestamp = Now() }));

            return Authority(reply);
        }

        public async Task<EngineCertificateAuthority> CreateAuthorityAsync()
        {
            SkillCertificateReply reply = await Task.Run(() => _clients.Engine.CreateCertificateAuthority(
                new SkillConfigRequest { Clientid = NewClient(), Timestamp = Now() }));

            Require(reply?.Status, "create the authority");

            return Authority(reply);
        }

        public async Task<IssuedSshCertificate> IssueSshAsync(string skillId, string keyName, string principals,
                                                              int ttlMinutes)
        {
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

            SkillCertificateReply reply = await Task.Run(() => _clients.Engine.IssueSshCertificate(request));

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

            DeviceCertReply reply = await Task.Run(() => _clients.Engine.IssueDeviceCertificate(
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
