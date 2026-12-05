using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Proto.Agents;
using ES.Proto.Engine;

namespace ES.Projects
{
    /// <summary>
    /// What one agent IS, for the callers that have to choose between agents — the CLI's `agents --detail`
    /// and the console's tier panel.
    ///
    /// ⚠️ WHY THIS EXISTS. The engine's agent list is a list of IDS (`AgentListReply.agentids`), so the board
    /// could tell a planner *who exists* but not *what they are*: no description, no model, no skills. An
    /// orchestrator choosing an assignee was choosing between bare strings, and a human setting a tier
    /// could not see which model sat behind the id. The detail comes from `GetAgentInfo`, one call per
    /// agent, cached — the roster is small and changes when a person edits it, not per request.
    /// </summary>
    public sealed class AgentDetails
    {
        public sealed class Detail
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public string Description { get; set; }
            public string Model { get; set; }
            public string Proxy { get; set; }
            public int Tools { get; set; }
            public int Skills { get; set; }
        }

        readonly EngineClients _clients;
        readonly TimeSpan _cacheFor;
        readonly Dictionary<string, (Dictionary<string, Detail> Details, DateTime At)> _cache =
            new Dictionary<string, (Dictionary<string, Detail>, DateTime)>(StringComparer.OrdinalIgnoreCase);
        readonly object _sync = new object();

        public AgentDetails(EngineClients clients, TimeSpan? cacheFor = null)
        {
            _clients = clients;
            _cacheFor = cacheFor ?? TimeSpan.FromSeconds(60);
        }

        public void Forget(string engineId)
        {
            lock (_sync) _cache.Remove(engineId ?? EngineDirectory.DefaultId);
        }

        /// <summary>
        /// id → what that agent is. Best effort per agent: an agent the engine will not describe still
        /// appears with its id, because a missing description must not make an assignable agent invisible.
        /// </summary>
        public async Task<Dictionary<string, Detail>> ForAsync(string engineId, IEnumerable<string> ids)
        {
            string key = string.IsNullOrWhiteSpace(engineId) ? EngineDirectory.DefaultId : engineId.Trim();

            lock (_sync)
            {
                if (_cache.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.At < _cacheFor)
                    return cached.Details;
            }

            esengine.esengineClient client = _clients.Client(key);
            Dictionary<string, Detail> details = new Dictionary<string, Detail>(StringComparer.OrdinalIgnoreCase);

            foreach (string id in ids ?? Enumerable.Empty<string>())
            {
                Detail detail = new Detail { Id = id, Name = id };

                try
                {
                    AgentResponse reply = await client.GetAgentInfoAsync(new AgentRequest { Agentid = id })
                                                        .ResponseAsync.ConfigureAwait(false);

                    Agent agent = reply?.Info?.AgentDefinition;

                    if (agent != null)
                    {
                        detail.Name = string.IsNullOrWhiteSpace(agent.Name) ? id : agent.Name;
                        detail.Description = agent.Description ?? string.Empty;
                        detail.Tools = agent.ToolIds?.Count ?? 0;
                        detail.Skills = agent.SkillIds?.Count ?? 0;

                        LLMProxyConnection proxy = agent.LlmProxy?.FirstOrDefault();

                        if (proxy != null)
                        {
                            detail.Proxy = proxy.Id;
                            detail.Model = proxy.Model;
                        }
                    }
                }
                catch (Exception)
                {
                    // An engine that will not answer one agent's definition is not a reason to fail the
                    // list: the caller gets the id and can still assign it.
                }

                details[id] = detail;
            }

            lock (_sync) _cache[key] = (details, DateTime.UtcNow);

            return details;
        }
    }
}
