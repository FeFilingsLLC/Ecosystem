using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.Services
{
    /// <summary>What the certificate list shows. No key material, ever.</summary>
    public sealed record DeviceCertificateInfo(string Name, string Subject, string Fingerprint,
                                               DateTime NotAfter, bool HasKey, string Error = null)
    {
        public bool Ok => string.IsNullOrEmpty(Error);
        public int DaysLeft => (int)Math.Floor((NotAfter.ToUniversalTime() - DateTime.UtcNow).TotalDays);
    }

    /// <summary>
    /// The certificates this phone can present, imported from a file the owner chose.
    ///
    /// ⚠️ THE APP NEVER MINTS ONE. A device certificate is issued by the console's Credentials page (the engine
    /// signs it with the estate TLS CA), copied to the phone, and imported here. Generating a key on the device
    /// would mean the phone is its own authority, which is the thing the CA exists to avoid.
    ///
    /// ⚠️ WHERE THE KEY LIVES. The PKCS#12 and its password go into <see cref="SecureStorage"/>, which is backed by
    /// the platform keystore; the list's metadata (name, subject, fingerprint, expiry) goes into Preferences. The
    /// target is a non-exportable key held by the Android Keystore directly — that needs a platform import path
    /// (KeyChain/KeyStore) rather than a P12 blob, and is a follow-up, not a claim this file makes.
    /// </summary>
    public sealed class DeviceCertificateStore
    {
        private const string IndexKey = "cc.certs.v1";
        private const string SecretPrefix = "cc.cert.";

        private readonly object _sync = new();
        private readonly Dictionary<string, X509Certificate2> _loaded = new(StringComparer.OrdinalIgnoreCase);

        private sealed class Entry
        {
            public string Name { get; set; } = string.Empty;
            public string Subject { get; set; } = string.Empty;
            public string Fingerprint { get; set; } = string.Empty;
            public DateTime NotAfter { get; set; }
        }

        // ---- the list ----

        public IReadOnlyList<DeviceCertificateInfo> All
        {
            get
            {
                List<Entry> entries = ReadIndex();

                return entries.Select(e => new DeviceCertificateInfo(e.Name, e.Subject, e.Fingerprint,
                                                                     e.NotAfter, true)).ToList();
            }
        }

        private static List<Entry> ReadIndex()
        {
            try
            {
                string json = Preferences.Default.Get(IndexKey, string.Empty);

                return string.IsNullOrWhiteSpace(json)
                    ? new List<Entry>()
                    : JsonSerializer.Deserialize<List<Entry>>(json) ?? new List<Entry>();
            }
            catch (Exception)
            {
                return new List<Entry>();
            }
        }

        private static void WriteIndex(List<Entry> entries) =>
            Preferences.Default.Set(IndexKey, JsonSerializer.Serialize(entries));

        // ---- import ----

        /// <summary>
        /// Import a PKCS#12 the owner picked. Parses it FIRST and refuses anything unusable, so a wrong password
        /// is a message on the import screen rather than a connection that fails an hour later.
        /// </summary>
        public async Task<DeviceCertificateInfo> ImportAsync(string name, byte[] p12, string password)
        {
            name = (name ?? string.Empty).Trim();

            if (name.Length == 0)
                return new DeviceCertificateInfo(name, null, null, default, false, "a name is needed");

            X509Certificate2 cert;

            try
            {
                cert = LoadKeyed(p12, password);
            }
            catch (CryptographicException exc)
            {
                return new DeviceCertificateInfo(name, null, null, default, false,
                                                 "that file is not a readable P12 with this password: " + exc.Message);
            }

            if (!cert.HasPrivateKey)
            {
                cert.Dispose();

                return new DeviceCertificateInfo(name, null, null, default, false,
                                                 "the bundle has a certificate but no private key");
            }

            DeviceCertificateInfo info = Describe(name, cert);

            // ⚠️ SecureStorage or nothing. Preferences is a plain XML file on disk; a P12 there would be the
            // "key in a plain file" the plan forbids, and an encrypted-at-rest store that also keeps a copy in
            // the clear is worse than one that fails loudly.
            try
            {
                await SecureStorage.Default.SetAsync(SecretPrefix + name + ".p12", Convert.ToBase64String(p12));
                await SecureStorage.Default.SetAsync(SecretPrefix + name + ".pass", password ?? string.Empty);
            }
            catch (Exception exc)
            {
                return new DeviceCertificateInfo(name, null, null, default, false,
                                                 "the platform refused to store the key: " + exc.Message);
            }

            List<Entry> entries = ReadIndex();
            entries.RemoveAll(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
            entries.Add(new Entry
            {
                Name = name, Subject = info.Subject, Fingerprint = info.Fingerprint, NotAfter = info.NotAfter
            });
            WriteIndex(entries);

            lock (_sync)
            {
                _loaded[name] = cert;
            }

            return info;
        }

        /// <summary>
        /// Read the P12 and return a certificate whose PRIVATE KEY IS USABLE by an HTTP handler.
        ///
        /// ⚠️ The second import is not redundant. On Android the certificate a P12 produces can carry a key the
        /// handler cannot use, and the failure is an opaque "the client certificate has no private key" at request
        /// time. Round-tripping through PKCS#12 makes the key usable here, where the error names the real problem.
        /// </summary>
        private static X509Certificate2 LoadKeyed(byte[] p12, string password)
        {
            X509Certificate2 first = new(p12, password);

            if (!first.HasPrivateKey)
                return first;

            byte[] roundTrip = first.Export(X509ContentType.Pkcs12, password);

            first.Dispose();

            return new X509Certificate2(roundTrip, password);
        }

        private static DeviceCertificateInfo Describe(string name, X509Certificate2 cert) =>
            new(name,
                cert.Subject,
                "SHA256:" + Convert.ToBase64String(SHA256.HashData(cert.RawData)).TrimEnd('='),
                cert.NotAfter,
                cert.HasPrivateKey);

        // ---- load ----

        /// <summary>
        /// The certificate a connection presents. Null when it was removed or the platform will not release it —
        /// the caller turns that into "no certificate", which the pages already render as Unauthorised.
        /// </summary>
        public async Task<X509Certificate2> LoadAsync(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;

            lock (_sync)
            {
                if (_loaded.TryGetValue(name, out X509Certificate2 cached))
                    return cached;
            }

            try
            {
                string b64 = await SecureStorage.Default.GetAsync(SecretPrefix + name + ".p12");
                string password = await SecureStorage.Default.GetAsync(SecretPrefix + name + ".pass");

                if (string.IsNullOrWhiteSpace(b64))
                    return null;

                X509Certificate2 cert = LoadKeyed(Convert.FromBase64String(b64), password);

                lock (_sync)
                {
                    _loaded[name] = cert;
                }

                return cert;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // ---- remove ----

        public void Remove(string name)
        {
            SecureStorage.Default.Remove(SecretPrefix + name + ".p12");
            SecureStorage.Default.Remove(SecretPrefix + name + ".pass");

            List<Entry> entries = ReadIndex();
            entries.RemoveAll(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
            WriteIndex(entries);

            lock (_sync)
            {
                if (_loaded.TryGetValue(name, out X509Certificate2 cached))
                {
                    cached.Dispose();
                    _loaded.Remove(name);
                }
            }
        }
    }
}
