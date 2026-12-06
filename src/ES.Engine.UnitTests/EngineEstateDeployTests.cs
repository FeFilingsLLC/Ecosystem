using ES.Engine.Service;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The deployment permission: what an agent may do to the exposed surface, and where.
    ///
    /// A vhost used to be the owner's alone — the estate's doctrine said so, and the refusal list enforced
    /// it. Deploying a service is now agent work, so the line moved, and these tests are the line: a host the
    /// owner has named (ESTATEDEPLOYHOSTS) may be deployed to, every other host is untouched by it, and the
    /// things that are not deployment at all stay refused everywhere.
    /// </summary>
    public class EngineEstateDeployTests
    {
        const string VHOST_WRITE = "sudo -n tee /etc/nginx/sites-available/minesweeper";
        const string VHOST_ENABLE = "sudo -n ln -sf /etc/nginx/sites-available/minesweeper /etc/nginx/sites-enabled/minesweeper";
        const string NGINX_RELOAD = "sudo -n systemctl reload nginx";

        [Fact]
        public void A_vhost_is_refused_on_a_host_the_owner_has_not_opened()
        {
            Assert.NotNull(EngineEstate.RefuseExec(VHOST_WRITE, deployOpen: false));
            Assert.NotNull(EngineEstate.RefuseExec(VHOST_ENABLE, deployOpen: false));
            Assert.NotNull(EngineEstate.RefuseExec(NGINX_RELOAD, deployOpen: false));
        }

        [Fact]
        public void And_allowed_on_one_he_has()
        {
            Assert.Null(EngineEstate.RefuseExec(VHOST_WRITE, deployOpen: true));
            Assert.Null(EngineEstate.RefuseExec(VHOST_ENABLE, deployOpen: true));
            Assert.Null(EngineEstate.RefuseExec(NGINX_RELOAD, deployOpen: true));
        }

        [Fact]
        public void Forgetting_to_say_the_host_refuses_the_exposed_surface()
        {
            // ⚠️ The default has to be the safe one: a caller that has not worked out which host this is must
            // not get the permission by omission. This is the whole reason the parameter is optional.
            Assert.NotNull(EngineEstate.RefuseExec(VHOST_WRITE));
            Assert.NotNull(EngineEstate.RefuseExec(NGINX_RELOAD));
        }

        [Fact]
        public void TLS_the_authority_and_the_firewall_are_refused_even_where_deployment_is_open()
        {
            // None of these is deployment. They are the pieces that decide what the exposure MEANS, and they
            // stay the owner's on every host, opened or not.
            Assert.NotNull(EngineEstate.RefuseExec("sudo -n cp cert.pem /etc/nginx/ssl/site.pem", deployOpen: true));
            Assert.NotNull(EngineEstate.RefuseExec("sudo -n tee /etc/letsencrypt/renewal/site.conf", deployOpen: true));
            Assert.NotNull(EngineEstate.RefuseExec("~/ops/ca/fe-ca.py sign", deployOpen: true));
            Assert.NotNull(EngineEstate.RefuseExec("sudo -n ufw allow 9595", deployOpen: true));
            Assert.NotNull(EngineEstate.RefuseExec("sudo -n tee /var/www/homelab/services.json", deployOpen: true));
        }

        [Fact]
        public void The_harness_itself_and_taking_the_host_down_stay_refused()
        {
            Assert.NotNull(EngineEstate.RefuseExec("sudo -n systemctl restart esengine", deployOpen: true));
            Assert.NotNull(EngineEstate.RefuseExec("sudo -n reboot", deployOpen: true));
        }

        [Fact]
        public void The_patch_tool_asks_the_same_question()
        {
            // patch_on_host writes a file by path, so the same permission has to hold there — otherwise the
            // one way round the refusal would be the other tool.
            Assert.False(EngineEstate.TryPatchPath("/etc/nginx/sites-available/minesweeper", out _, out _, deployOpen: false));
            Assert.True(EngineEstate.TryPatchPath("/etc/nginx/sites-available/minesweeper", out _, out _, deployOpen: true));

            Assert.False(EngineEstate.TryPatchPath("/etc/nginx/ssl/site.pem", out _, out _, deployOpen: true));
            Assert.False(EngineEstate.TryPatchPath("/var/www/homelab/services.json", out _, out _, deployOpen: true));
        }

        [Fact]
        public void Deploying_a_service_still_needs_the_snapshot_gate()
        {
            // A vhost write is a service change like any other: the snapshot rule is about having a way back,
            // and nothing about deployment is exempt from it.
            Assert.True(EngineEstate.ChangesAService("sudo -n systemctl start minesweeper"));
            Assert.True(EngineEstate.ChangesAService("sudo -n systemctl reload nginx"));
        }
    }
}