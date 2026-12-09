using System;

namespace ES.Harness.Transport
{
    /// <summary>
    /// Turning a registry value into a listening port — and, just as important, a missing value into NO port.
    ///
    /// ⚠️ Why this exists: all three gRPC services used to do <c>int.Parse(registryValue)</c> inline to bind the
    /// plaintext listener. That made the plaintext port unavoidable — a box that should serve TLS only could
    /// not say so, because removing the key turned into <c>int.Parse(null)</c> and the service refused to
    /// start. On an internet-facing host the only way to close the unauthenticated port was then to stop the
    /// service. A listener you cannot turn off is a listener you cannot secure.
    /// </summary>
    public static class HarnessListenerPorts
    {
        /// <summary>
        /// True when <paramref name="value"/> names a usable TCP port. Absent, blank, malformed and
        /// out-of-range values are all "no listener", not "crash".
        /// </summary>
        public static bool TryParse(string value, out int port, out string reason)
        {
            port = 0;

            if (string.IsNullOrWhiteSpace(value))
            {
                reason = "not configured";
                return false;
            }

            if (!int.TryParse(value.Trim(), out int parsed))
            {
                reason = $"'{value.Trim()}' is not a number";
                return false;
            }

            if (parsed < 1 || parsed > 65535)
            {
                reason = $"{parsed} is outside 1-65535";
                return false;
            }

            port = parsed;
            reason = null;

            return true;
        }
    }
}
