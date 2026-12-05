using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ES.Central.Ui
{
    /// <summary>One agent and the proxies it may use, in the order it tries them.</summary>
    public sealed record AgentRouteRow(string Id, string Name, List<string> ProxyIds);

    /// <summary>
    /// Which proxy each agent tries first, and in what order — the second half of what used to be one page.
    ///
    /// ⚠️ EVERY MUTATION IS A FRESH READ-MODIFY-WRITE. The agent is fetched immediately before it is written back,
    /// because reordering from a page loaded ten minutes ago would silently revert anything changed in between —
    /// on the Engine page, or by hand in agents.json. That rule lives here, in one place, rather than in each page
    /// that touches a chain.
    /// </summary>
    public interface IAgentRoutingHost
    {
        Task<List<AgentRouteRow>> ListAsync();

        /// <summary>Move one proxy up (-1) or down (+1) an agent's chain.</summary>
        Task MoveAsync(string agentId, int index, int delta);

        Task RemoveAsync(string agentId, int index);
    }
}
