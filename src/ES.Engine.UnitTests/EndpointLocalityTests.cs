using ES.Proto;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The one definition of "local" — <see cref="EndpointLocality"/>.
    ///
    /// ⚠️ This is a SECURITY rule, not a convenience: it decides whether attaching a file needs a warning
    /// that the file is leaving the estate (the owner's decision — warn by connection type, a locally hosted
    /// model gets none). The rule moved out of <c>EngineAttachments</c> into `ES.Proto` so the console and
    /// the engine share exactly one copy; these tests pin the behaviour so the move cannot have changed it,
    /// and so a future edit has to fail here before it can quietly make a hosted model look local.
    ///
    /// ⚠️ The direction of the fallback is the point: anything it cannot place is HOSTED, because a wrong
    /// "local" ships a person's file to a third party with no warning.
    /// </summary>
    public class EndpointLocalityTests
    {
        // ---- addresses -------------------------------------------------------

        [Theory]
        [InlineData("10.0.0.5")]              // 10/8
        [InlineData("172.16.4.4")]            // 172.16/12 — the low edge
        [InlineData("172.31.255.254")]        // …and the high edge
        [InlineData("192.0.2.111")]         // the inference host, where the LAN model runs
        [InlineData("169.254.10.10")]         // link-local
        [InlineData("127.0.0.1")]             // loopback
        [InlineData("::1")]                   // v6 loopback
        [InlineData("fc00::1")]               // v6 unique-local
        [InlineData("fe80::1")]               // v6 link-local
        public void A_private_or_loopback_address_is_local(string host)
        {
            // ⚠️ Through the HOST, not the URL: an IPv6 host in a URL needs brackets, and this is a test of
            // the classifier rather than of URI parsing. The URL path is exercised by the two facts below.
            Assert.True(EndpointLocality.IsLocalHost(host));
        }

        [Theory]
        [InlineData("8.8.8.8")]
        [InlineData("172.32.0.1")]            // just OUTSIDE 172.16/12 — the boundary the mask gets wrong
        [InlineData("11.0.0.1")]              // just outside 10/8
        [InlineData("193.168.1.1")]           // one octet off the LAN, and NOT ours
        [InlineData("2001:4860:4860::8888")]  // public v6
        public void A_public_address_is_hosted(string host)
        {
            Assert.False(EndpointLocality.IsLocalHost(host));
        }

        // ---- names -----------------------------------------------------------

        [Theory]
        [InlineData("localhost")]
        [InlineData("inference-host")]                // a bare single-label name cannot resolve off this network
        [InlineData("orin-nano")]
        [InlineData("whatever.local")]
        [InlineData("whatever.lan")]
        [InlineData("host.internal")]
        public void A_local_name_is_local(string host)
        {
            Assert.True(EndpointLocality.IsLocalHost(host));
        }

        [Theory]
        [InlineData("openrouter.ai")]
        [InlineData("api.openai.com")]
        [InlineData("xno-domain.com")]        // not to be confused with a single-label name
        [InlineData("local.evil.example")]    // ends ".example", not ".local"
        [InlineData("example.local.evil.com")]// contains ".local" but is not under it
        public void A_routable_name_is_hosted(string host)
        {
            Assert.False(EndpointLocality.IsLocalHost(host));
        }

        // ---- the two real connections in the estate --------------------------

        [Fact]
        public void The_lan_model_on_the_EVO_X2_is_local()
        {
            Assert.True(EndpointLocality.IsLocalEndpoint("http://192.0.2.111:11434/v1/chat/completions"));
        }

        [Fact]
        public void OpenRouter_is_hosted()
        {
            Assert.False(EndpointLocality.IsLocalEndpoint("https://openrouter.ai/api/v1/chat/completions"));
        }

        // ---- the fallback ----------------------------------------------------

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("not a url")]
        [InlineData("///")]
        public void Anything_it_cannot_place_is_hosted(string url)
        {
            Assert.False(EndpointLocality.IsLocalEndpoint(url));
        }
    }
}
