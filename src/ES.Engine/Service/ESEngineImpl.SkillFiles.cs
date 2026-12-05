using ES.Proto.Skills;
using Fe.Core;
using Grpc.Core;
using System;
using System.Threading.Tasks;

namespace ES.Engine.Service
{
    /// <summary>
    /// Key and certificate material for a skill: set one, remove one. Listing is part of
    /// every skill-config reply, so the console gets keys and files in one call.
    ///
    /// Same contract as the values beside them: a request may carry bytes, a reply never
    /// returns them. The engine is unauthenticated, so anything that could read material
    /// back would hand every skill's private key to whatever else is on the network.
    /// </summary>
    public partial class ESEngineImpl
    {
        #region Members

        private static SkillFileStore _skillFiles = null;

        #endregion

        #region Properties

        internal static SkillFileStore SkillFiles
        {
            get { return _skillFiles; }
        }

        #endregion

        #region Initialization

        private void InitializeSkillFiles()
        {
            try
            {
                _skillFiles = SkillFileStore.CreateDefault();

                Logging.Info($"Skill key and certificate material is stored under [{_skillFiles.Root}]");
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to initialize the skill file store", exc);
            }
        }

        #endregion

        #region RPC

        public override Task<SkillConfigReply> SetSkillFile(SkillFileEntry request, ServerCallContext context)
        {
            if (_skillFiles == null)
                return Task.FromResult(Fail("Key and certificate storage is not available on this engine"));

            string reason = KnownSkill(request.Skillid);

            if (reason != null)
                return Task.FromResult(Fail(reason));

            if (!SkillFileStore.IsValidName(request.Name))
                return Task.FromResult(Fail(
                    $"Not a usable file name: [{request.Name}] — lower case letters, digits, dot, dash and underscore, up to 64 characters"));

            if (request.Content == null || request.Content.Length == 0)
                return Task.FromResult(Fail("A file needs content"));

            try
            {
                SkillFileInfo info = _skillFiles.Write(request.Skillid, request.Name, request.Content.ToByteArray());

                return Task.FromResult(Describe(request.Skillid, $"Stored [{info.Name}] ({info.Bytes} bytes, sha {info.Sha})"));
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to store [{request.Name}] for skill [{request.Skillid}]", exc);

                return Task.FromResult(Fail($"Could not store [{request.Name}]: {exc.Message}"));
            }
        }

        public override Task<SkillConfigReply> DeleteSkillFile(SkillFileEntry request, ServerCallContext context)
        {
            if (_skillFiles == null)
                return Task.FromResult(Fail("Key and certificate storage is not available on this engine"));

            string reason = KnownSkill(request.Skillid);

            if (reason != null)
                return Task.FromResult(Fail(reason));

            if (!SkillFileStore.IsValidName(request.Name))
                return Task.FromResult(Fail($"Not a usable file name: [{request.Name}]"));

            try
            {
                return Task.FromResult(_skillFiles.Delete(request.Skillid, request.Name)
                    ? Describe(request.Skillid, $"Removed [{request.Name}]")
                    : Fail($"No file named [{request.Name}] for skill [{request.Skillid}]"));
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to remove [{request.Name}] from skill [{request.Skillid}]", exc);

                return Task.FromResult(Fail($"Could not remove [{request.Name}]: {exc.Message}"));
            }
        }

        #endregion
    }
}
