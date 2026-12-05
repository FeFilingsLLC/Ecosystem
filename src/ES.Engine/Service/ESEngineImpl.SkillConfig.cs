using ES.Proto.Engine;
using ES.Proto.Skills;
using Fe.Core;
using Grpc.Core;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FPC = Fe.Proto.Clients;

namespace ES.Engine.Service
{
    /// <summary>
    /// Skill configuration for the engine service: the endpoints and credentials a
    /// skill needs, held per skill as a 0600 file the script reads.
    ///
    /// The API is deliberately write-only where values are concerned. A client may set
    /// one; no call here returns one. The engine has no authentication of its own, so a
    /// read-back would put every skill's credentials on the wire for anything that can
    /// reach :9797. Listing KEYS is safe and useful — an operator needs to see which
    /// knobs exist and whether they are filled — and reading a VALUE is an SSH-and-cat
    /// operation on purpose.
    /// </summary>
    public partial class ESEngineImpl
    {
        #region Members

        private static SkillConfigStore _skillConfigs = null;

        #endregion

        #region Properties

        /// <summary>The skill configuration store, or null if it could not be created.</summary>
        internal static SkillConfigStore SkillConfigs
        {
            get { return _skillConfigs; }
        }

        #endregion

        #region Initialization

        /// <summary>
        /// Prepare the skill configuration store. Called with the skill store, since a
        /// request for a skill's keys should be able to say whether the skill exists.
        /// </summary>
        private void InitializeSkillConfig()
        {
            try
            {
                _skillConfigs = SkillConfigStore.CreateDefault();

                Logging.Info($"Skill configuration is stored in [{_skillConfigs.Directory}] " +
                             $"and passed to scripts as {SkillConfigStore.SECRETS_ENVIRONMENT}");
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to initialize the skill configuration store", exc);
            }
        }

        #endregion

        #region Configuration

        /// <summary>
        /// Read a string config value, falling back when it is missing.
        ///
        /// NB: the integer overload lives beside the session settings in
        /// ESEngineImpl.Sessions.cs. Both belong together if anyone tidies these files.
        /// </summary>
        internal static string ConfigurationValue(string key, string fallback)
        {
            try
            {
                if (_configuration != null && _configuration.ContainsKey(key))
                {
                    string value = _configuration[key];

                    if (!string.IsNullOrWhiteSpace(value))
                        return value;
                }
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to read configuration value [{key}]", exc);
            }

            return fallback;
        }

        #endregion

        #region RPC

        /// <summary>
        /// The configuration keys a skill has. Never their values.
        /// </summary>
        public override Task<SkillConfigReply> GetSkillConfig(SkillConfigRequest request, ServerCallContext context)
        {
            try
            {
                string skillId = request?.Skillid ?? string.Empty;

                if (_skillConfigs == null)
                    return Task.FromResult(Fail("Skill configuration is not available on this engine"));

                string complaint = KnownSkill(skillId);

                if (complaint != null)
                    return Task.FromResult(Fail(complaint));

                return Task.FromResult(Describe(skillId, $"Found {_skillConfigs.Keys(skillId).Count} key(s)"));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to read skill configuration", exc);

                return Task.FromResult(Fail($"Failed to read skill configuration: {exc.Message}"));
            }
        }

        /// <summary>
        /// Set or replace one value. The value is not logged and is not returned.
        /// </summary>
        public override Task<SkillConfigReply> SetSkillConfig(SkillConfigEntry request, ServerCallContext context)
        {
            try
            {
                string skillId = request?.Skillid ?? string.Empty;

                if (_skillConfigs == null)
                    return Task.FromResult(Fail("Skill configuration is not available on this engine"));

                string complaint = KnownSkill(skillId);

                if (complaint != null)
                    return Task.FromResult(Fail(complaint));

                if (string.IsNullOrEmpty(request.Key))
                    return Task.FromResult(Fail("A configuration entry needs a key"));

                _skillConfigs.Set(skillId, request.Key, request.Value ?? "");

                return Task.FromResult(Describe(skillId, $"Set [{request.Key}]"));
            }
            catch (ArgumentException exc)
            {
                // Refusals are the caller's to fix — a bad key, an over-long value, a
                // line break — so they come back as a message, not a stack trace.
                return Task.FromResult(Fail(exc.Message));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to set skill configuration", exc);

                return Task.FromResult(Fail($"Failed to set skill configuration: {exc.Message}"));
            }
        }

        /// <summary>
        /// Remove one value.
        /// </summary>
        public override Task<SkillConfigReply> DeleteSkillConfig(SkillConfigEntry request, ServerCallContext context)
        {
            try
            {
                string skillId = request?.Skillid ?? string.Empty;

                if (_skillConfigs == null)
                    return Task.FromResult(Fail("Skill configuration is not available on this engine"));

                string complaint = KnownSkill(skillId);

                if (complaint != null)
                    return Task.FromResult(Fail(complaint));

                if (string.IsNullOrEmpty(request.Key))
                    return Task.FromResult(Fail("A configuration entry needs a key"));

                bool removed = _skillConfigs.Delete(skillId, request.Key);

                return Task.FromResult(Describe(skillId,
                    removed ? $"Removed [{request.Key}]" : $"[{request.Key}] was not set"));
            }
            catch (ArgumentException exc)
            {
                return Task.FromResult(Fail(exc.Message));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to delete skill configuration", exc);

                return Task.FromResult(Fail($"Failed to delete skill configuration: {exc.Message}"));
            }
        }

        #endregion

        #region Helpers

        /// <summary>
        /// Null when the skill is real, otherwise why it is not. Configuration is
        /// attached to a skill that exists: refusing here is what stops a typo from
        /// quietly creating a credentials file nobody will ever read.
        /// </summary>
        private string KnownSkill(string skillId)
        {
            if (string.IsNullOrWhiteSpace(skillId))
                return "A configuration request needs a skill id";

            // "*" is not a skill: it addresses the box-wide file, which exists without one.
            if (skillId == SkillConfigStore.COMMON_ID)
                return null;

            if (!SkillStore.IsValidId(skillId))
                return $"Not a usable skill id: [{skillId}]";

            if (_skills == null)
                return "Skills are not available on this engine";

            if (_skills.Get(skillId, false) == null)
                return $"No skill named '{skillId}' on this engine";

            return null;
        }

        /// <summary>
        /// Everything a client may see about a skill's configuration: the keys, where the
        /// file is, and whether its permissions are right.
        /// </summary>
        private SkillConfigReply Describe(string skillId, string message)
        {
            SkillConfigReply reply = new SkillConfigReply()
            {
                Status = new FPC.Status()
                {
                    Success = true,
                    Messages = { message }
                },
                Skillid = skillId,
                Path = _skillConfigs.PathFor(skillId),
                Filemode = _skillConfigs.Exists(skillId) ? _skillConfigs.FileMode(skillId) : "",
                Searchenvironment = SkillConfigStore.SECRETS_ENVIRONMENT
            };

            reply.Keys.AddRange(_skillConfigs.Keys(skillId));

            // Key and certificate material lives beside the env file (SkillFileStore), and
            // every reply carries its metadata so one call describes the whole skill. The box-wide
            // configuration has no files: a key file is useful to ONE skill, and a group of files
            // shared by everything is what an estate-wide directory already is.
            if (_skillFiles != null && skillId != SkillConfigStore.COMMON_ID)
                reply.Files.AddRange(_skillFiles.List(skillId));

            return reply;
        }

        private static SkillConfigReply Fail(string message)
        {
            return new SkillConfigReply()
            {
                Status = new FPC.Status()
                {
                    Success = false,
                    Messages = { message }
                }
            };
        }

        #endregion
    }
}