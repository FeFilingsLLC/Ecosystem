using ES.Proto.Engine;
using Fe.Proto.Clients;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ES.Projects
{
    /// <summary>
    /// An engine's agent roster — who a card may be assigned to, on that engine.
    ///
    /// ⚠️ Read LIVE from the engine, never copied: a copy drifts the moment an agent is added, and the
    /// engine is the thing that knows which agents can actually run (the owner's decision 1).
    ///
    /// ⚠️ AGENT IDS BELONG TO ONE ENGINE. Two engines can both have `software-1` and they are different
    /// agents with different prompts, tools and skills — which is why every call here names the engine.
    /// </summary>
    public interface IAgentRoster
    {
        Task<IReadOnlyCollection<string>> IdsAsync(string engineId);
    }

    /// <summary>
    /// Asks the engine over the gRPC the harness already speaks, and caches the answer briefly per engine —
    /// the picker polls and a board full of cards would otherwise be one engine call per keystroke.
    ///
    /// Throwing on failure is deliberate: the caller treats an unreachable engine as "roster UNAVAILABLE"
    /// (an assignment is then refused), which is not the same as "no agents exist" — an empty picker reads
    /// as the latter and would be a lie.
    /// </summary>
    public sealed class EngineRoster : IAgentRoster
    {
        readonly EngineClients _clients;
        readonly TimeSpan _cacheFor;
        readonly Dictionary<string, Cached> _cache = new Dictionary<string, Cached>(StringComparer.OrdinalIgnoreCase);
        readonly object _sync = new object();

        sealed class Cached
        {
            public IReadOnlyCollection<string> Ids;
            public DateTime At;
        }

        public EngineRoster(EngineClients clients, TimeSpan? cacheFor = null)
        {
            _clients = clients;
            _cacheFor = cacheFor ?? TimeSpan.FromSeconds(30);
        }

        public async Task<IReadOnlyCollection<string>> IdsAsync(string engineId)
        {
            string key = string.IsNullOrWhiteSpace(engineId) ? EngineDirectory.DefaultId : engineId.Trim();

            lock (_sync)
            {
                if (_cache.TryGetValue(key, out Cached cached) && DateTime.UtcNow - cached.At < _cacheFor)
                    return cached.Ids;
            }

            esengine.esengineClient client = _clients.Client(key);

            AgentListReply reply = await client.GetAgentListAsync(new AgentListRequest
            {
                Clientid = new ClientId { Id = "es-projects" },
                Timestamp = ES.Proto.Utilities.Now()
            });

            if (reply.Status != null && !reply.Status.Success)
                throw new InvalidOperationException(
                    "the engine refused GetAgentList: " + string.Join("; ", reply.Status.Messages));

            List<string> ids = reply.Agentids.ToList();

            lock (_sync)
            {
                _cache[key] = new Cached { Ids = ids, At = DateTime.UtcNow };
            }

            return ids;
        }

        /// <summary>Drop an engine's cached roster — used when its address changes or a probe is asked for.</summary>
        public void Forget(string engineId)
        {
            lock (_sync)
            {
                _cache.Remove(string.IsNullOrWhiteSpace(engineId) ? EngineDirectory.DefaultId : engineId.Trim());
            }
        }
    }
}
