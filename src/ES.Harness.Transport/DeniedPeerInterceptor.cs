using System;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Core.Interceptors;

namespace ES.Harness.Transport
{
    /// <summary>
    /// Refuses calls from a peer whose certificate is on the deny list.
    ///
    /// ⚠️ WHY THIS IS AN INTERCEPTOR AND NOT PART OF THE TLS HANDSHAKE. Grpc.Core's `SslServerCredentials` performs
    /// the client-certificate check itself and exposes no verify callback (the same limitation that forces the
    /// server's trust store to be read at start-up). So a revoked certificate still completes the handshake and is
    /// then refused before any method body runs — which is the useful part: the call never reaches the service.
    ///
    /// ⚠️ THE IDENTITY IS THE CERTIFICATE'S CN, not its fingerprint: the transport exposes `x509_common_name` and
    /// nothing else. See <see cref="Keyring.IsDeniedName"/> for why that is still a usable identity.
    ///
    /// The deny list is read per call, so revoking a device takes effect immediately and needs no restart.
    /// </summary>
    public sealed class DeniedPeerInterceptor : Interceptor
    {
        private readonly string _service;

        public DeniedPeerInterceptor(string service)
        {
            _service = service;
        }

        private void Check(ServerCallContext context)
        {
            string peerName = null;
            string diagnosis = "no auth context";

            try
            {
                AuthContext auth = context.AuthContext;

                if (auth != null)
                {
                    diagnosis = $"authenticated={auth.IsPeerAuthenticated}, properties=[{Describe(auth)}]";

                    foreach (AuthProperty property in auth.PeerIdentity)
                    {
                        if (string.Equals(property.Name, auth.PeerIdentityPropertyName, StringComparison.Ordinal))
                        {
                            peerName = property.Value;
                            break;
                        }
                    }
                }
            }
            catch (Exception exc)
            {
                // Reading the peer identity may not fail a call; it may be reported.
                diagnosis = "unreadable: " + exc.GetType().Name + ": " + exc.Message;
            }

            if (string.IsNullOrWhiteSpace(peerName))
            {
                // Nothing to check. Say so when a deny list exists, because "revoked but still working" is
                // otherwise indistinguishable from "the interceptor never ran" — which is exactly how this
                // check sat unproven for a day.
                if (Keyring.HasDenyEntries())
                {
                    Console.Error.WriteLine(
                        $"[harness-tls] '{_service}': a deny list exists but this call carried no peer identity " +
                        $"({diagnosis}) — the deny list cannot be enforced here");
                }

                return;
            }

            if (Keyring.IsDeniedName(peerName))
            {
                Console.Error.WriteLine(
                    $"[harness-tls] refused a call to '{_service}' from denied peer '{peerName}'");

                throw new RpcException(new Status(StatusCode.PermissionDenied,
                    "this client certificate has been revoked"));
            }
        }

        private static string Describe(AuthContext auth)
        {
            if (auth == null) return "no auth context";

            var names = new System.Collections.Generic.List<string>();

            foreach (AuthProperty property in auth.PeerIdentity)
                names.Add(property.Name);

            return names.Count == 0 ? "none" : string.Join(",", names);
        }

        public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
            TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
        {
            Check(context);
            return continuation(request, context);
        }

        // Streaming handlers are deliberately not overridden: this Grpc.Core version constrains them with
        // `where TRequest : class`, which an interceptor cannot satisfy generically without boxing every message.
        // The engine's console surface is unary; if a streaming method is ever exposed, its denial has to be
        // checked inside the method, and that is written down in operations/known-gotchas.md rather than assumed.
    }
}
