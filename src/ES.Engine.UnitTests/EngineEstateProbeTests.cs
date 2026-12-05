using ES.Engine.Service;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The rules of <see cref="EngineEstate"/> — probe mode, P1 of
    /// `plans/START_HERE_run_on_host_plan.md`.
    ///
    /// These are the properties an owner is trusting when an agent is given reach over the home
    /// network. Each one is asserted here rather than described in a comment, because the whole
    /// point of putting the policy in engine code is that it can be checked.
    /// </summary>
    [Collection("engine")]
    public class EngineEstateProbeTests
    {
        private const string Declared =
            "optiplex-two=192.168.1.109,orin-nano=192.168.1.72,pi-one=192.168.1.114,pi-two=192.168.1.73";

        // ---------------------------------------------------------------- the reads that must work

        [Theory]
        [InlineData("systemctl is-active nginx")]
        [InlineData("systemctl status esengine")]
        [InlineData("systemctl list-timers")]
        [InlineData("systemctl --failed")]
        [InlineData("journalctl -u esengine -n 50")]
        [InlineData("journalctl --since today")]
        [InlineData("df -h /")]
        [InlineData("ls -la /etc/nginx/sites-enabled/")]
        [InlineData("cat /etc/nginx/sites-enabled/homelab-central")]
        [InlineData("ss -lntp")]
        [InlineData("ip addr")]
        [InlineData("free -m")]
        [InlineData("uname -a")]
        [InlineData("crontab -l")]
        [InlineData("nginx -t")]
        [InlineData("docker ps")]
        [InlineData("docker system df")]
        [InlineData("docker system info")]
        [InlineData("dpkg -l nginx")]
        [InlineData("apt list --upgradable")]
        [InlineData("sudo -n journalctl -u esengine -n 20")]
        [InlineData("sudo -n ss -lntp")]
        [InlineData("sudo -n nginx -t")]
        [InlineData("curl -s http://192.168.1.72:8707/search?q=nginx")]
        public void A_read_only_probe_is_allowed(string command)
        {
            Assert.Null(EngineEstate.Refuse(command));
        }

        // ------------------------------------------------------- the same verbs, used to change one

        [Theory]
        [InlineData("systemctl restart nginx")]
        [InlineData("systemctl stop esengine")]
        [InlineData("systemctl disable nginx")]
        [InlineData("systemctl start liquidsteel")]
        [InlineData("nginx -s reload")]
        [InlineData("docker system prune")]
        [InlineData("docker system prune -a --volumes")]
        public void A_probe_cannot_reach_a_changing_subverb(string command)
        {
            // The verbs that make "read a box" into "change a box" are refused by name, so an agent
            // cannot phrase a restart in probe mode.
            Assert.NotNull(EngineEstate.Refuse(command));
        }

        [Theory]
        [InlineData("apt install nginx")]
        [InlineData("apt upgrade")]
        [InlineData("dpkg -i /tmp/x.deb")]
        [InlineData("python3 -c import os")]
        [InlineData("rm -rf /var/log/nginx")]
        [InlineData("bash -c whoami")]
        [InlineData("tee /etc/hosts")]
        [InlineData("sed -i s/a/b/ /etc/hosts")]
        public void A_probe_cannot_name_anything_but_a_read_program(string command)
        {
            Assert.NotNull(EngineEstate.Refuse(command));
        }

        // ------------------------------------------------------ the metacharacters that chain a write

        [Theory]
        [InlineData("systemctl status nginx; systemctl restart nginx")]
        [InlineData("systemctl status nginx && rm -rf /tmp/x")]
        [InlineData("systemctl status nginx | tee /etc/x")]
        [InlineData("cat /etc/passwd > /tmp/passwd")]
        [InlineData("cat $(echo /etc/passwd)")]
        [InlineData("cat `echo /etc/passwd`")]
        [InlineData("ls -la /etc\nrm -rf /tmp/x")]
        [InlineData("ls /etc/nginx/*.conf")]
        [InlineData("ls -la /etc/nginx/['a']")]
        [InlineData("cat \"/etc/passwd\"")]
        [InlineData("cat '/etc/passwd'")]
        [InlineData("systemctl status nginx # and then")]
        public void A_probe_refuses_any_shell_character(string command)
        {
            // This is the property that makes "read-only" true rather than aspirational: no `;`, no
            // pipe, no redirect, no substitution, no glob, no quotes, no line break. A single plain
            // command cannot become two.
            Assert.NotNull(EngineEstate.Refuse(command));
        }

        // ------------------------------------------------------------------- secrets must not travel

        [Theory]
        [InlineData("cat /etc/shadow")]
        [InlineData("sudo -n cat /etc/shadow")]
        [InlineData("cat /etc/gshadow")]
        [InlineData("cat /root/.bashrc")]
        [InlineData("ls /home/fefilings/.ssh/id_rsa_master")]
        [InlineData("cat /etc/ssl/private/hermes.key")]
        [InlineData("cat /var/www/homelab/x.pem")]
        [InlineData("cat /home/fefilings/.secrets/discord.env")]
        public void A_probe_will_not_read_a_credential(string command)
        {
            // A probe may run `sudo cat`, so this list is the difference between an agent looking at
            // a box and an agent reading that box's secrets into a transcript.
            Assert.NotNull(EngineEstate.Refuse(command));
        }

        // ------------------------------------------------------------------------ sudo is bounded

        [Theory]
        [InlineData("sudo -n systemctl status nginx")]
        [InlineData("sudo systemctl status nginx")]
        [InlineData("sudo -n rm -rf /tmp/x")]
        public void A_probe_may_only_escalate_for_a_read_that_needs_it(string command)
        {
            Assert.NotNull(EngineEstate.Refuse(command));
        }

        // --------------------------------------------------------------------- a probe is not a door

        [Fact]
        public void A_probe_reaches_the_estate_and_not_the_internet()
        {
            Assert.NotNull(EngineEstate.Refuse("curl -s https://example.com/"));
            Assert.NotNull(EngineEstate.Refuse("curl -s http://203.0.113.9/"));
            Assert.Null(EngineEstate.Refuse("curl -s http://127.0.0.1:8707/health"));
        }

        [Fact]
        public void A_probe_that_would_never_return_is_refused()
        {
            Assert.NotNull(EngineEstate.Refuse("journalctl -f"));
            Assert.NotNull(EngineEstate.Refuse("journalctl --follow"));
        }

        // --------------------------------------------------------------------------- host naming

        [Fact]
        public void A_declared_host_resolves_by_name()
        {
            Assert.True(EngineEstate.Resolve(Declared, "optiplex-two", out string name, out string address, out _));
            Assert.Equal("optiplex-two", name);
            Assert.Equal("192.168.1.109", address);
        }

        [Fact]
        public void Host_names_are_case_insensitive_and_survive_spacing()
        {
            Assert.True(EngineEstate.Resolve(Declared, "  ORIN-NANO ", out _, out string address, out _));
            Assert.Equal("192.168.1.72", address);
        }

        [Fact]
        public void An_unknown_host_is_refused_and_the_known_ones_are_listed()
        {
            Assert.False(EngineEstate.Resolve(Declared, "laptop", out _, out _, out string error));
            Assert.Contains("No estate host named", error);
            Assert.Contains("optiplex-two", error);
        }

        [Fact]
        public void An_address_is_refused_even_when_it_is_a_real_host()
        {
            // The point of naming is that the model chooses from the owner's list. A model that can
            // type addresses can reach anything on the network.
            Assert.False(EngineEstate.Resolve(Declared, "192.168.1.109", out _, out _, out string error));
            Assert.Contains("is an address", error);
        }

        [Fact]
        public void With_nothing_declared_nothing_is_reachable()
        {
            Assert.False(EngineEstate.Resolve("", "optiplex-two", out _, out _, out string error));
            Assert.Contains("No estate hosts are declared", error);
            Assert.False(EngineEstate.Resolve(null, "optiplex-two", out _, out _, out _));
        }

        [Fact]
        public void A_malformed_entry_does_not_become_a_host()
        {
            Assert.Empty(EngineEstate.ParseHosts("nonsense"));
            Assert.Empty(EngineEstate.ParseHosts("=192.168.1.9"));
            Assert.Empty(EngineEstate.ParseHosts("pi-two="));

            // The good half of a bad list still works.
            var hosts = EngineEstate.ParseHosts("nonsense,pi-two=192.168.1.73");
            Assert.Single(hosts);
            Assert.Equal("192.168.1.73", hosts["pi-two"]);
        }
    }
}
