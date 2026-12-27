using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ES.Central.Ui
{
    /// <summary>
    /// What a model can do.
    ///
    /// ⚠️ <see cref="Declared"/> and <see cref="OutputDeclared"/> are separate answers, not decoration. The first
    /// covers input modalities and supported parameters; the second covers what the model emits. Proto3 cannot tell
    /// `false` from "nobody said", so an undeclared side is UNDETERMINED, never "no". In particular, an input answer
    /// must not make a silent output side read as text-only.
    /// </summary>
    public sealed class ProxyCapabilities
    {
        public bool Declared { get; set; }
        public bool Vision { get; set; }
        public bool Reasoning { get; set; }
        public bool Tools { get; set; }
        public bool JsonSchema { get; set; }
        public bool OutputDeclared { get; set; }
        public bool GeneratesImages { get; set; }
    }

    /// <summary>
    /// Per-token price in USD, as the provider quotes it. This records a per-TOKEN price only: an image
    /// model is billed per image and has no field to say so — see `Pricing` in src/ES.Proto/llm_proxy.proto
    /// and board card 33.
    ///
    /// ⚠️ Same reason as <see cref="ProxyCapabilities.Declared"/>: 0/0 is "free" AND "nobody said", and the
    /// estate's "all free options before paid" rule turns on which one it is.
    /// </summary>
    public sealed class ProxyPricing
    {
        public bool Declared { get; set; }
        public double PromptPerToken { get; set; }
        public double CompletionPerToken { get; set; }
    }

    /// <summary>One proxy service the engine may use, as the list shows it.</summary>
    public sealed record ProxyRow(string Id, string Url, string Model, string Description,
                                  int ContextWindow, ProxyCapabilities Capabilities, ProxyPricing Pricing,
                                  int TimeoutSeconds = 0);

    /// <summary>
    /// One MODEL a proxy offers: its connection id and the model that connection is pointed at.
    ///
    /// ⚠️ The id is what an agent selects, not the name — the proxy asks the connection's own model, so
    /// re-pointing a connection at a different model must not require editing every agent that uses it.
    /// The optional output flags describe THAT connection; a false GeneratesImages means nothing unless
    /// OutputDeclared is true, because an undeclared output side is unknown rather than text-only.
    /// </summary>
    public sealed record ProxyModelRow(string ConnectionId, string Model,
                                       bool OutputDeclared = false, bool GeneratesImages = false)
    {
        /// <summary>The operator-facing output label; silence about output must remain visibly unknown.</summary>
        public string ImageOutputLabel => !OutputDeclared
            ? "output unknown"
            : GeneratesImages ? "generates images" : "does not generate images";
    }

    /// <summary>
    /// A proxy being edited. A class with settable properties: the form edits it in place.
    ///
    /// ⚠️ <see cref="ContextWindow"/> is TEXT and <see cref="ContextWindowValue"/> is what it parses to. Blank
    /// means "not told", and the engine falls back to its own default — a connection that declares nothing is not
    /// a connection with no window, and treating it as one switches context summarisation off for every agent
    /// that uses it.
    /// </summary>
    public sealed class ProxyDraft
    {
        public string Id { get; set; } = "";
        public string Url { get; set; } = "";
        public string Model { get; set; } = "";
        public string ApiKey { get; set; } = "";
        public string Description { get; set; } = "";
        public string ContextWindow { get; set; } = "";

        /// <summary>
        /// Per-attempt timeout in seconds for an LLM connection, or blank to use the proxy's own
        /// LLMQUERYTIMEOUTSECONDS ("Call behaviour"). Text for the same reason as ContextWindow: blank means
        /// "no override", which an edit sends as an empty pair so the proxy removes the stored one.
        /// </summary>
        public string TimeoutSeconds { get; set; } = "";

        /// <summary>
        /// Every config pair the entry already had, EXCEPT the description.
        ///
        /// ⚠️ Carried, not edited. The description lives in the same key/value bag as everything else the engine
        /// stores about a connection, and a save that rebuilt the bag from the form alone would quietly delete
        /// whatever else was in it.
        /// </summary>
        public List<KeyValuePair<string, string>> OtherConfig { get; set; } = new();

        /// <summary>Carried through untouched: the form does not edit them yet, and a save must not erase them.</summary>
        public ProxyCapabilities Capabilities { get; set; } = new();

        public ProxyPricing Pricing { get; set; } = new();

        public bool IsNew { get; set; }
    }

    /// <summary>
    /// The proxy services an engine may use: the first half of the page that used to be called "Proxy Servers".
    ///
    /// ⚠️ The agent chains and the engine's behaviour settings are NOT here. They shared a page without saying so;
    /// they are a different question ("which proxy does this agent try first") and get their own surface.
    /// </summary>
    public interface IProxyHost
    {
        Task<List<ProxyRow>> ListAsync();

        /// <summary>The proxy as an editable draft, or null when there is no such id.</summary>
        Task<ProxyDraft> DraftAsync(string id);

        /// <summary>Add when <see cref="ProxyDraft.IsNew"/>, update otherwise. Returns the id the engine used.</summary>
        Task<string> SaveAsync(ProxyDraft draft);

        /// <summary>
        /// Remove a proxy. The engine refuses while an agent still selects it and names them, so the refusal is
        /// surfaced in the engine's own words rather than as "failed".
        /// </summary>
        Task DeleteAsync(string id);

        /// <summary>Ping the proxy at <paramref name="url"/> and report what answered.</summary>
        Task<ProbeResult> TestAsync(string url);

        /// <summary>
        /// The models the proxy at <paramref name="url"/> offers — its own connections, read from it.
        ///
        /// ⚠️ Asked at the URL the catalogue entry names, not at whatever proxy this console was configured
        /// with: a catalogue entry that points at another box has to be asked at that address, and showing one
        /// proxy's models under another proxy's URL would offer a choice the engine cannot honour.
        ///
        /// ⚠️ It THROWS when the proxy cannot be reached, with the transport's own words, because the page has
        /// to say WHY a service's models are missing rather than show an empty list as fact ("this proxy reports
        /// no models" and "nothing answered at that address" are different sentences, and one of them is a lie).
        /// </summary>
        Task<List<ProxyModelRow>> ModelsAsync(string url);
    }
}
