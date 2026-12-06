using ES.Proto.Skills;
using Fe.Core;
using Grpc.Core;
using System;
using System.Threading.Tasks;

namespace ES.Engine.Service
{
    /// <summary>
    /// Short-lived SSH certificates: ask what the CA is, and sign a stored public key.
    ///
    /// Both calls describe the CA in the reply, so a console can show the fingerprint and the
    /// TrustedUserCAKeys line without a second round trip — and so a refusal (no CA, not a
    /// public key, no principals) still comes with the thing the operator needs to fix it.
    /// </summary>
    public partial class ESEngineImpl
    {
        #region Members

        private static SkillCertificateAuthority _certificateAuthority = null;

        #endregion

        #region Properties

        internal static SkillCertificateAuthority CertificateAuthority
        {
            get { return _certificateAuthority; }
        }

        #endregion

        #region Initialization

        private void InitializeCertificateAuthority()
        {
            try
            {
                _certificateAuthority = SkillCertificateAuthority.CreateDefault();

                // Deliberately NOT created here: a key that appears on every engine the moment
                // this build is deployed is a decision nobody made. Ensure() runs on first issue.
                Logging.Info(_certificateAuthority.Exists
                    ? $"SSH certificate authority is at [{_certificateAuthority.PrivateKeyPath}]"
                    : "No SSH certificate authority yet; one is created the first time a certificate is issued");
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to initialize the SSH certificate authority", exc);
            }
        }

        #endregion

        #region RPC

        public override Task<SkillCertificateReply> GetCertificateAuthority(SkillConfigRequest request, ServerCallContext context)
        {
            if (_certificateAuthority == null)
                return Task.FromResult(new SkillCertificateReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { "Certificate issuing is not available on this engine" } }
                });

            CertificateAuthorityInfo info = _certificateAuthority.Describe();

            return Task.FromResult(new SkillCertificateReply()
            {
                Status = new Fe.Proto.Clients.Status() { Success = true },
                Authority = info
            });
        }

        public override Task<SkillCertificateReply> CreateCertificateAuthority(SkillConfigRequest request, ServerCallContext context)
        {
            if (_certificateAuthority == null)
                return Task.FromResult(new SkillCertificateReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { "Certificate issuing is not available on this engine" } }
                });

            CertificateAuthorityInfo info = _certificateAuthority.Ensure();

            return Task.FromResult(new SkillCertificateReply()
            {
                Status = new Fe.Proto.Clients.Status()
                {
                    Success = info.Available,
                    Messages = { info.Available ? $"Certificate authority ready ({info.Fingerprint})" : (info.Detail ?? "could not create the CA") }
                },
                Authority = info
            });
        }

        public override Task<SkillCertificateReply> IssueSshCertificate(SkillCertificateRequest request, ServerCallContext context)
        {
            if (_certificateAuthority == null)
                return Task.FromResult(new SkillCertificateReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { "Certificate issuing is not available on this engine" } }
                });

            string reason = KnownSkill(request.Skillid);

            if (reason != null)
                return Task.FromResult(new SkillCertificateReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { reason } }
                });

            if (!SkillFileStore.IsValidName(request.Keyname))
                return Task.FromResult(new SkillCertificateReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { $"Not a usable key name: [{request.Keyname}]" } }
                });

            if (_skillFiles == null)
                return Task.FromResult(new SkillCertificateReply()
                {
                    Status = new Fe.Proto.Clients.Status() { Success = false, Messages = { "Skill files are not available on this engine" } }
                });

            SkillCertificateReply reply = _certificateAuthority.Issue(
                _skillFiles.DirectoryFor(request.Skillid), request.Keyname, request.Principals, request.Ttlminutes);

            return Task.FromResult(reply);
        }

        #endregion
    }
}
