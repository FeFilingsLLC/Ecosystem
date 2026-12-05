using ES.Proto.Skills;
using Fe.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ES.Engine.Service
{
    /// <summary>
    /// Key and certificate material for a skill, as real files beside its env file.
    ///
    ///   &lt;secrets root&gt;/skills/&lt;skill id&gt;/&lt;name&gt;        mode 0600, directory 0700
    ///
    /// Why files and not another KEY=value line: ssh and kubectl take a PATH, and
    /// multi-line PEM material does not survive shell quoting or the 4096-character
    /// value cap the env store enforces. The skill still learns only the path — the
    /// console writes an ordinary env key pointing here — so a script's contract with
    /// the engine is unchanged and nothing has to read the file on the script's behalf.
    ///
    /// The bytes are write-only over the API, like every other credential here: the
    /// engine never returns material, only a size, a sha and the path. Reading it back
    /// is an SSH-and-cat operation on purpose.
    /// </summary>
    internal class SkillFileStore
    {
        #region Constants

        /// <summary>Big enough for any PEM chain, small enough that the RPC is not a file server.</summary>
        private const int MAX_BYTES = 256 * 1024;

        // The name becomes a file name on the engine's box, so it is validated before it
        // is used — a caller must not be able to steer this at another directory.
        private static readonly Regex VALID_NAME =
            new Regex(@"^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.Compiled);

        #endregion

        #region Members

        private readonly object _sync = new object();
        private readonly string _root;

        #endregion

        #region Properties

        public string Root
        {
            get { return _root; }
        }

        #endregion

        #region Constructor

        public SkillFileStore(string root)
        {
            _root = root;

            try
            {
                if (!Directory.Exists(_root))
                    Directory.CreateDirectory(_root);

                SkillConfigStore.RestrictToOwner(_root);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to prepare the skill file directory [{_root}]", exc);
            }
        }

        /// <summary>Rooted wherever the env store is, so one setting moves both.</summary>
        public static SkillFileStore CreateDefault() =>
            new SkillFileStore(SkillConfigStore.CreateDefault().Directory);

        #endregion

        #region Paths

        public static bool IsValidName(string name) =>
            !string.IsNullOrEmpty(name) && VALID_NAME.IsMatch(name);

        public string DirectoryFor(string skillId)
        {
            if (!SkillStore.IsValidId(skillId))
                throw new ArgumentException($"Not a usable skill id: [{skillId}]");

            return Path.Combine(_root, skillId);
        }

        public string PathFor(string skillId, string name)
        {
            if (!IsValidName(name))
                throw new ArgumentException($"Not a usable file name: [{name}]");

            return Path.Combine(DirectoryFor(skillId), name);
        }

        #endregion

        #region Reads

        /// <summary>Metadata for every file a skill holds. Never the material.</summary>
        public List<SkillFileInfo> List(string skillId)
        {
            List<SkillFileInfo> files = new List<SkillFileInfo>();

            try
            {
                string directory = DirectoryFor(skillId);

                if (!Directory.Exists(directory))
                    return files;

                foreach (string path in Directory.GetFiles(directory).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(path);

                    if (!IsValidName(name))
                        continue;

                    files.Add(Describe(skillId, name));
                }
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to list the files for skill [{skillId}]", exc);
            }

            return files;
        }

        public SkillFileInfo Describe(string skillId, string name)
        {
            string path = PathFor(skillId, name);

            if (!File.Exists(path))
                return null;

            byte[] bytes = File.ReadAllBytes(path);

            return new SkillFileInfo()
            {
                Name = name,
                Bytes = bytes.Length,
                Sha = Sha(bytes),
                Path = path,
                Mode = Mode(path),
                Kind = Kind(bytes)
            };
        }

        #endregion

        #region Writes

        /// <summary>
        /// Write one file, atomically and 0600. Returns its metadata; the caller never
        /// gets the bytes back, and neither does anyone reading the reply.
        /// </summary>
        public SkillFileInfo Write(string skillId, string name, byte[] content)
        {
            if (content == null)
                throw new ArgumentException("a file needs content");

            if (content.Length > MAX_BYTES)
                throw new ArgumentException($"file is {content.Length} bytes; the limit is {MAX_BYTES}");

            string path = PathFor(skillId, name);
            string directory = DirectoryFor(skillId);

            lock (_sync)
            {
                Directory.CreateDirectory(directory);
                SkillConfigStore.RestrictToOwner(directory);

                // Write beside the target and rename, so a reader never sees half a key
                // — a truncated .pem is a confusing failure, not an obvious one.
                string temporary = path + ".writing";

                File.WriteAllBytes(temporary, content);
                SkillConfigStore.RestrictToOwner(temporary);

                if (File.Exists(path))
                    File.Replace(temporary, path, null);
                else
                    File.Move(temporary, path);

                SkillConfigStore.RestrictToOwner(path);
            }

            return Describe(skillId, name);
        }

        public bool Delete(string skillId, string name)
        {
            string path = PathFor(skillId, name);

            lock (_sync)
            {
                if (!File.Exists(path))
                    return false;

                File.Delete(path);

                return true;
            }
        }

        #endregion

        #region Helpers

        /// <summary>
        /// First 16 hex characters of the SHA-256. Hand-rolled because this project targets
        /// netstandard2.0, where neither SHA256.HashData nor Convert.ToHexString exists.
        /// </summary>
        private static string Sha(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                StringBuilder text = new StringBuilder(64);

                foreach (byte b in sha.ComputeHash(bytes))
                    text.Append(b.ToString("x2"));

                return text.ToString(0, 16);
            }
        }

        private static string Mode(string path)
        {
            string mode = SkillConfigStore.ReadModeOctal(path);

            if (string.IsNullOrEmpty(mode))
                return "unknown";

            string padded = mode.Length == 3 ? "0" + mode : mode;

            return padded == "0600"
                ? "0600"
                : $"{padded} — readable or writable beyond the owner";
        }

        /// <summary>
        /// What the file looks like from its first line, so an operator can tell a cert
        /// from a key in a list without opening either. Deliberately not a crypto parse:
        /// this runs on whatever a caller uploaded, and the page can show a subject from
        /// the certificate itself.
        /// </summary>
        private static string Kind(byte[] bytes)
        {
            try
            {
                string head = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 200));

                if (head.Contains("BEGIN CERTIFICATE"))
                    return "certificate";

                if (head.Contains("BEGIN OPENSSH PRIVATE KEY") || head.Contains("BEGIN RSA PRIVATE KEY")
                    || head.Contains("BEGIN EC PRIVATE KEY") || head.Contains("BEGIN PRIVATE KEY"))
                    return "private key";

                if (head.Contains("BEGIN PUBLIC KEY") || head.Contains("ssh-rsa") || head.Contains("ssh-ed25519"))
                    return "public key";

                return "file";
            }
            catch (Exception)
            {
                return "file";
            }
        }

        #endregion
    }
}
