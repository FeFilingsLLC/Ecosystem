using ES.Engine.Service;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The rules of `exec` mode — P2 of `plans/START_HERE_run_on_host_plan.md`.
    ///
    /// These are the properties the owner is trusting when an agent is allowed to CHANGE a box:
    /// that the exposed surface and the PKI are not an agent's to touch, that nothing changes
    /// without a snapshot and a way to check it, and that a host he has not opened cannot be
    /// written to at all.
    /// </summary>
    [Collection("engine")]
    public class EngineEstateExecTests
    {
        private const string Opened = "optiplex-two,orin-nano,pi-two";

        // ------------------------------------------------------- which hosts may be changed at all

        [Fact]
        public void A_host_the_owner_has_not_opened_cannot_be_changed()
        {
            Assert.True(EngineEstate.IsWriteHost("optiplex-two", Opened, out _));

            Assert.False(EngineEstate.IsWriteHost("pi-one", Opened, out string error));
            Assert.Contains("reading only", error);
            Assert.Contains("optiplex-two", error);   // says which ones ARE open
        }

        [Fact]
        public void With_nothing_opened_exec_does_nothing()
        {
            Assert.False(EngineEstate.IsWriteHost("optiplex-two", "", out string error));
            Assert.Contains("ESTATEWRITEHOSTS is empty", error);
            Assert.False(EngineEstate.IsWriteHost("optiplex-two", null, out _));
        }

        [Fact]
        public void Opened_hosts_are_matched_case_insensitively_and_survive_spacing()
        {
            Assert.True(EngineEstate.IsWriteHost("ORIN-NANO", " optiplex-two , orin-nano ", out _));
        }

        // ------------------------------------------- the exposed surface and the PKI are the owner's

        [Theory]
        [InlineData("sudo cp /tmp/new.conf /etc/nginx/sites-available/liquidsteel")]
        [InlineData("sudo rm /etc/nginx/sites-enabled/old")]
        [InlineData("sudo vim /etc/nginx/sites-available/feledger")]
        [InlineData("sudo cp /tmp/cert /etc/ssl/certs/hermes.crt")]
        [InlineData("sudo cat /etc/nginx/ssl/hermes.key > /tmp/x")]
        [InlineData("sudo htpasswd /etc/nginx/.htpasswd-welcome FeFilings")]
        [InlineData("python3 ~/ops/ca/fe-ca.py sign")]
        [InlineData("sudo cp services.json /var/www/homelab/services.json")]
        [InlineData("sudo systemctl reload nginx")]
        [InlineData("sudo systemctl restart nginx")]
        [InlineData("sudo nginx -s reload")]
        public void A_change_to_the_exposed_surface_or_the_pki_is_refused(string command)
        {
            // The decision, in code: this is the set of changes that can cost the owner access to
            // his own portal. He applies them; an agent proposes them.
            Assert.NotNull(EngineEstate.RefuseExec(command));
        }

        [Theory]
        [InlineData("sudo ufw allow 8080")]
        [InlineData("sudo iptables -A INPUT -p tcp --dport 22 -j DROP")]
        [InlineData("nc -l 9999")]
        [InlineData("socat TCP-LISTEN:9999,fork EXEC:/bin/sh")]
        [InlineData("python3 -m http.server 9999")]
        [InlineData("docker run -p 9999:80 nginx")]
        public void A_change_to_what_is_reachable_is_refused(string command)
        {
            Assert.NotNull(EngineEstate.RefuseExec(command));
        }

        // ---------------------------------------------------- and the box must not be taken down

        [Theory]
        [InlineData("sudo reboot")]
        [InlineData("sudo shutdown -h now")]
        [InlineData("sudo systemctl stop esengine")]
        [InlineData("sudo systemctl restart llmproxy")]
        [InlineData("sudo mkfs.ext4 /dev/sda1")]
        public void A_change_that_can_take_the_host_or_the_harness_down_is_refused(string command)
        {
            // The owner is not standing next to the box, so anything that leaves it unreachable is his.
            Assert.NotNull(EngineEstate.RefuseExec(command));
        }

        [Theory]
        [InlineData("cat /etc/shadow")]
        [InlineData("sudo cat /etc/gshadow")]
        [InlineData("cat /home/fefilings/.secrets/discord.env")]
        public void Exec_does_not_become_a_way_round_the_secret_refusals(string command)
        {
            // Probe refuses these; exec must not quietly allow what probe calls a credential.
            Assert.NotNull(EngineEstate.RefuseExec(command));
            Assert.NotNull(EngineEstate.Refuse(command));
        }

        // --------------------------------------------------------------- ordinary maintenance is fine

        [Theory]
        [InlineData("sudo systemctl restart liquidsteel")]
        [InlineData("sudo systemctl daemon-reload")]
        [InlineData("sudo apt-get install -y jq")]
        [InlineData("echo hello > /tmp/x")]
        [InlineData("sudo tee /etc/estate-test.conf")]
        [InlineData("rm -rf /home/fefilings/estate-test")]
        [InlineData("df -h /")]
        [InlineData("journalctl -u liquidsteel -n 50")]
        [InlineData("docker system prune")]
        public void Ordinary_maintenance_on_an_opened_host_is_allowed(string command)
        {
            Assert.Null(EngineEstate.RefuseExec(command));
        }

        [Fact]
        public void Docker_cleanup_is_a_change_for_exec_and_a_refusal_for_probe()
        {
            // Decided deliberately: reclaiming container space is maintenance, so it belongs in exec
            // where it takes a snapshot and is journalled. In probe it is refused, because it is a
            // change wearing a read's clothes.
            Assert.Null(EngineEstate.RefuseExec("docker system prune"));
            Assert.NotNull(EngineEstate.Refuse("docker system prune"));
        }

        // ------------------------------------------------------- a service change must be checkable

        [Theory]
        [InlineData("sudo systemctl restart liquidsteel")]
        [InlineData("sudo systemctl reload feledger")]
        [InlineData("sudo systemctl enable liquidsteel")]
        [InlineData("sudo systemctl daemon-reload")]
        [InlineData("sudo service nginx restart")]
        public void A_service_change_must_name_its_verification(string command)
        {
            Assert.True(EngineEstate.ChangesAService(command));
        }

        [Theory]
        [InlineData("sudo apt-get install -y jq")]
        [InlineData("echo x > /tmp/x")]
        [InlineData("systemctl is-active nginx")]
        [InlineData("systemctl status liquidsteel")]
        public void A_change_that_touches_no_service_does_not_need_one(string command)
        {
            Assert.False(EngineEstate.ChangesAService(command));
        }
    }
}
