using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ES.Central.Ui
{
    /// <summary>
    /// The ids and rules of the engine's credential store, in one place for every host.
    ///
    /// ⚠️ <see cref="BoxWide"/> IS THE ENGINE'S OWN MARKER, not a console invention: <c>CommonId</c> in the
    /// engine's SkillConfigStore is <c>"*"</c>, it addresses <c>&lt;secrets&gt;/common.env</c>, and the engine
    /// REFUSES any other spelling of it ("Not a usable skill id"). A host that invented its own label
    /// ("(box-wide)") got a refusal on every read of that row instead of the box-wide keys.
    /// </summary>
    public static class CredentialSkills
    {
        public const string BoxWide = "*";
    }

    /// <summary>One skill, and how many credentials it holds. Enough to colour a row in the list.</summary>
    public sealed record SkillCredentialRow(string SkillId, int Keys, string Label);

    /// <summary>A key the engine knows about. The VALUE is never here — see <see cref="ICredentialsHost"/>.</summary>
    public sealed record CredentialKey(string Key, bool IsSet);

    /// <summary>
    /// A file stored beside a skill — key material, a certificate, a config. Content is one-way.
    ///
    /// ⚠️ <see cref="Path"/> is carried even though the page cannot read the file: "set this key to the
    /// file's path" is the whole way a script gets a path instead of bytes, and the engine is the only
    /// thing that knows where it put the file. <see cref="Kind"/> and <see cref="Mode"/> are the engine's
    /// own reading of the bytes and of the permissions on its box — a console that guessed either would be
    /// a second, wrong answer.
    /// </summary>
    public sealed record CredentialFile(string Name, string Sha, long Bytes,
                                        string Path = null, string Kind = null, string Mode = null);

    /// <summary>What the engine says about one skill's configuration file and its files.</summary>
    public sealed record SkillCredentials(string SkillId, string Path, string FileMode, string Environment,
                                          List<CredentialKey> Keys, List<CredentialFile> Files);

    /// <summary>
    /// The engine's certificate authority, as far as the console may know it.
    ///
    /// ⚠️ NOT named CertificateAuthorityInfo: ES.Proto.Skills already has that type, and the hosts import the proto
    /// namespaces globally — two types of one name is an ambiguity error in every file that names either.
    /// </summary>
    public sealed record EngineCertificateAuthority(bool Available, string PublicKey, string Fingerprint,
                                                  string Path, string Detail);

    /// <summary>A certificate that was just issued. The certificate is a file on the engine, not material here.</summary>
    public sealed record IssuedSshCertificate(string Path, List<string> Principals, string Serial, string ValidFrom,
                                              string ValidTo, string KeyId, EngineCertificateAuthority Authority);

    /// <summary>
    /// A device certificate the engine has just minted, as the owner will hand it to a phone.
    ///
    /// ⚠️ <see cref="Password"/> is returned ONCE, here, and is not stored anywhere: the engine writes only the
    /// name, fingerprint and expiry to its record. Lose it and the P12 is unusable — re-issue instead.
    /// </summary>
    public sealed record IssuedDeviceCertificate(string Name, string Fingerprint, string Base64, string Password);

    /// <summary>
    /// A skill's credentials, as the engine holds them.
    ///
    /// ⚠️ VALUES ARE WRITE-ONLY ACROSS THE ENGINE'S OWN API. `GetSkillConfig` answers key NAMES and whether each is
    /// set, and no request can read a value back — engine.proto says so in as many words. A page must therefore
    /// never offer a reveal: set, rotate and remove are the whole vocabulary.
    ///
    /// Mirrors SkillSecrets one-for-one, for the same reason the KB mirrors KbApi: the engine's rules about what a
    /// caller may do stay in one place per host rather than being re-derived in a page.
    /// </summary>
    public interface ICredentialsHost
    {
        /// <summary>Every skill with the number of keys it holds, plus the box-wide row.</summary>
        Task<List<SkillCredentialRow>> SkillsAsync();

        Task<SkillCredentials> ReadAsync(string skillId);

        /// <summary>Set or replace ONE value. The engine never returns it, and the page never shows it.</summary>
        Task<SkillCredentials> SetAsync(string skillId, string key, string value);

        Task<SkillCredentials> DeleteAsync(string skillId, string key);

        /// <summary>Store key or certificate material as a file the skill can point at. Bytes go one way.</summary>
        Task<SkillCredentials> UploadFileAsync(string skillId, string name, byte[] content);

        Task<SkillCredentials> DeleteFileAsync(string skillId, string name);

        /// <summary>What the engine's certificate authority is. Reading this never creates one.</summary>
        Task<EngineCertificateAuthority> AuthorityAsync();

        /// <summary>Create the authority if the engine has none. Deliberate: nothing exists until this runs.</summary>
        Task<EngineCertificateAuthority> CreateAuthorityAsync();

        /// <summary>Sign a stored public key into a short-lived SSH user certificate.</summary>
        Task<IssuedSshCertificate> IssueSshAsync(string skillId, string keyName, string principals, int ttlMinutes);

        /// <summary>
        /// Mint a device certificate as a PKCS#12 bundle for a phone to import. Days defaults to the estate's 180.
        /// </summary>
        Task<IssuedDeviceCertificate> IssueDeviceAsync(string name, int days);
    }
}
