using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ES.Web.Central.Services
{
    /// <summary>
    /// The board's bearer token, as this console holds it: <c>~/.secrets/harness/&lt;secret&gt;.token</c>, 0600.
    ///
    /// Until now that file could only be created over SSH — the console read it and refused to start a
    /// request without it, which on a fresh container stack meant a Board page that could not work and no
    /// way to fix it from the page. This class is the write side: paste a token, it lands where every other
    /// console credential lives.
    ///
    /// ⚠️ Write-only, like the rest of the credentials surface: the value is never returned, never logged,
    /// and the page shows a truncated SHA-256 so two tokens can be told apart without either being shown.
    /// </summary>
    public sealed class BoardTokenStore
    {
        private static readonly Regex VALID_NAME = new Regex(@"^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.Compiled);

        private readonly object _sync = new object();
        private readonly string _root;

        public BoardTokenStore()
        {
            string home = Environment.GetEnvironmentVariable("HOME");

            if (string.IsNullOrWhiteSpace(home))
                home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            if (string.IsNullOrWhiteSpace(home))
                home = Path.GetTempPath();

            _root = Path.Combine(home, ".secrets", "harness");
        }

        public sealed record Status(bool Set, string Fingerprint, string Path, string Mode, string Detail);

        public Status Read(string secret)
        {
            string path = PathFor(secret);

            if (path == null)
                return new Status(false, null, null, null, $"not a usable secret name: [{secret}]");

            try
            {
                if (!File.Exists(path))
                    return new Status(false, null, path, null, "no token yet — paste the board's token below");

                string token = File.ReadAllText(path).Trim();

                return token.Length == 0
                    ? new Status(false, null, path, Mode(path), "the token file is empty")
                    : new Status(true, Fingerprint(token), path, Mode(path), null);
            }
            catch (Exception exc)
            {
                return new Status(false, null, path, null, exc.Message);
            }
        }

        /// <summary>Write the token. Returns the same status the read would.</summary>
        public Status Save(string secret, string token)
        {
            string path = PathFor(secret);

            if (path == null)
                return new Status(false, null, null, null, $"not a usable secret name: [{secret}]");

            string value = (token ?? string.Empty).Trim();

            if (value.Length == 0)
                return new Status(false, null, path, null, "a token is needed");

            if (value.Any(c => char.IsWhiteSpace(c)))
                return new Status(false, null, path, null, "a token cannot contain spaces or line breaks — paste just the value");

            lock (_sync)
            {
                try
                {
                    string directory = Path.GetDirectoryName(path);

                    if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                    {
                        Directory.CreateDirectory(directory);

                        if (!OperatingSystem.IsWindows())
                            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    }

                    // Write beside the target and rename: a reader never sees half a token, and a failure
                    // leaves the previous one intact.
                    string temporary = path + ".writing";

                    File.WriteAllText(temporary, value + "\n");

                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);

                    File.Move(temporary, path, overwrite: true);

                    Console.Error.WriteLine($"[board-token] wrote {path} ({value.Length} chars)");

                    return new Status(true, Fingerprint(value), path, Mode(path), null);
                }
                catch (Exception exc)
                {
                    return new Status(false, null, path, null, exc.Message);
                }
            }
        }

        public Status Clear(string secret)
        {
            string path = PathFor(secret);

            if (path == null)
                return new Status(false, null, null, null, $"not a usable secret name: [{secret}]");

            lock (_sync)
            {
                try
                {
                    if (File.Exists(path))
                        File.Delete(path);

                    return new Status(false, null, path, null, "cleared");
                }
                catch (Exception exc)
                {
                    return new Status(false, null, path, null, exc.Message);
                }
            }
        }

        /// <summary>
        /// The row's TokenSecret becomes a file name, so it is validated before it is used — a row cannot
        /// steer this at another directory.
        /// </summary>
        private string PathFor(string secret)
        {
            if (string.IsNullOrWhiteSpace(secret) || !VALID_NAME.IsMatch(secret.Trim().ToLowerInvariant()))
                return null;

            return Path.Combine(_root, secret.Trim().ToLowerInvariant() + ".token");
        }

        public static string Fingerprint(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;

            byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value));

            return Convert.ToHexString(hash).Substring(0, 16).ToLowerInvariant();
        }

        private static string Mode(string path)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                    return null;

                UnixFileMode mode = File.GetUnixFileMode(path);

                return (mode & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) != 0
                    ? "loose — readable beyond the owner"
                    : "0600";
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
