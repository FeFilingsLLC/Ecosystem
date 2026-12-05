using ES.Engine.Service;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// What a probe may read with.
    ///
    /// The allow-list is the whole of probe mode's power, so adding to it is a change to a refusal and gets
    /// a test. `grep` earned its place the hard way: refused it, the CTO agent read an 11 KB page through
    /// `cat` to find one row and carried the whole thing in its context for the rest of the run — the
    /// refusal did not prevent the read, it only made it expensive. What is asserted here is that the list
    /// grew by readers and nothing else.
    /// </summary>
    public class EngineEstateProbeReadTests
    {
        [Fact]
        public void A_probe_may_read_with_grep_and_rg()
        {
            Assert.Null(EngineEstate.Refuse("grep -n 446 /home/fefilings/business-kb/infrastructure/home-network.md"));
            Assert.Null(EngineEstate.Refuse("rg -n deprecated /home/fefilings/repos"));
            Assert.Null(EngineEstate.Refuse("stat /etc/nginx/nginx.conf"));
            Assert.Null(EngineEstate.Refuse("file /var/www/homelab/index.html"));
        }

        [Fact]
        public void But_a_quoted_pattern_is_still_refused()
        {
            // ⚠️ Worth knowing rather than discovering: the probe rule bans quotes with the rest of the shell
            // characters, so `grep -n "two words" file` is refused where `grep -n word file` is not. The
            // refusal message says so. Simplifying that rule means reasoning about every character again,
            // which is the trade the rule was chosen over.
            Assert.NotNull(EngineEstate.Refuse("rg -n \"deprecated calls\" /home/fefilings/repos"));
        }

        [Fact]
        public void And_escalate_for_a_read_that_needs_root()
        {
            Assert.Null(EngineEstate.Refuse("sudo -n grep -c Listen /etc/nginx/nginx.conf"));
        }

        [Fact]
        public void But_the_list_grew_by_readers_only()
        {
            // ⚠️ The point of the addition, and the way it could go wrong: everything that changes a box is
            // still refused in probe mode, whether or not it is a program that can also read.
            Assert.NotNull(EngineEstate.Refuse("rm -f /tmp/x"));
            Assert.NotNull(EngineEstate.Refuse("tee /etc/nginx/nginx.conf"));
            Assert.NotNull(EngineEstate.Refuse("sed -i s/a/b/ /tmp/x"));
            Assert.NotNull(EngineEstate.Refuse("find / -name x -delete"));
            Assert.NotNull(EngineEstate.Refuse("grep -n a /tmp/x > /tmp/out"));
        }
    }
}