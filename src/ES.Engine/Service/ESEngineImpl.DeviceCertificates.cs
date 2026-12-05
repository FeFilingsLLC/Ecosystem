using System;
using System.IO;
using System.Threading.Tasks;
using ES.Proto.Engine;
using Fe.Proto.Clients;
using Grpc.Core;
using ProtoStatus = Fe.Proto.Clients.Status;

namespace ES.Engine.Service
{
    /// <summary>
    /// Device certificates for the harness TLS listener: issued from the estate CA, handed over once.
    ///
    /// A separate partial from the SSH certificate RPCs on purpose — different authority (TLS CA, not the SSH user
    /// CA), different lifetime (ten years with a deny list, not thirty minutes), different destination (a phone or a
    /// laptop, not a shell session).
    /// </summary>
    public partial class ESEngineImpl
    {
        /// <summary>
        /// The secrets root, resolved the same way the skill store and the SSH CA resolve it, so the TLS CA sits
        /// beside them (`&lt;secrets&gt;/ca/tls-ca.key`).
        /// </summary>
        private static string SecretsRoot() =>
            Path.GetDirectoryName(SkillConfigStore.CreateDefault().Directory.TrimEnd('/', '\\'));

        public override Task<DeviceCertReply> IssueDeviceCertificate(DeviceCertRequest request, ServerCallContext context)
        {
            try
            {
                DeviceCertificateAuthority.Result result =
                    DeviceCertificateAuthority.Issue(SecretsRoot(), request?.Name ?? string.Empty, request?.Days ?? 0);

                if (!result.Ok)
                {
                    return Task.FromResult(new DeviceCertReply
                    {
                        Status = new ProtoStatus { Success = false, Messages = { result.Error } }
                    });
                }

                return Task.FromResult(new DeviceCertReply
                {
                    Status = new ProtoStatus { Success = true },
                    P12Base64 = result.P12Base64,
                    Password = result.Password,
                    Fingerprint = result.Fingerprint,
                    Subject = result.Subject,
                    // X509Certificate2.NotAfter is a LOCAL DateTime; the DateTimeOffset(DateTime, TimeSpan) ctor
                    // rejects a local value with a different offset, which is exactly the exception that came back
                    // through the console as "issuing failed: The UTC Offset of the local dateTime parameter does
                    // not match the offset argument".
                    Notafterunix = new DateTimeOffset(
                        DateTime.SpecifyKind(result.NotAfter.ToUniversalTime(), DateTimeKind.Utc)).ToUnixTimeSeconds()
                });
            }
            catch (Exception exc)
            {
                return Task.FromResult(new DeviceCertReply
                {
                    Status = new ProtoStatus { Success = false, Messages = { "issuing failed: " + exc.Message } }
                });
            }
        }
    }
}
