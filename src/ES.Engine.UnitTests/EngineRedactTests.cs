using System;
using System.IO;
using ES.Engine.Service;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The scrubber that keeps credentials out of a tool result.
    ///
    /// Two shapes now, and the second one is the reason these tests exist: a credential was
    /// always a KEY=value line in a skill's .env file, but a .pem for ssh is a real file under
    /// &lt;secrets&gt;/skills/&lt;skill&gt;/. `cat` on it used to pass straight through — the
    /// easy case the whole mechanism exists to stop.
    ///
    /// It stays a seatbelt, not a boundary: a command can base64 or re-encode anything. What is
    /// asserted here is only that the obvious read is scrubbed and that the markers which make
    /// a transcript readable survive.
    /// </summary>
    public class EngineRedactTests : IDisposable
    {
        private readonly string _root;

        public EngineRedactTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "redact-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(Path.Combine(_root, "skills", "demo"));
        }

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch { /* best effort */ }
        }

        private void Env(string text) =>
            File.WriteAllText(Path.Combine(_root, "skills", "demo.env"), text);

        private void KeyFile(string name, string text) =>
            File.WriteAllText(Path.Combine(_root, "skills", "demo", name), text);

        [Fact]
        public void A_value_in_a_skill_env_file_is_scrubbed()
        {
            Env("GITHUB_WORK_TOKEN=ghp_abcdefghijklmnop\nSMTP_HOST=mail.example.com\n");

            string text = EngineTerminal.Redact("before ghp_abcdefghijklmnop after", _root);

            Assert.DoesNotContain("ghp_abcdefghijklmnop", text);
            Assert.Contains("[redacted]", text);
        }

        [Fact]
        public void The_body_of_a_stored_key_is_scrubbed_and_its_markers_survive()
        {
            const string body = "MIIEowIBAAKCAQEAu1SU1LfVLPHCozMxH2Mo4lgOEePzNm0tRgeLezV6ffAt0gunVTLw7onLRnrq0";
            KeyFile("ec2-prod.pem", "-----BEGIN RSA PRIVATE KEY-----\n" + body + "\n-----END RSA PRIVATE KEY-----\n");

            string text = EngineTerminal.Redact("$ cat ec2-prod.pem\n-----BEGIN RSA PRIVATE KEY-----\n" + body +
                                                "\n-----END RSA PRIVATE KEY-----", _root);

            Assert.DoesNotContain(body, text);
            Assert.Contains("[redacted]", text);

            // The markers are not secret, and keeping them is what lets a transcript still say
            // what kind of thing was read.
            Assert.Contains("BEGIN RSA PRIVATE KEY", text);
        }

        [Fact]
        public void A_short_line_in_a_key_file_is_not_treated_as_a_secret()
        {
            // A kubeconfig and a YAML file contain short structural lines; redacting those
            // would turn ordinary output to noise and teach everyone to ignore [redacted].
            KeyFile("config.yaml", "apiVersion: v1\nkind: Config\ncurrent-context: prod\n");

            string text = EngineTerminal.Redact("apiVersion: v1\nkind: Config", _root);

            Assert.Equal("apiVersion: v1\nkind: Config", text);
        }

        [Fact]
        public void A_short_env_value_is_left_alone()
        {
            Env("SMTP_PORT=587\n");

            Assert.Equal("port 587", EngineTerminal.Redact("port 587", _root));
        }
    }
}
