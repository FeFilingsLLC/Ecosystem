using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ES.Central.Ui
{
    /// <summary>
    /// One model the provider offers, as it described it. A zero value means it did not say.
    ///
    /// ⚠️ The capability answer CARRIES HERE TOO (card #32). It used to be dropped at the mapping into this row,
    /// so a list offered by an image-capable provider looked exactly like a list of chat models and a console
    /// could offer one as a chat connection without saying so. Both output bits stay distinct: absence is
    /// UNDETERMINED, never "text-only" — the same tri-state contract as <see cref="ProxyCapabilities"/>.
    /// </summary>
    public sealed record RemoteModelRow(string Id, long ContextWindow)
    {
        /// <summary>The provider's own answer about this model, or null when it said nothing at all.</summary>
        public ProxyCapabilities Capabilities { get; init; }

        /// <summary>
        /// Whether the provider declared this model to GENERATE IMAGES.
        ///
        /// <c>false</c> here means either "the provider answered and it does not generate images" or "the
        /// provider said nothing"; use <see cref="OutputIsDeclared"/> to tell the two apart.
        /// </summary>
        public bool GeneratesImages => Capabilities != null && Capabilities.OutputDeclared && Capabilities.GeneratesImages;

        /// <summary>Whether the provider answered the OUTPUT question at all. False = UNDETERMINED.</summary>
        public bool OutputIsDeclared => Capabilities != null && Capabilities.OutputDeclared;
    }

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
