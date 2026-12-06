using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ES.Central.Ui
{
    /// <summary>One model the provider offers, as it described it. A zero value means it did not say.</summary>
    public sealed record RemoteModelRow(string Id, long ContextWindow);

    /// <summary>
    /// The LLM proxy's OWN connection list — the models it serves — as opposed to the engine's catalogue of proxy
    /// SERVICES (IProxyHost). Same message shape, two different lists on two different boxes.
    ///
    /// ⚠️ This is the connections half of the page only. Call behaviour, MCP tool servers and the chat playground
    /// share the page with it and have not moved.
    /// </summary>
    public interface IProxyConnectionHost
    {
        Task<List<ProxyRow>> ListAsync();

        /// <summary>The connection as an editable draft, or null when there is no such id.</summary>
        Task<ProxyDraft> DraftAsync(string id);

        /// <summary>Add when <see cref="ProxyDraft.IsNew"/>, update otherwise. Returns the id the proxy used.</summary>
        Task<string> SaveAsync(ProxyDraft draft);

        Task RemoveAsync(string id);

        /// <summary>
        /// The models the provider at <paramref name="url"/> says it offers. The URL is the CHAT endpoint as it
        /// would be stored; the model list is derived from it.
        /// </summary>
        Task<List<RemoteModelRow>> RemoteModelsAsync(string url, string apiKey);

        /// <summary>Ask the provider for one model's context window and store it on the connection.</summary>
        Task<int> RefreshContextWindowAsync(string id);
    }
}
