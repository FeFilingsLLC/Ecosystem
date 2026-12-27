using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Central.Ui;
using Grpc.Core;

namespace ES.Web.Central.Harness
{
    /// <summary>
    /// The web console's answer to <see cref="ICentralHost"/>: everything the pages ask for, served from the
    /// console's own server-side Harness clients.
    ///
    /// This is the whole of the console's transport knowledge for the pages that have moved into
    /// ES.Central.Ui. A page that needs a new capability gets a method on the interface and an implementation
    /// here — never a channel, and never a `Clients.Engine` call from inside a page.
    /// </summary>
    public sealed class ServerCentralHost : ICentralHost
    {
        private readonly ServiceDirectory _directory;
        private readonly ServiceClientFactory _factory;
        private readonly HarnessClients _clients;
        private readonly ES.Web.Central.Services.BoardTokenStore _tokens;

        public ServerCentralHost(ServiceDirectory directory, ServiceClientFactory factory, HarnessClients clients,
                                 ES.Web.Central.Services.BoardTokenStore tokens)
        {
            _directory = directory;
            _factory = factory;
            _clients = clients;
            _tokens = tokens;
        }

        public IReadOnlyList<ConsoleService> Services(ServiceKind kind) => _directory.For(kind);

        public ConsoleService Active(ServiceKind kind) => _directory.Active(kind);

        public void Select(ServiceKind kind, string id) => _directory.Select(kind, id);

        public void Add(ServiceKind kind, ConsoleService service) => _directory.Add(kind, service);

        public void Remove(ServiceKind kind, string id) => _directory.Remove(kind, id);

        public void Save() => _directory.Save();

        public void Invalidate(ConsoleService service) => _factory.Invalidate(service);

        public Task<ProbeResult> ProbeAsync(ServiceKind kind, ConsoleService service) =>
            ServiceProbe.ProbeAsync(_clients, kind, service);

        /// <summary>
        /// One call per skill, so it is only asked after the mesh is known to be up. Any failure returns null:
        /// the overview renders nothing rather than claiming zero.
        /// </summary>
        public async Task<SkillSecretsSummary> GetSkillSecretsSummaryAsync()
        {
            if (_clients.Engine == null)
                return null;

            try
            {
                SkillSecrets secrets = new SkillSecrets(_clients);
                var skills = await secrets.ListSkillsAsync();

                int configured = 0;

                foreach (var skill in skills)
                {
                    try
                    {
                        SkillSecretsView view = await secrets.ReadAsync(skill.Id);

                        if (view.Keys.Any(k => k.IsSet) || view.Files.Count > 0)
                            configured++;
                    }
                    catch (Exception)
                    {
                        // A skill whose file cannot be read is not a count; the Credentials page diagnoses it.
                    }
                }

                return new SkillSecretsSummary(configured, skills.Count);
            }
            catch (Exception)
            {
                return null;
            }
        }

        // ---- the LLM proxy ----

        public async Task<ConnectionLocality> DescribeConnectionAsync(string connectionId)
        {
            try
            {
                ES.Proto.LLM.LLMConnectionReply reply = await Task.Run(() =>
                    _clients.LlmProxy.GetLLMConnection(new ES.Proto.LLM.LLMConnectionRequest
                    {
                        Clientid = new Fe.Proto.Clients.ClientId { Id = "console" },
                        Connectionid = connectionId,
                        Timestamp = new Fe.Proto.TimeKeeping.TimeStamp { Unixtime = (ulong)DateTime.UtcNow.Ticks }
                    }));

                if (reply.Status?.Success == true && reply.Connection != null)
                    return new ConnectionLocality(reply.Connection.Url,
                                                  ES.Proto.EndpointLocality.IsLocalEndpoint(reply.Connection.Url));

                return new ConnectionLocality(null, false);
            }
            catch (Exception)
            {
                return new ConnectionLocality(null, false);
            }
        }

        // ---- the board's bearer token ----

        public BoardTokenStatus ReadBoardToken(string secret) => Map(_tokens.Read(secret));

        public BoardTokenStatus SaveBoardToken(string secret, string token) => Map(_tokens.Save(secret, token));

        public BoardTokenStatus ClearBoardToken(string secret) => Map(_tokens.Clear(secret));

        private static BoardTokenStatus Map(ES.Web.Central.Services.BoardTokenStore.Status status) =>
            status == null ? null : new BoardTokenStatus(status.Set, status.Fingerprint, status.Path, status.Mode, status.Detail);

        // ---- the project board ----

        public IBoardHost OpenBoard()
        {
            BoardApi api = BoardApi.Open(_directory, out string error);

            if (api == null)
                throw new InvalidOperationException(error ?? "no project board is configured");

            return api;
        }

        // ---- files ----

        public async Task<FileListing> ListDirectoryAsync(string path)
        {
            try
            {
                ES.Proto.Engine.FileListReply reply = await Task.Run(() => _clients.Engine.ListDirectory(
                    new ES.Proto.Engine.FileListRequest() { Path = path ?? string.Empty }));

                if (!reply.Status.Success)
                    return new FileListing(path, null, Array.Empty<FileRow>(), false, 0, null,
                                           string.Join(" ", reply.Status.Messages));

                List<FileRow> entries = new();

                foreach (ES.Proto.Engine.FileEntry entry in reply.Entries)
                {
                    entries.Add(new FileRow
                    {
                        Name = entry.Name,
                        Path = entry.Path,
                        IsDirectory = entry.Isdirectory,
                        Size = entry.Size,
                        Modified = entry.Modified,
                        Blocked = entry.Blocked,
                        BlockedReason = entry.Blockedreason
                    });
                }

                return new FileListing(reply.Path, reply.Parent, entries, reply.Truncated, reply.Totalentries,
                                       reply.Roots.ToList());
            }
            catch (Exception exc)
            {
                return new FileListing(path, null, Array.Empty<FileRow>(), false, 0, null,
                                       (exc.GetType().Name + ": " + exc.Message).Split('\n')[0]);
            }
        }

        public async Task<FileOpResult> UploadFileAsync(string path, byte[] content)
        {
            try
            {
                ES.Proto.Engine.FileOperationReply reply = await Task.Run(() =>
                    _clients.Engine.UploadFile(new ES.Proto.Engine.FileUploadRequest()
                    {
                        Path = path,
                        Content = Google.Protobuf.ByteString.CopyFrom(content)
                    }));

                return new FileOpResult(reply.Status.Success,
                                        reply.Status.Success ? reply.Message : string.Join(" ", reply.Status.Messages));
            }
            catch (Exception exc)
            {
                return new FileOpResult(false, (exc.GetType().Name + ": " + exc.Message).Split('\n')[0]);
            }
        }

        public async Task<FileOpResult> DeleteFileAsync(string path)
        {
            try
            {
                ES.Proto.Engine.FileOperationReply reply = await Task.Run(() =>
                    _clients.Engine.DeleteFile(new ES.Proto.Engine.FileRequest() { Path = path }));

                return new FileOpResult(reply.Status.Success,
                                        reply.Status.Success ? reply.Message : string.Join(" ", reply.Status.Messages));
            }
            catch (Exception exc)
            {
                return new FileOpResult(false, (exc.GetType().Name + ": " + exc.Message).Split('\n')[0]);
            }
        }

        /// <summary>
        /// Ask the ENGINE to generate and write. No provider bytes come back through this host: the reply maps
        /// only the paths, sniffed mime, byte counts and the engine's own report. Transport failures are results
        /// too, because the page must be able to show the reason without losing the collection it was drawing.
        /// </summary>
        public async Task<ImageGenerationResult> GenerateImagesAsync(ImageGenerationRequest request)
        {
            try
            {
                ES.Proto.Engine.GenerateImagesRequest proto = new()
                {
                    Clientid = Client(),
                    Timestamp = Now(),
                    Prompt = request?.Prompt ?? string.Empty,
                    Size = request?.Size ?? string.Empty,
                    N = request?.Count ?? string.Empty,
                    Connectionid = request?.ConnectionId ?? string.Empty
                };

                ES.Proto.Engine.GenerateImagesReply reply = await Task.Run(() =>
                    _clients.Engine.GenerateImages(proto));

                List<GeneratedImageFile> images = reply.Images.Select(image => new GeneratedImageFile(
                    image.Path, image.Mime, image.Bytes, image.Revisedprompt)).ToList();
                string message = !string.IsNullOrWhiteSpace(reply.Output)
                    ? reply.Output
                    : string.Join("; ", reply.Status?.Messages ?? Enumerable.Empty<string>());

                return new ImageGenerationResult(reply.Status?.Success == true, message, images,
                    reply.Connectionid, reply.Fallbackconnectionid, FallbackRead: true);
            }
            catch (Exception exc)
            {
                return new ImageGenerationResult(false,
                    (exc.GetType().Name + ": " + exc.Message).Split('\n')[0],
                    Array.Empty<GeneratedImageFile>(), null, null);
            }
        }

        // ---- skills ----

        private static Fe.Proto.Clients.ClientId Client() => new() { Id = "ecosystem-central" };

        private static Fe.Proto.TimeKeeping.TimeStamp Now() =>
            new() { Unixtime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() };

        public async Task<List<SkillRow>> ListSkillsAsync()
        {
            ES.Proto.Skills.SkillListReply reply = await Task.Run(() => _clients.Engine.GetSkillList(
                new ES.Proto.Skills.SkillListRequest { Clientid = Client(), Timestamp = Now() }));

            if (reply.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", reply.Status.Messages));

            return reply.Skills.Select(s => new SkillRow(s.Id, s.Name, s.Description, s.Tags.ToList(),
                                                         s.Scriptcount, s.Referencecount, s.Directory,
                                                         s.Valid, s.Error)).ToList();
        }

        /// <summary>
        /// What importing this package would do. ⚠️ The engine writes nothing until ImportSkillPackageAsync.
        /// </summary>
        public async Task<SkillPackageView> InspectSkillPackageAsync(byte[] package)
        {
            ES.Proto.Skills.SkillPackageInspectReply reply = await Task.Run(() => _clients.Engine.InspectSkillPackage(
                new ES.Proto.Skills.SkillPackageInspectRequest
                {
                    Clientid = Client(),
                    Package = Google.Protobuf.ByteString.CopyFrom(package ?? Array.Empty<byte>()),
                    Timestamp = Now(),
                }));

            if (reply.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", reply.Status.Messages));

            ES.Proto.Skills.SkillPackageInspection inspection = reply.Inspection;

            return new SkillPackageView(inspection.Skillid, inspection.Files.ToList(), inspection.Scripts.ToList(),
                                        inspection.Exists, inspection.Grantedto.ToList(), inspection.Bytes);
        }

        /// <summary>
        /// Import a package. The engine refuses a replace of a granted skill unless the id is typed,
        /// and the imported skill is granted to no agent either way.
        /// </summary>
        public async Task<SkillOpResult> ImportSkillPackageAsync(byte[] package, string onConflict, string confirm)
        {
            try
            {
                ES.Proto.Skills.SkillPackageImportReply reply = await Task.Run(() => _clients.Engine.ImportSkillPackage(
                    new ES.Proto.Skills.SkillPackageImportRequest
                    {
                        Clientid = Client(),
                        Package = Google.Protobuf.ByteString.CopyFrom(package ?? Array.Empty<byte>()),
                        Onconflict = onConflict ?? "refuse",
                        Confirm = confirm ?? string.Empty,
                        Timestamp = Now(),
                    }));

                return new SkillOpResult(reply.Status?.Success == true,
                                         reply.Status?.Success == true
                                            ? string.Join(" ", reply.Status.Messages)
                                            : string.Join(" ", reply.Status?.Messages ?? new Google.Protobuf.Collections.RepeatedField<string>()),
                                         null);
            }
            catch (Exception exc)
            {
                return new SkillOpResult(false, (exc.GetType().Name + ": " + exc.Message).Split('\n')[0]);
            }
        }

        public async Task<SkillDetail> GetSkillAsync(string id)
        {
            ES.Proto.Skills.SkillReply reply = await Task.Run(() => _clients.Engine.GetSkill(
                new ES.Proto.Skills.SkillRequest
                {
                    Clientid = Client(), Skillid = id, Timestamp = Now(), Includecontent = true
                }));

            if (reply.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", reply.Status.Messages));

            return ToSkill(reply.Skill);
        }

        public async Task<SkillOpResult> UpdateSkillAsync(SkillDetail skill)
        {
            try
            {
                ES.Proto.Skills.SkillReply reply = await Task.Run(() => _clients.Engine.UpdateSkill(ToProto(skill)));

                return new SkillOpResult(reply.Status?.Success == true,
                                         reply.Status?.Success == true ? null : string.Join("; ", reply.Status.Messages),
                                         reply.Skill == null ? null : ToSkill(reply.Skill));
            }
            catch (Exception exc)
            {
                return new SkillOpResult(false, (exc.GetType().Name + ": " + exc.Message).Split('\n')[0]);
            }
        }

        public async Task<SkillOpResult> DeleteSkillAsync(string id)
        {
            try
            {
                ES.Proto.Skills.SkillReply reply = await Task.Run(() => _clients.Engine.DeleteSkill(
                    new ES.Proto.Skills.SkillRequest { Clientid = Client(), Skillid = id, Timestamp = Now() }));

                return new SkillOpResult(reply.Status?.Success == true,
                                         reply.Status?.Success == true ? null : string.Join("; ", reply.Status.Messages));
            }
            catch (Exception exc)
            {
                return new SkillOpResult(false, (exc.GetType().Name + ": " + exc.Message).Split('\n')[0]);
            }
        }

        public async Task<SkillConfigView> GetSkillConfigAsync(string skillId)
        {
            try
            {
                ES.Proto.Skills.SkillConfigReply reply = await Task.Run(() => _clients.Engine.GetSkillConfig(
                    new ES.Proto.Skills.SkillConfigRequest { Clientid = Client(), Skillid = skillId, Timestamp = Now() }));

                if (reply.Status?.Success == false)
                    return new SkillConfigView(Array.Empty<SkillKeyState>(), null, null, null,
                                               string.Join("; ", reply.Status.Messages));

                return new SkillConfigView(
                    reply.Keys.Select(k => new SkillKeyState(k.Key, k.Isset)).ToList(),
                    reply.Path, reply.Filemode, reply.Searchenvironment);
            }
            catch (Exception exc)
            {
                return new SkillConfigView(Array.Empty<SkillKeyState>(), null, null, null,
                                           (exc.GetType().Name + ": " + exc.Message).Split('\n')[0]);
            }
        }

        public async Task<SkillOpResult> SetSkillConfigAsync(string skillId, string key, string value)
        {
            try
            {
                ES.Proto.Skills.SkillConfigReply status = await Task.Run(() => _clients.Engine.SetSkillConfig(
                    new ES.Proto.Skills.SkillConfigEntry
                    {
                        Clientid = Client(), Skillid = skillId, Key = key, Value = value ?? string.Empty, Timestamp = Now()
                    }));

                return new SkillOpResult(status?.Status?.Success == true,
                                         status?.Status?.Success == true ? null : string.Join("; ", status.Status.Messages));
            }
            catch (Exception exc)
            {
                return new SkillOpResult(false, (exc.GetType().Name + ": " + exc.Message).Split('\n')[0]);
            }
        }

        public async Task<SkillOpResult> DeleteSkillConfigAsync(string skillId, string key)
        {
            try
            {
                ES.Proto.Skills.SkillConfigReply status = await Task.Run(() => _clients.Engine.DeleteSkillConfig(
                    new ES.Proto.Skills.SkillConfigEntry
                    {
                        Clientid = Client(), Skillid = skillId, Key = key, Timestamp = Now()
                    }));

                return new SkillOpResult(status?.Status?.Success == true,
                                         status?.Status?.Success == true ? null : string.Join("; ", status.Status.Messages));
            }
            catch (Exception exc)
            {
                return new SkillOpResult(false, (exc.GetType().Name + ": " + exc.Message).Split('\n')[0]);
            }
        }

        private static SkillDetail ToSkill(ES.Proto.Skills.Skill s) => s == null ? null : new SkillDetail
        {
            Id = s.Id, Name = s.Name, Description = s.Description, Body = s.Body, Directory = s.Directory,
            Tags = s.Tags.ToList(),
            Scripts = s.Scripts.Select(x => new SkillScriptInfo
            {
                Name = x.Name, Path = x.Path, Language = x.Language,
                Size = x.Size, Content = x.Content, Executable = x.Executable
            }).ToList(),
            References = s.References.ToList(),
            Valid = s.Valid, Error = s.Error
        };

        private static ES.Proto.Skills.Skill ToProto(SkillDetail s)
        {
            ES.Proto.Skills.Skill proto = new()
            {
                Id = s.Id, Name = s.Name, Description = s.Description, Body = s.Body,
                Directory = s.Directory, Valid = s.Valid, Error = s.Error
            };

            proto.Tags.AddRange(s.Tags);
            proto.References.AddRange(s.References);

            foreach (SkillScriptInfo script in s.Scripts)
            {
                proto.Scripts.Add(new ES.Proto.Skills.SkillScript
                {
                    Name = script.Name, Path = script.Path, Language = script.Language,
                    Size = script.Size, Content = script.Content, Executable = script.Executable
                });
            }

            return proto;
        }

        // ---- sessions ----

        /// <summary>
        /// The engine emits ticks-since-0001 in practice and unix seconds in places; the rule is the one the page
        /// used, moved here so both hosts convert identically.
        /// </summary>
        private static DateTime? When(Fe.Proto.TimeKeeping.TimeStamp ts)
        {
            if (ts == null || ts.Unixtime == 0)
                return null;

            ulong value = ts.Unixtime;

            if (value > 1000000000000UL)
                return value > (ulong)DateTime.MaxValue.Ticks ? (DateTime?)null : new DateTime((long)value, DateTimeKind.Utc);

            return DateTimeOffset.FromUnixTimeSeconds((long)value).UtcDateTime;
        }

        private static RunCap CapOf(ES.Proto.Engine.RunCap cap) => cap switch
        {
            ES.Proto.Engine.RunCap.RunSteps => RunCap.RunSteps,
            ES.Proto.Engine.RunCap.ThreadSteps => RunCap.ThreadSteps,
            ES.Proto.Engine.RunCap.Deadline => RunCap.Deadline,
            ES.Proto.Engine.RunCap.WallCap => RunCap.WallCap,
            ES.Proto.Engine.RunCap.EmptyTurns => RunCap.EmptyTurns,
            ES.Proto.Engine.RunCap.ConsecutiveFailures => RunCap.ConsecutiveFailures,
            ES.Proto.Engine.RunCap.RepeatedTurns => RunCap.RepeatedTurns,
            _ => RunCap.None
        };

        private static EventKind KindOf(ES.Proto.Engine.EventKind kind) => kind switch
        {
            ES.Proto.Engine.EventKind.Prompt => EventKind.Prompt,
            ES.Proto.Engine.EventKind.System => EventKind.System,
            ES.Proto.Engine.EventKind.Agent => EventKind.Agent,
            ES.Proto.Engine.EventKind.Plan => EventKind.Plan,
            ES.Proto.Engine.EventKind.ToolCall => EventKind.ToolCall,
            ES.Proto.Engine.EventKind.ToolResult => EventKind.ToolResult,
            ES.Proto.Engine.EventKind.ToolRefusal => EventKind.ToolRefusal,
            _ => EventKind.Unspecified
        };

        public async Task<List<SessionRow>> ListSessionsAsync(string agentId, bool includeHidden, IEnumerable<string> tags)
        {
            ES.Proto.Engine.SessionListRequest request = new()
            {
                Clientid = Client(), Timestamp = Now(),
                Agentid = agentId ?? string.Empty, Includehidden = includeHidden
            };

            if (tags != null)
                request.Tags.AddRange(tags);

            ES.Proto.Engine.SessionListReply reply = await Task.Run(() => _clients.Engine.GetSessionList(request));

            if (reply.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", reply.Status.Messages));

            return reply.Sessions.Select(s => new SessionRow(
                s.Sessionid, s.Agentid, s.Agentname, When(s.Starttime), When(s.Endtime), s.State,
                s.Title, s.Eventcount, s.Lastmessage, s.Tags.ToList(), s.Turns, CapOf(s.RunCap))).ToList();
        }

        public async Task<SessionDetail> GetSessionAsync(string id)
        {
            ES.Proto.Engine.SessionReply reply = await Task.Run(() => _clients.Engine.GetSession(
                new ES.Proto.Engine.SessionRequest { Clientid = Client(), Sessionid = id, Timestamp = Now() }));

            if (reply.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", reply.Status.Messages));

            ES.Proto.Engine.Session session = reply.Session;

            if (session == null)
                throw new InvalidOperationException("the engine returned no session for [" + id + "]");

            SessionDetail detail = new()
            {
                Id = session.Sessionid, AgentId = session.Agentid, AgentName = session.Agentname,
                Started = When(session.Starttime), Ended = When(session.Endtime), State = session.State,
                Title = session.Title, LastMessage = session.Lastmessage, Turns = session.Turns,
                OriginalPrompt = session.Originalprompt == null ? null : new SessionPrompt
                {
                    Text = session.Originalprompt.Text ?? string.Empty,
                    Parts = session.Originalprompt.Parts.Select(pt => new PromptPart(pt.Path, pt.Mime, pt.Size)).ToList()
                },
                PromptTokens = session.Prompttokens, CachedTokens = session.Cachedtokens, RunCap = CapOf(session.RunCap),
                Tags = session.Tags.ToList()
            };

            foreach (ES.Proto.Engine.SessionEvent e in session.Events)
            {
                detail.Events.Add(new TranscriptEvent
                {
                    Step = e.Step,
                    Turn = e.Turn,
                    Role = e.Role,
                    State = e.State,
                    Message = e.Message,
                    Success = e.Success,
                    When = When(e.Timestamp),
                    Kind = KindOf(e.Kind),
                    ToolName = e.Toolname
                });
            }

            return detail;
        }

        public async Task<SessionOpResult> DeleteSessionAsync(string id)
        {
            try
            {
                ES.Proto.Engine.SessionReply reply = await Task.Run(() => _clients.Engine.DeleteSession(
                    new ES.Proto.Engine.SessionRequest { Clientid = Client(), Sessionid = id, Timestamp = Now() }));

                return new SessionOpResult(reply.Status?.Success == true,
                                           reply.Status?.Success == true ? null : string.Join("; ", reply.Status.Messages));
            }
            catch (Exception exc)
            {
                return new SessionOpResult(false, Short(exc));
            }
        }

        public async Task<SessionOpResult> DeleteSessionsByTagAsync(string tag)
        {
            try
            {
                ES.Proto.Engine.TagDeleteReply reply = await Task.Run(() => _clients.Engine.DeleteSessionsByTag(
                    new ES.Proto.Engine.TagRequest { Clientid = Client(), Tag = tag, Timestamp = Now() }));

                return new SessionOpResult(reply.Status?.Success == true,
                                           reply.Status?.Success == true ? null : string.Join("; ", reply.Status.Messages));
            }
            catch (Exception exc)
            {
                return new SessionOpResult(false, Short(exc));
            }
        }

        public async Task<List<TagCountRow>> ListSessionTagsAsync()
        {
            ES.Proto.Engine.SessionTagsReply reply = await Task.Run(() => _clients.Engine.GetSessionTags(
                new ES.Proto.Engine.SessionListRequest { Clientid = Client(), Timestamp = Now() }));

            if (reply.Status?.Success == false)
                return new List<TagCountRow>();

            return reply.Tags.Select(x => new TagCountRow(x.Tag, x.Count)).ToList();
        }

        public async Task<SessionOpResult> SetSessionTagsAsync(string sessionId, IEnumerable<string> tags)
        {
            try
            {
                ES.Proto.Engine.SessionTagsRequest request = new()
                {
                    Clientid = Client(), Sessionid = sessionId, Timestamp = Now()
                };

                if (tags != null)
                    request.Tags.AddRange(tags);

                ES.Proto.Engine.SessionReply reply = await Task.Run(() => _clients.Engine.SetSessionTags(request));

                return new SessionOpResult(reply.Status?.Success == true,
                                           reply.Status?.Success == true ? null : string.Join("; ", reply.Status.Messages));
            }
            catch (Exception exc)
            {
                return new SessionOpResult(false, Short(exc));
            }
        }

        public async Task<List<AgentRow>> ListAgentsAsync()
        {
            ES.Proto.Engine.AgentListReply reply = await Task.Run(() => _clients.Engine.GetAgentList(
                new ES.Proto.Engine.AgentListRequest { Clientid = Client(), Timestamp = Now() }));

            if (reply.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", reply.Status.Messages));

            List<AgentRow> rows = new();

            foreach (string id in reply.Agentids)
            {
                try
                {
                    ES.Proto.Engine.AgentResponse info = await Task.Run(() => _clients.Engine.GetAgentInfo(
                        new ES.Proto.Engine.AgentRequest { Clientid = Client(), Agentid = id, Timestamp = Now() }));

                    ES.Proto.Agents.Agent agent = info.Status?.Success == true ? info.Info?.AgentDefinition : null;

                    rows.Add(new AgentRow(id, agent?.Name ?? id, agent?.Description ?? string.Empty,
                                          agent?.LlmProxy?.FirstOrDefault()?.Proxyconnectionid ?? string.Empty));
                }
                catch (Exception)
                {
                    rows.Add(new AgentRow(id, id, string.Empty, string.Empty));
                }
            }

            return rows;
        }

        public async Task<AgentRow> GetAgentAsync(string agentId)
        {
            ES.Proto.Engine.AgentResponse reply = await Task.Run(() => _clients.Engine.GetAgentInfo(
                new ES.Proto.Engine.AgentRequest { Clientid = Client(), Agentid = agentId, Timestamp = Now() }));

            if (reply.Status?.Success == false)
                return null;

            ES.Proto.Agents.Agent agent = reply.Info?.AgentDefinition;

            return new AgentRow(agentId, agent?.Name ?? agentId, agent?.Description ?? string.Empty,
                                agent?.LlmProxy?.FirstOrDefault()?.Proxyconnectionid ?? string.Empty);
        }

        /// <summary>
        /// Stream one run. The iterator owns the call: when the consumer stops (page closed, request aborted) the
        /// `using` disposes the server stream, which is how the engine learns nobody is listening.
        /// </summary>
        public async IAsyncEnumerable<RunUpdate> StartAgentAsync(string agentId, string prompt,
                                                                 IReadOnlyList<string> attachmentPaths, string threadId,
                                                                 [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            ES.Proto.Engine.StartAgentRequest request = new()
            {
                Clientid = Client(),
                Agentid = agentId,
                Threadid = threadId ?? string.Empty,
                Timestamp = Now(),
                Prompt = new ES.Proto.Agents.Prompt { Id = Guid.NewGuid().ToString(), Tag = "user", Text = prompt ?? string.Empty }
            };

            if (attachmentPaths != null)
            {
                foreach (string path in attachmentPaths)
                    request.Prompt.Parts.Add(new ES.Proto.Chat.ContentPart { Path = path });
            }

            using AsyncServerStreamingCall<ES.Proto.Engine.OperationStatusUpdate> call = _clients.Engine.StartAgent(request);

            while (await call.ResponseStream.MoveNext(cancellationToken))
            {
                ES.Proto.Engine.OperationStatusUpdate update = call.ResponseStream.Current;

                yield return new RunUpdate(
                    update.Progress?.Step ?? 0,
                    KindOf(update.Progress?.Kind ?? ES.Proto.Engine.EventKind.Unspecified),
                    update.Progress?.State ?? string.Empty,
                    update.Progress?.Agentmsg ?? string.Empty,
                    update.Progress?.Toolname ?? string.Empty,
                    update.Status?.Success ?? false)
                {
                    // The engine's operation id is the session id, so the page can open the log of a run
                    // that is still going, and stop it by the same id.
                    OperationId = update.Progress?.Info?.Operationid ?? string.Empty
                };
            }
        }

        public async Task<SessionOpResult> StopOperationAsync(string operationId)
        {
            try
            {
                ES.Proto.Engine.StopOperationReply reply = await Task.Run(() => _clients.Engine.StopOperation(
                    new ES.Proto.Engine.StopOperationRequest { Clientid = Client(), Operationid = operationId, Timestamp = Now() }));

                return new SessionOpResult(reply.Status?.Success == true,
                                           reply.Status?.Success == true ? null : string.Join("; ", reply.Status.Messages));
            }
            catch (Exception exc)
            {
                return new SessionOpResult(false, Short(exc));
            }
        }

        private static string Short(Exception exc) => (exc.GetType().Name + ": " + exc.Message).Split('\n')[0];
    }
}
