using System;
using System.Net;
using System.Net.Sockets;

namespace ES.Proto
{
    /// <summary>
    /// Whether a connection's endpoint is on this network. **The one definition of "local" in the estate.**
    ///
    /// WHY IT LIVES HERE, of all places. The rule decides whether attaching a file to a run needs a warning
    /// (the owner's decision: warn by connection type; a locally hosted model gets NO warning), so it is a
    /// security-relevant rule, and three components have to agree about it — the engine (which resolves
    /// attachments), the proxy, and the console (which shows the warning). `ES.Proto` is the only assembly
    /// all three reference, and a rule that exists twice is worse than a slightly odd home: the two copies
    /// drift, and the one that drifts is the one that lets a file leave the estate quietly.
    ///
    /// `ES.Engine.Service.EngineAttachments.IsLocalEndpoint` delegates here rather than keeping its own
    /// copy; the console calls this directly. Do NOT write a second classifier anywhere.
    /// </summary>
    public static class EndpointLocality
    {
        /// <summary>
        /// Whether a connection's endpoint URL is on this network.
        ///
        /// ⚠️ Decided from the ADDRESS, not from a list of known hosts: a connection someone adds in the
        /// console tomorrow has to classify itself, and a list would quietly stop covering the estate.
        ///
        /// ⚠️ **Anything it cannot tell is HOSTED.** That is the direction that warns. The other way round
        /// would silently ship a person's file to a third party because a URL was odd.
        /// </summary>
        public static bool IsLocalEndpoint(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return false;

            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri parsed))
                return false;

            return IsLocalHost(parsed.Host);
        }

        /// <summary>
        /// Whether a host name or address is on this network.
        ///
        /// A locally hosted connection is the LAN — RFC1918, loopback, link-local, a `.local`/`.lan` name,
        /// or a bare single-label host name like `the inference host` (which cannot resolve off this network).
        /// </summary>
        public static bool IsLocalHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
                return false;

            host = host.Trim().Trim('[', ']');

            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
                return true;

            if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
                return true;

            if (IPAddress.TryParse(host, out IPAddress address))
                return IsPrivateAddress(address);

            // No dot at all: a name that cannot be resolved off this network.
            return !host.Contains(".");
        }

        /// <summary>The private, loopback and link-local ranges, v4 and v6.</summary>
        public static bool IsPrivateAddress(IPAddress address)
        {
            if (address == null || IPAddress.IsLoopback(address))
                return address != null;

            byte[] bytes = address.GetAddressBytes();

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                return bytes[0] == 10
                       || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                       || (bytes[0] == 192 && bytes[1] == 168)
                       || (bytes[0] == 169 && bytes[1] == 254)
                       || bytes[0] == 127;
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal)
                    return true;

                return (bytes[0] & 0xFE) == 0xFC;      // fc00::/7, unique local
            }

            return false;
        }
    }
}
