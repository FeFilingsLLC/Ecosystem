using ES.Harness.Transport;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The plaintext listener is opt-in: "no value" has to mean "no listener", not "crash". These cases are the
    /// difference between an operator being able to close an unauthenticated port and having to stop the service.
    /// </summary>
    public class HarnessListenerPortsTests
    {
        [Fact]
        public void ANull_or_blank_value_means_no_listener()
        {
            Assert.False(HarnessListenerPorts.TryParse(null, out _, out string absent));
            Assert.Equal("not configured", absent);

            Assert.False(HarnessListenerPorts.TryParse("   ", out _, out string blank));
            Assert.Equal("not configured", blank);
        }

        [Fact]
        public void A_value_that_is_not_a_number_means_no_listener()
        {
            Assert.False(HarnessListenerPorts.TryParse("not-a-port", out _, out string reason));
            Assert.Contains("not a number", reason);
        }

        [Theory]
        [InlineData("0")]
        [InlineData("-1")]
        [InlineData("65536")]
        [InlineData("999999")]
        public void A_value_outside_the_port_range_means_no_listener(string value)
        {
            Assert.False(HarnessListenerPorts.TryParse(value, out _, out string reason));
            Assert.Contains("outside 1-65535", reason);
        }

        [Theory]
        [InlineData("9797", 9797)]
        [InlineData(" 59898 ", 59898)]
        [InlineData("1", 1)]
        [InlineData("65535", 65535)]
        public void A_usable_value_is_returned(string value, int expected)
        {
            Assert.True(HarnessListenerPorts.TryParse(value, out int port, out string reason));
            Assert.Equal(expected, port);
            Assert.Null(reason);
        }
    }
}
