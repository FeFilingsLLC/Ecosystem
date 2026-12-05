using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ES.Engine.Service
{
    /// <summary>
    /// Issues client certificates for devices from the estate's TLS CA, on the box that holds the CA key.
    ///
    /// Shells out to openssl, like <see cref="SkillCertificateAuthority"/> shells out to ssh-keygen: this project
    /// compiles against netstandard2.0 and C# 7.3, where `CertificateRequest`, `X509SignatureGenerator` and
    /// `CopyWithPrivateKey` do not exist. Signing with the binary that will also verify the result is the same
    /// bargain the SSH CA already made.
    ///
    /// ⚠️ The key material passes through a temporary directory and is deleted in a `finally`. Nothing keeps the
    /// private key: the PKCS#12 goes back to the caller once, and what is written afterwards is one line in
    /// `issued.log` — name, fingerprint, when — so the estate can answer "what did we enrol" without holding
    /// anything secret.
    /// </summary>
    internal static class DeviceCertificateAuthority
    {
        private const int MaxDays = 3650;

        /// <summary>
        /// 180 days by owner decision (2026-11-15). Revocation is *implemented* (`DeniedPeerInterceptor`) but **not
        /// proven** — a test with a fingerprint in `/rt/keys/denied.txt` produced no refusal, see
        /// `operations/known-gotchas.md`. Until that is settled, lifetime is the control that actually bounds a lost
        /// device, and 180 days also keeps the re-enrolment path exercised instead of theoretical.
        /// </summary>
        private const int DefaultDays = 180;

        /// <summary>A plain class rather than a record: this project has no records.</summary>
        public sealed class Result
        {
            public bool Ok { get; private set; }
            public string Error { get; private set; }
            public string P12Base64 { get; private set; }
            public string Password { get; private set; }
            public string Fingerprint { get; private set; }
            public string Subject { get; private set; }
            public DateTime NotAfter { get; private set; }

            public static Result Failure(string error)
            {
                return new Result { Ok = false, Error = error };
            }

            public static Result Success(string p12, string password, string fingerprint, string subject, DateTime notAfter)
            {
                return new Result
                {
                    Ok = true,
                    P12Base64 = p12,
                    Password = password,
                    Fingerprint = fingerprint,
                    Subject = subject,
                    NotAfter = notAfter
                };
            }
        }

        public static string KeyPath(string secretsRoot) { return Path.Combine(secretsRoot, "ca", "tls-ca.key"); }
        public static string CertPath(string secretsRoot) { return Path.Combine(secretsRoot, "ca", "tls-ca.crt"); }
        private static string LogPath(string secretsRoot) { return Path.Combine(secretsRoot, "ca", "issued.log"); }

        public static bool Available(string secretsRoot)
        {
            return File.Exists(KeyPath(secretsRoot)) && File.Exists(CertPath(secretsRoot));
        }

        /// <summary>The fingerprint form the console and the deny list use: SHA256: + unpadded base64.</summary>
        public static string Fingerprint(byte[] der)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return "SHA256:" + Convert.ToBase64String(sha.ComputeHash(der)).TrimEnd('=');
            }
        }

        public static Result Issue(string secretsRoot, string name, int days)
        {
            name = (name ?? string.Empty).Trim();

            if (name.Length == 0 || name.Length > 64)
                return Result.Failure("a device name is needed, up to 64 characters");

            // The name goes into a certificate subject and a log line; keep it to what a subject may hold.
            foreach (char c in name)
            {
                if (!(char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.'))
                    return Result.Failure("'" + c + "' is not allowed in a device name — letters, digits, - _ and . only");
            }

            if (!Available(secretsRoot))
                return Result.Failure("this engine has no TLS certificate authority — create one first");

            if (days <= 0) days = DefaultDays;
            if (days > MaxDays) days = MaxDays;

            string work = Path.Combine(Path.GetTempPath(), "devcert-" + Guid.NewGuid().ToString("n"));

            try
            {
                Directory.CreateDirectory(work);

                string password = Guid.NewGuid().ToString("n") + Guid.NewGuid().ToString("n").Substring(0, 8);

                string key = Path.Combine(work, "device.key");
                string csr = Path.Combine(work, "device.csr");
                string crt = Path.Combine(work, "device.crt");
                string ext = Path.Combine(work, "device.ext");
                string p12 = Path.Combine(work, "device.p12");

                File.WriteAllText(ext, string.Join("\n", new[]
                {
                    "basicConstraints=critical,CA:FALSE",
                    "keyUsage=critical,digitalSignature",
                    "extendedKeyUsage=clientAuth",
                    "subjectKeyIdentifier=hash",
                    "authorityKeyIdentifier=keyid,issuer"
                }));

                Run(work, "openssl", "genrsa -out \"" + key + "\" 2048");
                Run(work, "openssl", "req -new -key \"" + key + "\" -subj \"/CN=" + name + "/OU=device\" -out \"" + csr + "\"");

                Run(work, "openssl",
                    "x509 -req -in \"" + csr + "\" -CA \"" + CertPath(secretsRoot) + "\" -CAkey \"" + KeyPath(secretsRoot) + "\"" +
                    " -CAcreateserial -days " + days + " -sha256 -extfile \"" + ext + "\" -out \"" + crt + "\"");

                Run(work, "openssl",
                    "pkcs12 -export -inkey \"" + key + "\" -in \"" + crt + "\" -certfile \"" + CertPath(secretsRoot) + "\"" +
                    " -name \"" + name + "\" -passout pass:" + password + " -out \"" + p12 + "\"");

                byte[] der = ReadDer(crt);
                string fingerprint = Fingerprint(der);

                string subject;
                DateTime notAfter;

                using (var certificate = new System.Security.Cryptography.X509Certificates.X509Certificate2(der))
                {
                    subject = certificate.Subject;
                    notAfter = certificate.NotAfter;
                }

                string base64 = Convert.ToBase64String(File.ReadAllBytes(p12));

                Record(secretsRoot, name, fingerprint, notAfter, days);

                return Result.Success(base64, password, fingerprint, subject, notAfter);
            }
            catch (Exception exc)
            {
                return Result.Failure("could not issue the certificate: " + exc.Message);
            }
            finally
            {
                // Key material lived here. It must not survive the call, whatever happened above.
                try { if (Directory.Exists(work)) Directory.Delete(work, true); }
                catch (Exception) { }
            }
        }

        private static byte[] ReadDer(string pemPath)
        {
            return new System.Security.Cryptography.X509Certificates.X509Certificate2(pemPath).RawData;
        }

        private static string Run(string workDir, string fileName, string arguments)
        {
            var info = new ProcessStartInfo(fileName, arguments)
            {
                WorkingDirectory = workDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };

            using (Process process = Process.Start(info))
            {
                string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();

                process.WaitForExit(30000);

                if (process.ExitCode != 0)
                    throw new InvalidOperationException(fileName + " failed: " + output.Trim());

                return output;
            }
        }

        /// <summary>What was enrolled, and when. No key material, no password — only what an audit needs.</summary>
        private static void Record(string secretsRoot, string name, string fingerprint, DateTime notAfter, int days)
        {
            try
            {
                string line = JsonSerializer.Serialize(new
                {
                    name = name,
                    fingerprint = fingerprint,
                    issuedAt = DateTime.UtcNow,
                    notAfter = notAfter.ToUniversalTime(),
                    days = days
                });

                File.AppendAllText(LogPath(secretsRoot), line + Environment.NewLine);
            }
            catch (Exception)
            {
                // A failed audit line must not fail an issuance the device already holds.
            }
        }
    }
}
