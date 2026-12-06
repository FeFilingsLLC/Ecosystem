using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Central.Ui;
using ES.Proto.Agents;
using ES.Proto.Engine;
using Fe.Proto.Clients;
using Fe.Proto.TimeKeeping;

namespace ES.Web.Central.Harness
{
    /// <summary>
    /// The web console's answer to <see cref="IAgentRoutingHost"/>: agent chains behind the interface.
    ///
    /// ⚠️ An agent's chain is NOT the engine's proxy catalogue. The catalogue entry is an LLMConnection; the agent
    /// holds LLMProxyConnection, which is leaner and carries `proxyconnectionid` — the connection ON that proxy,
    /// which is what actually decides the model. That id lives on the proxy, not in the engine's catalogue, so
    /// this host can reorder and remove entries but cannot invent a correct new one. Adding needs the proxy's own
    /// connection list, which is its own piece of work.
    /// </summary>
    public sealed class ServerAgentRoutingHost : IAgentRoutingHost
    {
        private readonly HarnessClients _clients;

        public ServerAgentRoutingHost(HarnessClients clients) => _clients = clients;

        private static ClientId NewClient() => new() { Id = "es-web-central" };

        private static TimeStamp Now() => new() { Unixtime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() };

        public async Task<List<AgentRouteRow>> ListAsync()
        {
            AgentListReply list = await Task.Run(() => _clients.Engine.GetAgentList(
                new AgentListRequest { Clientid = NewClient(), Timestamp = Now() }));

            if (list?.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", list.Status.Messages));

            var rows = new List<AgentRouteRow>();

            foreach (string agentId in list?.Agentids ?? Enumerable.Empty<string>())
            {
                Agent agent = await ReadAsync(agentId);

                if (agent == null) continue;

                rows.Add(new AgentRouteRow(
                    agent.Id,
                    string.IsNullOrWhiteSpace(agent.Name) ? agent.Id : agent.Name,
                    agent.LlmProxy?.Select(c => c.Id).Where(id => !string.IsNullOrWhiteSpace(id)).ToList()
                        ?? new List<string>()));
            }

            return rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public Task MoveAsync(string agentId, int index, int delta) =>
            MutateAsync(agentId, chain =>
            {
                int target = index + delta;

                if (index < 0 || index >= chain.Count || target < 0 || target >= chain.Count)
                    return false;

                LLMProxyConnection moved = chain[index];

                chain.RemoveAt(index);
                chain.Insert(target, moved);

                return true;
            });

        public Task RemoveAsync(string agentId, int index) =>
            MutateAsync(agentId, chain =>
            {
                if (index < 0 || index >= chain.Count) return false;

                chain.RemoveAt(index);

                return true;
            });

        /// <summary>
        /// Fetch the agent NOW, let <paramref name="change"/> edit the chain in place, write it back.
        ///
        /// ⚠️ The read is inside this method on purpose. A caller holding an agent loaded earlier would write a
        /// stale definition over whatever changed since — on the Engine page, or by hand in agents.json.
        /// </summary>
        private async Task MutateAsync(string agentId, Func<IList<LLMProxyConnection>, bool> change)
        {
            Agent agent = await ReadAsync(agentId);

            if (agent == null)
                throw new InvalidOperationException($"[{agentId}] could not be read");

            if (!change(agent.LlmProxy))
                return;

            AgentResponse reply = await Task.Run(() => _clients.Engine.UpdateAgentInfo(
                new AgentInfo { AgentDefinition = agent }));

            if (reply == null)
                throw new InvalidOperationException($"[{agentId}] the engine returned nothing");

            if (reply.Status?.Success == false)
                throw new InvalidOperationException($"[{agentId}] refused: " + string.Join("; ", reply.Status.Messages));
        }

        private async Task<Agent> ReadAsync(string agentId)
        {
            AgentResponse reply = await Task.Run(() => _clients.Engine.GetAgentInfo(
                new AgentRequest { Clientid = NewClient(), Agentid = agentId, Timestamp = Now() }));

            return reply?.Info?.AgentDefinition;
        }
    }
}
