using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace ES.Central.Ui
{
    /// <summary>
    /// What a console remembers about a credential it wrote: a fingerprint, and when.
    ///
    /// ⚠️ THIS IS NOT THE SECRET AND MUST NEVER BE. The engine's API is write-only, so after a page
    /// reload there is no way to ask "is the token on that box the one I think?" — the only answer is a
    /// fingerprint taken at write time. It is a truncated SHA-256 (16 hex characters), which cannot be
    /// reversed into the value, and it lives in the console's own state, not in the engine's secrets
    /// file: the credentials page must work without any access to the engine's filesystem, which is what
    /// makes it identical on the Pi, in both container deliveries, and in the phone.
    ///
    /// A fingerprint recorded here describes what THIS console wrote. If someone edits the file by hand
    /// over SSH, this record goes stale — the page says so rather than implying otherwise.
    ///
    /// ⚠️ It lives in the RCL, not in one host, because BOTH hosts render the same page. Where it persists
    /// is the host's business: the path below is the console's, and a host that has no such path (a phone)
    /// simply keeps the notes for the life of the process — the save is attempted and its failure is logged,
    /// because losing a fingerprint costs text on a page and must never cost the page.
    /// </summary>
    public sealed class CredentialNotes
    {
        private readonly object _sync = new object();
        private readonly string _path;
        private Dictionary<string, Note> _notes;

        public sealed class Note
        {
            public string Sha { get; set; }
            public string At { get; set; }

            // Certificates only: what it is and when it stops being one. The engine never
            // returns file bytes, so this is the only place the page can learn a subject —
            // it is recorded from the bytes at upload time and goes stale if the file is
            // replaced outside this console.
            public string Subject { get; set; }
            public string Expires { get; set; }
        }

        public CredentialNotes()
        {
            _path = Environment.GetEnvironmentVariable("HARNESS_CREDENTIALS_FILE") is string custom && custom.Length > 0
                ? custom
                : "/rt/appData/console_credentials.json";

            Load();
        }

        public static string Key(string engineId, string skill, string key) =>
            $"{engineId}|{skill}|{key}";

        public Note Get(string engineId, string skill, string key)
        {
            lock (_sync)
                return _notes.TryGetValue(Key(engineId, skill, key), out Note note) ? note : null;
        }

        public void Record(string engineId, string skill, string key, string sha)
        {
            lock (_sync)
            {
                _notes[Key(engineId, skill, key)] = new Note
                {
                    Sha = sha,
                    At = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
                };

                Save();
            }
        }

        /// <summary>Metadata for a stored file. Keyed apart from env keys: "file:" prefix.</summary>
        public void RecordFile(string engineId, string skill, string name, string sha, string subject, string expires)
        {
            Record(engineId, skill, "file:" + name, sha);

            lock (_sync)
            {
                if (_notes.TryGetValue(Key(engineId, skill, "file:" + name), out Note note))
                {
                    note.Subject = subject;
                    note.Expires = expires;

                    Save();
                }
            }
        }

        public Note GetFile(string engineId, string skill, string name) =>
            Get(engineId, skill, "file:" + name);

        public void Forget(string engineId, string skill, string key)
        {
            lock (_sync)
            {
                if (_notes.Remove(Key(engineId, skill, key)))
                    Save();
            }
        }

        /// <summary>The first 16 hex characters — enough to compare two values, useless to an attacker.</summary>
        public static string Fingerprint(string value) =>
            Fingerprint(System.Text.Encoding.UTF8.GetBytes(value ?? string.Empty));

        public static string Fingerprint(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return string.Empty;

            byte[] hash = System.Security.Cryptography.SHA256.HashData(bytes);

            return Convert.ToHexString(hash).Substring(0, 16).ToLowerInvariant();
        }

        private void Load()
        {
            try
            {
                _notes = File.Exists(_path)
                    ? JsonSerializer.Deserialize<Dictionary<string, Note>>(File.ReadAllText(_path))
                      ?? new Dictionary<string, Note>()
                    : new Dictionary<string, Note>();
            }
            catch (Exception exc)
            {
                // A corrupt notes file must not take the page down: it only costs the fingerprints.
                Console.Error.WriteLine($"[credentials] could not read {_path}: {exc.Message}");
                _notes = new Dictionary<string, Note>();
            }
        }

        private void Save()
        {
            try
            {
                string dir = Path.GetDirectoryName(_path);

                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                string tmp = _path + ".tmp";

                File.WriteAllText(tmp, JsonSerializer.Serialize(_notes, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, _path, overwrite: true);

                // Fingerprints are not secrets, but there is no reason to let another account on the box
                // read which credentials exist — the file lists them by name.
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception exc)
            {
                Console.Error.WriteLine($"[credentials] could not save {_path}: {exc.Message}");
            }
        }
    }
}
