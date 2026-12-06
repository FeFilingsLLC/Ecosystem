using ES.LLM.Client;
using ES.Proto.Agents;
using ES.Proto.LLM;
using Fe.LLM.Shared.Interfaces;
using System;

namespace ES.Engine.Service
{
    /// <summary>
    /// The one way to build a client for an agent's selected LLM proxy.
    ///
    /// ⚠️ WHY THIS EXISTS. An agent's stored selection (`agents.json`, `llmProxy[0]`) holds an id, a model, a tag
    /// and a `proxyconnectionid` — and NO URL, because the URL belongs to the engine's own proxy catalog and
    /// moving a proxy should be one edit rather than one per agent. `LLMRpcClient` sets its address from
    /// `connection.Url` without resolving anything, so a client built from the raw selection addressed
    /// `http://` and every call died with "The hostname could not be parsed".
    ///
    /// That is exactly what happened: the tool-list path built its client from the stored selection instead of
    /// resolving it the way a run does, and so logged a stack trace on every console refresh — reported as
    /// *"Failed to get MCP list from the LLM server"*, an MCP error that had nothing to do with MCP. The list
    /// came back empty either way, so no tool was ever lost; the cost was an engine journal full of stack
    /// traces, which is precisely the log somebody needs when a run goes wrong.
    ///
    /// The lesson is the shape of this class, not the one-line fix: there were TWO ways to build the same
    /// client and only one of them could work. Build every one here.
    /// </summary>
    internal static class ProxyClients
    {
        /// <summary>
        /// The engine's own catalog entry for an agent's selected proxy, or null when the selection is empty or
        /// this engine does not have it. ⚠️ The catalog WINS over anything on the selection: the stored copy is
        /// a stale echo of an edit somebody made once, and honouring it is how an agent reaches an endpoint the
        /// engine has moved away from.
        /// </summary>
        public static LLMConnection Resolve(LLMProxyConnection selected, ProxyCatalog catalog = null)
        {
            if (selected == null || string.IsNullOrWhiteSpace(selected.Id))
                return null;

            ProxyCatalog source = catalog ?? ESEngineImpl.Proxies;

            return source?.Get(selected.Id);
        }

        /// <summary>
        /// A ready client for an agent's selected proxy, addressed at the resolved URL — or null, never a client
        /// pointing at nothing. A caller that gets null should say so in its own words rather than call it.
        /// </summary>
        public static ILLMProxyClient ForAgent(LLMProxyConnection selected, ProxyCatalog catalog = null)
        {
            return ForResolved(Resolve(selected, catalog), selected?.Tag);
        }

        /// <summary>
        /// The same builder for a caller that has already resolved the entry — so a run resolves once and still
        /// has one way to build the client.
        /// </summary>
        public static ILLMProxyClient ForResolved(LLMConnection resolved, string tag)
        {
            if (resolved == null || string.IsNullOrWhiteSpace(resolved.Url))
                return null;

            return new LLMRpcClient(new LLMProxyConnection()
            {
                Id = resolved.Id,
                Url = resolved.Url,
                Model = resolved.Model,
                Tag = tag ?? string.Empty
            });
        }
    }
}