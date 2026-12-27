using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Central.Ui;
using ES.Proto.Agents;
using ES.Proto.Engine;
using ES.Proto.Tools;
using Fe.Proto.Clients;
using Fe.Proto.TimeKeeping;
using PageMemoryWriteRequest = ES.Central.Ui.AgentMemoryWriteRequest;

namespace ES.Web.Central.Harness
{
    /// <summary>
    /// The web console's answer to <see cref="IEngineAgentHost"/>: an agent's definition, and the tools its
    /// connection offers.
    ///
    /// ⚠️ THE MAPPING IS HERE AND NOWHERE ELSE. The page holds <see cref="AgentDefinition"/>, never an
    /// <c>ES.Proto.Agents.Agent</c>; this class is the one place that knows a proto field's C# property is not a
    /// naive PascalCase of its name (<c>llm_proxy</c> → <c>LlmProxy</c>, <c>agent_definition</c> →
    /// <c>AgentDefinition</c>) and that <c>UpdateAgentInfo</c> takes an <c>AgentInfo</c> envelope.
    ///
    /// ⚠️ <see cref="SaveAsync"/> CONVERTS EVERY FIELD, including the ones the editor cannot show. The engine
    /// replaces the definition wholesale, so a field this mapping forgot is a field a save deletes — and nobody
    /// sees it until the agent behaves differently.
    /// </summary>
    public sealed class ServerEngineAgentHost : IEngineAgentHost
    {
        private readonly HarnessClients _clients;

        public ServerEngineAgentHost(HarnessClients clients) => _clients = clients;

        private static ClientId NewClient() => new() { Id = "es-web-central" };

        private static TimeStamp Now() => new() { Unixtime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() };

        public async Task<List<string>> ListIdsAsync()
        {
            AgentListReply reply = await Task.Run(() => _clients.Engine.GetAgentList(
                new AgentListRequest { Clientid = NewClient(), Timestamp = Now() }));

            Require(reply?.Status, "list the agents");

            return reply.Agentids.ToList();
        }

        public async Task<AgentDefinition> GetAsync(string id)
        {
            AgentResponse reply = await Task.Run(() => _clients.Engine.GetAgentInfo(
                new AgentRequest { Clientid = NewClient(), Agentid = id ?? string.Empty, Timestamp = Now() }));

            Require(reply?.Status, $"read agent {id}");

            if (reply.Info?.AgentDefinition == null)
                throw new InvalidOperationException($"read agent {id}: the engine returned no definition");

            return ToDefinition(reply.Info.AgentDefinition);
        }

        public async Task<AgentSaveResult> SaveAsync(AgentDefinition agent, string memoryBaseSha)
        {
            if (agent == null)
                throw new InvalidOperationException("save the agent: nothing to save");

            // Assigning even "" marks the optional field PRESENT. That is deliberate: this console always
            // claims the memory base it read, so the engine checks it instead of treating us as an old client.
            var request = new AgentInfo
            {
                AgentDefinition = ToProto(agent),
                MemoryBaseSha = memoryBaseSha ?? string.Empty
            };

            AgentResponse reply = await Task.Run(() => _clients.Engine.UpdateAgentInfo(request));

            Require(reply?.Status, $"save agent {agent.Id}");

            // What the ENGINE stored, not what was sent: the editor treats that as unmodified, so a field the
            // engine normalises (an empty system prompt id becomes "sysPrompt", say) does not leave the page
            // permanently dirty. The reply's sha is likewise read back off disk by the engine, not guessed here.
            return new AgentSaveResult
            {
                Agent = reply.Info?.AgentDefinition == null
                    ? agent.Clone()
                    : ToDefinition(reply.Info.AgentDefinition),
                MemoryBaseSha = reply.Info != null && reply.Info.HasMemoryBaseSha
                    ? reply.Info.MemoryBaseSha
                    : memoryBaseSha ?? string.Empty
            };
        }

        public async Task<AgentMemory> MemoryAsync(string id)
        {
            AgentMemoryReply reply = await Task.Run(() => _clients.Engine.GetAgentMemory(
                new AgentMemoryRequest
                {
                    Clientid = NewClient(),
                    Agentid = id ?? string.Empty,
                    Timestamp = Now()
                }));

            Require(reply?.Status, $"read memory for agent {id}");
            return ToMemory(reply);
        }

        public async Task<AgentMemory> WriteMemoryAsync(PageMemoryWriteRequest request)
        {
            if (request == null)
                throw new InvalidOperationException("write the agent memory: nothing to write");

            AgentMemoryReply reply = await Task.Run(() => _clients.Engine.WriteAgentMemory(
                new ES.Proto.Engine.AgentMemoryWriteRequest
                {
                    Clientid = NewClient(),
                    Agentid = request.AgentId ?? string.Empty,
                    Timestamp = Now(),
                    Text = request.Text ?? string.Empty,
                    BaseSha = request.BaseSha ?? string.Empty,
                    Actor = request.Actor ?? string.Empty
                }));

            Require(reply?.Status, $"write memory for agent {request.AgentId}");
            return ToMemory(reply);
        }

        public async Task DeleteAsync(string id)
        {
            AgentResponse reply = await Task.Run(() => _clients.Engine.DeleteAgent(
                new AgentRequest { Clientid = NewClient(), Agentid = id ?? string.Empty, Timestamp = Now() }));

            Require(reply?.Status, $"delete agent {id}");
        }

        public async Task<List<AgentToolRow>> ToolsAsync(string agentId)
        {
            ToolListReply reply = await Task.Run(() => _clients.Engine.GetToolList(new ToolListRequest
            {
                Clientid = NewClient(),
                Agentid = agentId ?? string.Empty,
                Timestamp = Now()
            }));

            Require(reply?.Status, "list the tools");

            return reply.Tools
                .Select(t => new AgentToolRow(t.Name, t.Description, t.Source))
                .ToList();
        }

        /// <summary>
        /// The memory cap off the wire (a proto uint32) into this form's int, WITHOUT letting an absurd value
        /// land on a NEGATIVE cap: casting a uint32 above int.MaxValue gives a negative int, and a negative
        /// cap is not "no limit" to <c>AgentLimits.MemoryMaxBytes</c> — it is a refusal of every write. Values
        /// above int are clamped to int.MaxValue, which the engine already reads as "effectively no cap".
        /// </summary>
        private static int FromWire(uint bytes) => bytes > int.MaxValue ? int.MaxValue : (int)bytes;

        /// <summary>
        /// And back again. ⚠️ A negative or zero number in the editor must NOT wrap to a huge uint32 (which
        /// would read as an enormous override instead of "use the engine-level cap"): 0 means exactly that,
        /// and is sent as 0. Same ceiling as reading, so a save writes back what the last read gave.
        /// </summary>
        private static uint ToWire(int bytes)
        {
            if (bytes <= 0)
                return 0u;

            return bytes > int.MaxValue ? (uint)int.MaxValue : (uint)bytes;
        }

        private static void Require(Status status, string what)
        {
            if (status == null)
                throw new InvalidOperationException($"{what}: the engine returned nothing");

            if (!status.Success)
                throw new InvalidOperationException($"{what}: " + string.Join("; ", status.Messages));
        }

        // ---------------------------------------------------------------- proto → page

        private static AgentMemory ToMemory(AgentMemoryReply reply) => new()
        {
            Text = reply.Text ?? string.Empty,
            Bytes = reply.Bytes,
            Sha = reply.Sha ?? string.Empty,
            CapBytes = reply.CapBytes,
            CapSource = reply.CapSource ?? string.Empty,
            LastChanged = reply.LastChanged ?? string.Empty,
            LastActor = reply.LastActor ?? string.Empty,
            History = reply.History.Select(h => new AgentMemoryWrite
            {
                At = h.At ?? string.Empty,
                Actor = h.Actor ?? string.Empty,
                Bytes = h.Bytes,
                Sha = h.Sha ?? string.Empty
            }).ToList()
        };

        private static AgentDefinition ToDefinition(Agent agent) => new()
        {
            Id = agent.Id ?? string.Empty,
            Name = agent.Name ?? string.Empty,
            Description = agent.Description ?? string.Empty,
            Memory = agent.Memory ?? string.Empty,
            MaxSteps = agent.MaxSteps,
            MaxTotalSteps = agent.MaxTotalSteps,
            RunDeadlineSeconds = agent.RunDeadlineSeconds,
            RunWallCapSeconds = agent.RunWallCapSeconds,
            MaxConsecutiveFailures = agent.MaxConsecutiveFailures,
            MemoryMaxBytes = FromWire(agent.MemoryMaxBytes),
            SystemPrompt = new AgentPrompt
            {
                Id = agent.SystemPrompt?.Id ?? string.Empty,
                Tag = agent.SystemPrompt?.Tag ?? string.Empty,
                Text = agent.SystemPrompt?.Text ?? string.Empty,
                Parts = agent.SystemPrompt?.Parts
                    .Select(p => new PromptPart(p.Path, p.Mime, p.Size, p.Type, p.Sha256))
                    .ToList() ?? new List<PromptPart>()
            },
            LlmProxy = agent.LlmProxy
                .Select(c => new AgentProxyChoice
                {
                    Id = c.Id ?? string.Empty,
                    Url = c.Url ?? string.Empty,
                    Model = c.Model ?? string.Empty,
                    Tag = c.Tag ?? string.Empty,
                    ProxyConnectionId = c.Proxyconnectionid ?? string.Empty
                })
                .ToList(),
            ToolIds = agent.ToolIds.ToList(),
            SkillIds = agent.SkillIds.ToList(),
            DispatchableAgentIds = agent.DispatchableAgentIds.ToList(),
            ImageProxyConnectionId = agent.ImageProxyConnectionId ?? string.Empty
        };

        // ---------------------------------------------------------------- page → proto

        private static Agent ToProto(AgentDefinition agent)
        {
            var proto = new Agent
            {
                Id = agent.Id ?? string.Empty,
                Name = agent.Name ?? string.Empty,
                Description = agent.Description ?? string.Empty,
                Memory = agent.Memory ?? string.Empty,
                MaxSteps = agent.MaxSteps,
                MaxTotalSteps = agent.MaxTotalSteps,
                RunDeadlineSeconds = agent.RunDeadlineSeconds,
                RunWallCapSeconds = agent.RunWallCapSeconds,
                MaxConsecutiveFailures = agent.MaxConsecutiveFailures,
                MemoryMaxBytes = ToWire(agent.MemoryMaxBytes),
                ImageProxyConnectionId = agent.ImageProxyConnectionId ?? string.Empty,
                SystemPrompt = new Prompt
                {
                    Id = agent.SystemPrompt?.Id ?? string.Empty,
                    Tag = agent.SystemPrompt?.Tag ?? string.Empty,
                    Text = agent.SystemPrompt?.Text ?? string.Empty
                }
            };

            // ⚠️ The attachment REFERENCES the prompt already carried. Carried through with every field of the
            // reference (type, path, mime, size, sha256): this form cannot edit them, so a save must not drop
            // them — and ContentPart.Content is WIRE ONLY and is deliberately never written to a record.
            foreach (PromptPart part in agent.SystemPrompt?.Parts ?? new List<PromptPart>())
            {
                proto.SystemPrompt.Parts.Add(new ES.Proto.Chat.ContentPart
                {
                    Type = part.Type ?? string.Empty,
                    Path = part.Path ?? string.Empty,
                    Mime = part.Mime ?? string.Empty,
                    Size = part.Size,
                    Sha256 = part.Sha256 ?? string.Empty
                });
            }

            foreach (AgentProxyChoice choice in agent.LlmProxy ?? new List<AgentProxyChoice>())
            {
                proto.LlmProxy.Add(new ES.Proto.Agents.LLMProxyConnection
                {
                    Id = choice.Id ?? string.Empty,
                    Url = choice.Url ?? string.Empty,
                    Model = choice.Model ?? string.Empty,
                    Tag = choice.Tag ?? string.Empty,
                    Proxyconnectionid = choice.ProxyConnectionId ?? string.Empty
                });
            }

            proto.ToolIds.AddRange((agent.ToolIds ?? new List<string>()).Where(id => !string.IsNullOrEmpty(id)));
            proto.SkillIds.AddRange((agent.SkillIds ?? new List<string>()).Where(id => !string.IsNullOrEmpty(id)));
            proto.DispatchableAgentIds.AddRange(
                (agent.DispatchableAgentIds ?? new List<string>()).Where(id => !string.IsNullOrEmpty(id)));

            return proto;
        }
    }
}
