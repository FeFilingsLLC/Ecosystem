using ES.Proto.LLM;
using Fe.Core;
using System;

namespace ES.LLM.RpcWrapper.Service
{
    /// <summary>
    /// Whether a probe of the model's own API is worth running at all. Card #28.
    ///
    /// Both probes work by deriving sibling URLs from a CHAT address and reading a model catalogue —
    /// `/api/ps`, `/v1/models` (see ContextWindowProbe.Candidates). Nothing about that derivation knows
    /// what KIND of endpoint it landed on, so for an image-only deployment the derived path still answers
    /// 200 with a real list, and the probe then SUCCEEDS with a number that means nothing: a context window
    /// stored against a model that never takes tokens in, or a window displayed for an image generator. A
    /// successful lie is worse than a failure here, which is why the refusal happens BEFORE any HTTP call
    /// rather than by discarding the answer afterwards.
    ///
    /// ⚠️ **Only a declared image answer counts.** The rule is `OutputDeclared && GeneratesImages`.
    /// `OutputDeclared == false` means output is UNDETERMINED — nobody asked, or the provider stayed silent
    /// — and silence must never trigger a refusal (the tri-state contract in llm_proxy.proto's Capabilities
    /// block, and the estate's rule that silence is not a refusal nor free, see DeclaredCapabilityTests).
    /// A text or vision model whose provider published only input modalities keeps its probes as before.
    /// </summary>
    internal static class ModelProbeEligibility
    {
        /// <summary>
        /// What each declined message says. It reads as NOT APPLICABLE, deliberately unlike the existing
        /// failure messages ("The model's endpoint did not report a context window for [...]", "No model
        /// list at any of: …"), which describe an endpoint that was asked and did not answer. This is a
        /// different thing: the question was never worth asking.
        /// </summary>
        internal const string IMAGE_CONNECTION = "Not applicable to an image connection";

        /// <summary>The refusal sentence for one named probe.</summary>
        internal static string NotApplicable(string probe) =>
            $"{IMAGE_CONNECTION}: {probe} measures a chat model.";

        /// <summary>
        /// Whether this connection/endpoint is an image one, and so no probe applies. ONE predicate for
        /// every site, so the tri-state rule above is stated once rather than copied three times.
        ///
        /// <paramref name="capabilities"/> is the record where there is one (`AddLLMConnection`,
        /// `RefreshContextWindow`) and null where there is not (`ListRemoteModels`). Then
        /// <paramref name="url"/> is read instead, which is weaker evidence and cannot be made reliable
        /// (see ListRemoteModels for the reasoning); either way a match refuses before the network is touched.
        /// </summary>
        internal static bool Declines(Capabilities capabilities, string url)
        {
            // 1. Declared image output. Both bits together: OutputDeclared=false is UNDETERMINED, never
            //    "no", so a provider that stayed quiet keeps its probes.
            if (capabilities != null && capabilities.OutputDeclared && capabilities.GeneratesImages)
            {
                Logging.Info("Probe declined: the connection declares image output.");

                return true;
            }

            // 2. No capability record on this path: the URL itself, and only when it plainly names an
            //    image endpoint.
            if (IsImageEndpoint(url))
            {
                Logging.Info($"Probe declined: [{url}] is an image-generation endpoint, not a chat one.");

                return true;
            }

            return false;
        }

        /// <summary>
        /// Whether a URL plainly names an IMAGE endpoint rather than a chat one.
        ///
        /// ⚠️ Weaker evidence than a capability record, used only where none exists. A console normalises
        /// whatever is typed into a CHAT URL before sending it (ES.Web.Central/Pages/LlmProxy.razor
        /// ChatEndpoint), and `…/images/generations` matches none of its branches, so it falls through to
        /// "<url>/v1/chat/completions" and the raw form may never reach us. This catches the addresses that
        /// do arrive unnormalised and claims nothing about the rest — a limitation reported on card #28
        /// rather than hidden, because closing it needs a field on RemoteModelsRequest, which this small
        /// card may not add.
        /// </summary>
        internal static bool IsImageEndpoint(string url)
        {
            string trimmed = (url ?? string.Empty).Trim().TrimEnd('/');

            return trimmed.EndsWith("/images/generations", StringComparison.OrdinalIgnoreCase)
                   || trimmed.EndsWith("/images/edits", StringComparison.OrdinalIgnoreCase)
                   || trimmed.EndsWith("/images", StringComparison.OrdinalIgnoreCase);
        }
    }
}
