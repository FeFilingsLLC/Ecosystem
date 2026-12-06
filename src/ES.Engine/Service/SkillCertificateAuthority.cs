using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using ES.Proto.Skills;
using Fe.Core;

namespace ES.Engine.Service
{
    /// <summary>
    /// The engine's SSH user certificate authority, and the signing it does.
    ///
    ///   &lt;secrets root&gt;/ca/ssh-ca        the CA private key, 0600, created on first use
    ///   &lt;secrets root&gt;/ca/ssh-ca.pub    the line a host puts in TrustedUserCAKeys
    ///
    /// Why a CA and not another long-lived key: an authorised key on a host is permanent and
    /// silent. A certificate carries its principals and an expiry, is signed by something the
    /// operator never copies onto a box, and dies on its own — so "give the agent access"
    /// becomes a thirty-minute window instead of a file that outlives the job.
    ///
    /// The CA is created lazily. Until something asks for a certificate there is no key on
    /// disk, which is why an estate that never enables this is unaffected by the feature.
    /// Signing shells out to ssh-keygen, the same binary that will later verify the result.
    /// </summary>
    internal class SkillCertificateAuthority
    {
        #region Constants

        private const string CA_FOLDER = "ca";
        private const string CA_NAME = "ssh-ca";
        private const string CA_COMMENT = "ecosystem-engine ssh user ca";

        /// <summary>A certificate longer than this stops being short-lived, which is the point.</summary>
        private const int MAX_TTL_MINUTES = 480;

        private const int DEFAULT_TTL_MINUTES = 30;

        #endregion

        #region Members

        private readonly object _sync = new object();
        private readonly string _root;

        #endregion

        #region Constructor

        public SkillCertificateAuthority(string secretsRoot)
        {
            _root = Path.Combine(secretsRoot, CA_FOLDER);
        }

        public static SkillCertificateAuthority CreateDefault() =>
            new SkillCertificateAuthority(Path.GetDirectoryName(SkillConfigStore.CreateDefault().Directory.TrimEnd('/', '\\')));

        #endregion

        #region Properties

        public string PrivateKeyPath => Path.Combine(_root, CA_NAME);

        public string PublicKeyPath => PrivateKeyPath + ".pub";

        public bool Exists => File.Exists(PrivateKeyPath) && File.Exists(PublicKeyPath);

        #endregion

        #region Information

        /// <summary>
        /// The CA as an operator sees it: the public line, its fingerprint, and where the key
        /// lives. Creating it is deliberate — this is called by an explicit "create CA" action
        /// and by signing, never by rendering a page.
        /// </summary>
        public CertificateAuthorityInfo Describe()
        {
            if (!Exists)
                return new CertificateAuthorityInfo()
                {
                    Available = false,
                    Path = PrivateKeyPath,
                    Detail = "No SSH certificate authority yet. Create one to issue short-lived certificates."
                };

            try
            {
                return new CertificateAuthorityInfo()
                {
                    Available = true,
                    Publickey = File.ReadAllText(PublicKeyPath).Trim(),
                    Fingerprint = Fingerprint(PublicKeyPath),
                    Path = PrivateKeyPath
                };
            }
            catch (Exception exc)
            {
                return new CertificateAuthorityInfo() { Available = false, Path = PrivateKeyPath, Detail = exc.Message };
            }
        }

        /// <summary>Create the CA if there is none. Returns the description either way.</summary>
        public CertificateAuthorityInfo Ensure()
        {
            lock (_sync)
            {
                if (Exists)
                    return Describe();

                try
                {
                    Directory.CreateDirectory(_root);
                    SkillConfigStore.RestrictToOwner(_root);

                    // No passphrase on purpose: nothing can type one, and the file's 0600 mode
                    // plus the secrets root is the boundary this estate actually has.
                    string output = Run("ssh-keygen",
                        $"-q -t ed25519 -N \"\" -C \"{CA_COMMENT}\" -f \"{PrivateKeyPath}\"");

                    if (!Exists)
                        return new CertificateAuthorityInfo()
                        {
                            Available = false,
                            Path = PrivateKeyPath,
                            Detail = "ssh-keygen did not produce a key: " + output.Trim()
                        };

                    SkillConfigStore.RestrictToOwner(PrivateKeyPath);
                    SkillConfigStore.RestrictToOwner(PublicKeyPath);

                    Logging.Info($"Created an SSH certificate authority at [{PrivateKeyPath}] ({Fingerprint(PublicKeyPath)})");

                    return Describe();
                }
                catch (Exception exc)
                {
                    Logging.Error("Failed to create the SSH certificate authority", exc);

                    return new CertificateAuthorityInfo() { Available = false, Path = PrivateKeyPath, Detail = exc.Message };
                }
            }
        }

        #endregion

        #region Signing

        /// <summary>
        /// Sign a stored public key into a short-lived user certificate. The certificate is
        /// written beside the key as &lt;keyname&gt;-cert.pub, which is where ssh looks for it
        /// when the key is named in -i.
        /// </summary>
        public SkillCertificateReply Issue(string skillDirectory, string keyName, IEnumerable<string> principals,
                                           int ttlMinutes)
        {
            SkillCertificateReply reply = new SkillCertificateReply() { Authority = Ensure() };

            if (!reply.Authority.Available)
            {
                Fail(reply, reply.Authority.Detail ?? "the certificate authority is not available");
                return reply;
            }

            string publicKey = Path.Combine(skillDirectory, keyName);

            if (!File.Exists(publicKey))
            {
                Fail(reply, $"No stored public key named [{keyName}] for that skill");
                return reply;
            }

            string subject = File.ReadAllText(publicKey).Trim();

            // A private key must never be handed to ssh-keygen -s: it would happily sign it and
            // the resulting "certificate" would be a copy of the key with a signature attached.
            if (!subject.StartsWith("ssh-", StringComparison.Ordinal) && !subject.StartsWith("ecdsa-", StringComparison.Ordinal))
            {
                Fail(reply, $"[{keyName}] is not a public key — upload the .pub beside the private key");
                return reply;
            }

            List<string> names = new List<string>();

            foreach (string principal in principals ?? Array.Empty<string>())
            {
                string clean = (principal ?? string.Empty).Trim();

                if (clean.Length > 0 && Regex.IsMatch(clean, "^[A-Za-z0-9._-]{1,64}$") && !names.Contains(clean))
                    names.Add(clean);
            }

            if (names.Count == 0)
            {
                Fail(reply, "A certificate needs at least one principal (the unix user it is good for)");
                return reply;
            }

            int ttl = ttlMinutes <= 0 ? DEFAULT_TTL_MINUTES : Math.Min(ttlMinutes, MAX_TTL_MINUTES);

            DateTime from = DateTime.UtcNow;
            DateTime to = from.AddMinutes(ttl);
            ulong serial = (ulong)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 4294967295);

            // The key id lands in the host's auth log, so it says who and what without a lookup.
            string keyId = "es:" + Path.GetFileName(skillDirectory) + ":" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'");

            lock (_sync)
            {
                try
                {
                    // -V takes the absolute window so the certificate means what this reply says;
                    // -z makes the serial ours, so two certificates for one key are distinguishable
                    // in a host's auth log.
                    string arguments =
                        $"-s \"{PrivateKeyPath}\" -I \"{keyId}\" -n \"{string.Join(",", names)}\" " +
                        $"-V \"{from:yyyyMMddHHmmss}Z:{to:yyyyMMddHHmmss}Z\" -z {serial} \"{publicKey}\"";

                    string output = Run("ssh-keygen", arguments, skillDirectory);

                    // ssh-keygen strips the .pub before adding -cert.pub: ec2key.pub becomes
                    // ec2key-cert.pub. Looking for "<name>.pub-cert.pub" reported a failure for a
                    // certificate that had just been written.
                    string certificate = (publicKey.EndsWith(".pub", StringComparison.OrdinalIgnoreCase)
                        ? publicKey.Substring(0, publicKey.Length - 4)
                        : publicKey) + "-cert.pub";

                    if (!File.Exists(certificate))
                    {
                        Fail(reply, "ssh-keygen produced no certificate: " + output.Trim());
                        return reply;
                    }

                    SkillConfigStore.RestrictToOwner(certificate);

                    reply.Status = new Fe.Proto.Clients.Status() { Success = true, Messages = { $"Issued a {ttl}-minute certificate for {string.Join(", ", names)}" } };
                    reply.Path = certificate;
                    reply.Principals = string.Join(",", names);
                    reply.Keyid = keyId;
                    reply.Serial = serial.ToString();
                    reply.Validfrom = from.ToString("yyyy-MM-ddTHH:mm:ss") + "Z";
                    reply.Validto = to.ToString("yyyy-MM-ddTHH:mm:ss") + "Z";

                    Logging.Info($"Issued SSH certificate [{Path.GetFileName(certificate)}] for skill [{Path.GetFileName(skillDirectory)}], principals [{reply.Principals}]");

                    return reply;
                }
                catch (Exception exc)
                {
                    Logging.Warn($"Failed to issue a certificate for [{keyName}]", exc);
                    Fail(reply, exc.Message);
                    return reply;
                }
            }
        }

        #endregion

        #region Helpers

        private static void Fail(SkillCertificateReply reply, string message)
        {
            reply.Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { message } };
        }

        private static string Match(string text, string pattern)
        {
            Match match = Regex.Match(text ?? string.Empty, pattern);

            return match.Success ? match.Groups[1].Value.Trim() : string.Empty;
        }

        /// <summary>
        /// SHA256:base64(sha256(blob)) — the same string `ssh-keygen -l` prints, computed here
        /// because a subprocess that silently returns nothing produced an empty fingerprint and a
        /// page that could not show the operator what to trust.
        /// </summary>
        private static string Fingerprint(string publicKeyPath)
        {
            try
            {
                string[] parts = File.ReadAllText(publicKeyPath).Trim().Split(' ');

                if (parts.Length < 2)
                    return string.Empty;

                byte[] blob = Convert.FromBase64String(parts[1]);
                byte[] hash;

                using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
                    hash = sha.ComputeHash(blob);

                return "SHA256:" + Convert.ToBase64String(hash).TrimEnd('=');
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static string Run(string file, string arguments, string workingDirectory = null)
        {
            ProcessStartInfo start = new ProcessStartInfo()
            {
                FileName = file,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            if (!string.IsNullOrEmpty(workingDirectory))
                start.WorkingDirectory = workingDirectory;

            using (Process process = new Process() { StartInfo = start })
            {
                process.Start();

                StringBuilder output = new StringBuilder();
                output.Append(process.StandardOutput.ReadToEnd());
                output.Append(process.StandardError.ReadToEnd());

                process.WaitForExit(15000);

                return output.ToString().Trim();
            }
        }

        #endregion
    }
}
