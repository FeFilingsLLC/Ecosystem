using ES.Engine.Package;
using ES.Proto.Agents;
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
    /// Skill support for the engine service.
    ///
    /// Skills are per engine: a procedure an agent can be given, optionally with
    /// scripts beside it. Engines are internal tooling — only the business writes
    /// skills and only the business talks to an engine — so the content is trusted
    /// input. The identifiers are not: a skill id comes from a client and becomes a
    /// directory name, so it is validated before it is used to build a path.
    /// </summary>
    public partial class ESEngineImpl
    {
        #region Members

        private static SkillStore _skills = null;

        #endregion

        #region Properties

        /// <summary>The skill store, or null if it could not be created.</summary>
        internal static SkillStore Skills
        {
            get { return _skills; }
        }

        #endregion

        #region Initialization

        private void InitializeSkills()
        {
            try
            {
                _skills = SkillStore.CreateDefault();

                List<SkillSummary> library = _skills.Library();

                Logging.Info($"Skills are stored in [{_skills.Directory}] — {library.Count} available");

                // A directory that is present but unusable is worth saying out loud
                // at startup: it is almost always a skill whose files did not make
                // it into the image.
                foreach (SkillSummary summary in _skills.List())
                {
                    if (!summary.Valid)
                        Logging.Warn($"Skill [{summary.Id}] will not load: {summary.Error}");
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to initialize the skill store", exc);
            }
        }

        #endregion

        #region RPC

        /// <summary>
        /// The skills this engine carries.
        /// </summary>
        public override Task<SkillListReply> GetSkillList(SkillListRequest request, ServerCallContext context)
        {
            try
            {
                if (_skills == null)
                {
                    return Task.FromResult(new SkillListReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { "Skills are not available on this engine" }
                        }
                    });
                }

                List<SkillSummary> summaries = _skills.List();

                SkillListReply reply = new SkillListReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = true,
                        Messages = { $"Found {summaries.Count} skill(s)" }
                    },
                    Skilldirectory = _skills.Directory
                };

                reply.Skills.AddRange(summaries);

                return Task.FromResult(reply);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to list skills", exc);

                return Task.FromResult(new SkillListReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to list skills: {exc.Message}" }
                    }
                });
            }
        }

        /// <summary>
        /// One skill, optionally with its script bodies.
        /// </summary>
        public override Task<SkillReply> GetSkill(SkillRequest request, ServerCallContext context)
        {
            try
            {
                if (_skills == null)
                {
                    return Task.FromResult(new SkillReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { "Skills are not available on this engine" }
                        }
                    });
                }

                string skillId = request == null ? null : request.Skillid;

                if (!SkillStore.IsValidId(skillId))
                {
                    return Task.FromResult(new SkillReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"Invalid skill id [{skillId}]" }
                        }
                    });
                }

                Skill skill = _skills.Get(skillId, request.Includecontent);

                if (skill == null)
                {
                    return Task.FromResult(new SkillReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"No skill found with id {skillId}" }
                        }
                    });
                }

                return Task.FromResult(new SkillReply()
                {
                    Status = new FPC.Status() { Success = true },
                    Skill = skill
                });
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to get skill [{request?.Skillid}]", exc);

                return Task.FromResult(new SkillReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to get skill: {exc.Message}" }
                    }
                });
            }
        }

        /// <summary>
        /// Create or replace a skill. Scripts supplied with content are written;
        /// scripts not mentioned are left alone.
        /// </summary>
        public override Task<SkillReply> UpdateSkill(Skill request, ServerCallContext context)
        {
            try
            {
                if (_skills == null)
                {
                    return Task.FromResult(new SkillReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { "Skills are not available on this engine" }
                        }
                    });
                }

                if (request == null || !SkillStore.IsValidId(request.Id))
                {
                    return Task.FromResult(new SkillReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"A skill needs an id: letters, digits, dot, dash or underscore, starting with a letter or digit (got [{request?.Id}])" }
                        }
                    });
                }

                Skill stored = _skills.Save(request);

                return Task.FromResult(new SkillReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = true,
                        Messages = { $"Saved skill {stored.Id}" }
                    },
                    Skill = stored
                });
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to save skill [{request?.Id}]", exc);

                return Task.FromResult(new SkillReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to save skill: {exc.Message}" }
                    }
                });
            }
        }

        /// <summary>
        /// Delete a skill and everything with it.
        /// </summary>
        public override Task<SkillReply> DeleteSkill(SkillRequest request, ServerCallContext context)
        {
            try
            {
                if (_skills == null)
                {
                    return Task.FromResult(new SkillReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { "Skills are not available on this engine" }
                        }
                    });
                }

                string skillId = request == null ? null : request.Skillid;

                if (!SkillStore.IsValidId(skillId))
                {
                    return Task.FromResult(new SkillReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"Invalid skill id [{skillId}]" }
                        }
                    });
                }

                if (!_skills.Delete(skillId))
                {
                    return Task.FromResult(new SkillReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"No skill found with id {skillId}" }
                        }
                    });
                }

                // The skill is gone, so anything configured for it goes too. A credential
                // for a skill that no longer exists has no owner and no reader — leaving
                // it behind means a deleted skill's secrets keep sitting on the disk,
                // which is how forgotten credentials accumulate.
                string wiped = "";

                if (_skillConfigs != null && _skillConfigs.DeleteFile(skillId))
                    wiped = "; its configuration file was removed";

                return Task.FromResult(new SkillReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = true,
                        Messages = { $"Skill {skillId} deleted{wiped}" }
                    }
                });
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to delete skill [{request?.Skillid}]", exc);

                return Task.FromResult(new SkillReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to delete skill: {exc.Message}" }
                    }
                });
            }
        }

        #endregion

        #region Packages

        /// <summary>
        /// One skill as a portable zip. Exporting grants nothing and changes nothing.
        /// </summary>
        public override Task<SkillPackageReply> ExportSkill(SkillPackageRequest request, ServerCallContext context)
        {
            try
            {
                if (_skills == null)
                    return Task.FromResult(PackageFailure("Skills are not available on this engine"));

                string skillId = request == null ? null : request.Skillid;

                if (!SkillStore.IsValidId(skillId))
                    return Task.FromResult(PackageFailure($"'{skillId}' is not a valid skill id"));

                byte[] package = SkillPackage.Export(_skills.Directory, skillId);
                SkillPackageContents contents = SkillPackage.Read(package);

                Logging.Info($"Exported skill [{skillId}] as a {package.Length} byte package");

                return Task.FromResult(new SkillPackageReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = true,
                        Messages = { $"Exported {skillId}: {contents.Files.Count} file(s), {package.Length} bytes" }
                    },
                    Skillid = skillId,
                    Package = Google.Protobuf.ByteString.CopyFrom(package),
                    Filecount = contents.Files.Count,
                    Bytes = package.Length,
                });
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to export skill [{request?.Skillid}]", exc);

                return Task.FromResult(PackageFailure($"Failed to export: {exc.Message}"));
            }
        }

        /// <summary>
        /// What importing this package would do. ⚠️ Nothing is written — the receiver reads this,
        /// decides, and only then imports.
        /// </summary>
        public override Task<SkillPackageInspectReply> InspectSkillPackage(SkillPackageInspectRequest request, ServerCallContext context)
        {
            try
            {
                if (_skills == null)
                    return Task.FromResult(InspectFailure("Skills are not available on this engine"));

                SkillPackageContents contents = SkillPackage.Read(ToArray(request == null ? null : request.Package));

                SkillPackageInspection inspection = new SkillPackageInspection()
                {
                    Skillid = contents.Id,
                    Exists = System.IO.Directory.Exists(System.IO.Path.Combine(_skills.Directory, contents.Id)),
                    Bytes = contents.Bytes,
                };

                foreach (SkillPackageEntry entry in contents.Files)
                    inspection.Files.Add(entry.Path);

                foreach (string script in contents.Scripts)
                    inspection.Scripts.Add(script);

                foreach (string agent in AgentsGranting(contents.Id))
                    inspection.Grantedto.Add(agent);

                return Task.FromResult(new SkillPackageInspectReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = true,
                        Messages = { $"Package holds {contents.Files.Count} file(s) for '{contents.Id}'" }
                    },
                    Inspection = inspection,
                });
            }
            catch (Exception exc)
            {
                Logging.Warn($"Refused skill package inspection: {exc.Message}");

                return Task.FromResult(InspectFailure(exc.Message));
            }
        }

        /// <summary>
        /// Import a package into the library. ⚠️ The skill arrives UNGRANTED: no agent may load it
        /// until its own SkillIds names it.
        /// </summary>
        public override Task<SkillPackageImportReply> ImportSkillPackage(SkillPackageImportRequest request, ServerCallContext context)
        {
            try
            {
                if (_skills == null)
                    return Task.FromResult(ImportFailure("Skills are not available on this engine"));

                SkillPackageContents contents = SkillPackage.Read(ToArray(request == null ? null : request.Package));
                List<string> granted = AgentsGranting(contents.Id);

                SkillPackageImportResult result = SkillPackage.Import(contents, _skills.Directory,
                                                                      request?.Onconflict, request?.Confirm, granted);

                Logging.Info($"Imported skill [{result.Id}] ({result.Files.Count} file(s))" +
                             (result.Replaced ? $", replaced; previous version in [{result.TrashPath}]" : "") +
                             "; granted to no agent");

                string note = granted.Count > 0 && result.Replaced
                    ? $" Replaced the version granted to {string.Join(", ", granted.ToArray())}."
                    : " Grant it on an agent's page to use it.";

                SkillPackageImportReply reply = new SkillPackageImportReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = true,
                        Messages = { $"Imported '{result.Id}' — {result.Files.Count} file(s).{note}" }
                    },
                    Skillid = result.Id,
                    Replaced = result.Replaced,
                    Trashpath = result.TrashPath ?? string.Empty,
                };

                reply.Files.AddRange(result.Files);

                return Task.FromResult(reply);
            }
            catch (Exception exc)
            {
                Logging.Warn($"Refused skill package import: {exc.Message}");

                return Task.FromResult(ImportFailure(exc.Message));
            }
        }

        /// <summary>The agents whose grant list names this skill — what a replace would disturb.</summary>
        private static List<string> AgentsGranting(string skillId)
        {
            List<string> agents = new List<string>();

            try
            {
                lock (_agents)
                {
                    foreach (KeyValuePair<string, Agent> pair in _agents)
                    {
                        if (pair.Value == null || pair.Value.SkillIds == null)
                            continue;

                        foreach (string granted in pair.Value.SkillIds)
                        {
                            if (string.Equals((granted ?? string.Empty).Trim(), skillId, StringComparison.OrdinalIgnoreCase))
                            {
                                agents.Add(pair.Key);

                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Warn("Could not read the agent list while checking skill grants", exc);
            }

            agents.Sort(StringComparer.OrdinalIgnoreCase);

            return agents;
        }

        private static byte[] ToArray(Google.Protobuf.ByteString bytes)
        {
            return bytes == null || bytes.Length == 0 ? Array.Empty<byte>() : bytes.ToByteArray();
        }

        private static SkillPackageReply PackageFailure(string message)
        {
            return new SkillPackageReply()
            {
                Status = new FPC.Status() { Success = false, Messages = { message } }
            };
        }

        private static SkillPackageInspectReply InspectFailure(string message)
        {
            return new SkillPackageInspectReply()
            {
                Status = new FPC.Status() { Success = false, Messages = { message } }
            };
        }

        private static SkillPackageImportReply ImportFailure(string message)
        {
            return new SkillPackageImportReply()
            {
                Status = new FPC.Status() { Success = false, Messages = { message } }
            };
        }

        #endregion
    }
}