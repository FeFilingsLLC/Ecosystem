using Fe.Core;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace ES.LLM.RpcWrapper.Service
{
    /// <summary>
    /// Asking the model's own API how much context it holds.
    ///
    /// The window is a property of the model, and until now it was a number a person typed into a console:
    /// right when someone remembered, wrong the moment a model was swapped, and absent for every connection
    /// nobody had got round to. The endpoints already know — Ollama reports `context_length` for the models it
    /// has loaded, and an OpenAI-compatible `/v1/models` carries the same field — so the proxy asks, and
    /// stores the answer on the connection record where the engine reads it.
    ///
    /// ⚠️ **Never guesses.** A response that does not name the model, or does not carry a window, leaves the
    /// stored value alone. A wrong window is worse than no window, because the engine measures every run's
    /// context against it and decides when to summarise.
    ///
    /// ⚠️ Card #28 added the same rule for a whole kind of connection: this probe is never CALLED for an
    /// image connection (see ModelProbeEligibility), because the derivation above lands on a real catalogue
    /// for almost any path under the host and would report a window as though it were true. Callers ask
    /// first; Detect itself knows nothing about capabilities.
    /// </summary>
    internal static class ContextWindowProbe
    {
        /// <summary>Short on purpose: a probe is a courtesy, and a slow one must not hold up a connection.</summary>
        const int TIMEOUT_SECONDS = 10;

        /// <summary>
        /// The URLs worth trying for a connection's model list, most likely first.
        ///
        /// A connection's URL is the **chat** endpoint (`…/v1/chat/completions`), so the models list is a
        /// sibling of *that* path rather than of the last segment: OpenAI-compatible endpoints put it two
        /// levels up (`/v1/models`, not `/v1/chat/models`). Ollama's native running-models endpoint sits at
        /// the host root, and it is the only one that reports a window for a local GGUF model, so it is tried
        /// first. Two candidate paths are offered because providers disagree about the depth.
        /// </summary>
        internal static List<string> Candidates(string chatUrl)
        {
            List<string> urls = new List<string>();

            if (string.IsNullOrWhiteSpace(chatUrl) || !Uri.IsWellFormedUriString(chatUrl, UriKind.Absolute))
                return urls;

            Uri uri = new Uri(chatUrl);
            string root = $"{uri.Scheme}://{uri.Authority}";

            urls.Add($"{root}/api/ps");

            string path = uri.AbsolutePath.TrimEnd('/');
            List<string> segments = new List<string>(path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries));

            // `/v1/chat/completions` → `/v1/models` (drop the verb and the vendor path), and
            // `/some/api/chat/completions` → `/some/api/models` for the deeper shape.
            for (int drop = 1; drop <= 2 && segments.Count >= drop; drop++)
            {
                List<string> trimmed = segments.GetRange(0, segments.Count - drop);
                string candidate = $"{root}/{string.Join("/", trimmed)}/models";

                if (!urls.Contains(candidate))
                    urls.Add(candidate);
            }

            return urls;
        }

        /// <summary>
        /// Ask, and return the window, or 0 when no endpoint would say.
        /// </summary>
        internal static long Detect(string chatUrl, string apiKey, string model)
        {
            // ⚠️ Azure publishes no context window that a deployment-scoped call can reach: the deployment
            // route has no /models sibling, and the resource's model list carries capabilities but not a
            // window. Trying the OpenAI-compatible candidates there produced three 404s and then reported
            // "the endpoint did not say", which reads as a bug in this probe rather than a fact about the
            // provider. Say the true thing instead, and leave the connection's manual value in force.
            if (LlmRequestOptions.IsAzureHost(chatUrl))
            {
                Logging.Info($"Context window for model [{model}] is not published by Azure; set it on the connection.");

                return 0;
            }

            foreach (string url in Candidates(chatUrl))
            {
                try
                {
                    using (HttpClient http = new HttpClient() { Timeout = TimeSpan.FromSeconds(TIMEOUT_SECONDS) })
                    {
                        if (!string.IsNullOrWhiteSpace(apiKey))
                        {
                            http.DefaultRequestHeaders.Authorization =
                                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
                        }

                        long window = ExtractContextWindow(http.GetStringAsync(url).Result, model);

                        if (window > 0)
                        {
                            Logging.Info($"Context window for model [{model}]: {window} tokens (from {url})");

                            return window;
                        }
                    }
                }
                catch (Exception exc)
                {
                    // Not an error worth shouting about: an endpoint that does not offer a model list is the
                    // normal case for plenty of providers, and the manual value stays in force.
                    Logging.Info($"No context window from {url} for model [{model}]: {exc.Message}");
                }
            }

            return 0;
        }

        /// <summary>
        /// The window for `model` out of a models response, or 0 when it does not say.
        ///
        /// A regex rather than a parser, for two reasons: this assembly is netstandard2.0 with no JSON library,
        /// and the shapes differ anyway — Ollama's `/api/ps` answers
        /// `{"models":[{"context_length":65537,"details":{…},"model":"Qwen3.8-27B"}]}` while an
        /// OpenAI-compatible `/v1/models` answers `{"data":[{"id":"vendor/model","context_length":131072}]}`.
        ///
        /// ⚠️ **`max_model_len` COUNTS, and so does llama.cpp's `n_ctx`.** vLLM reports its window only under
        /// `max_model_len` — it never emits `context_length` — so a probe that looked for `context_length`
        /// alone answered "the endpoint did not report a context window" for the estate's own the inference host
        /// (measured 2026-10-14), even though `GET /v1/models` plainly carried `"max_model_len": 32768`.
        /// llama.cpp does the same in its own dialect: `/v1/models` carries `"meta": { …, "n_ctx": 262144 }`
        /// and `/props` carries `default_generation_settings.n_ctx`, neither of which is either of the other
        /// two names (measured 2026-11-16 on the inference host, which is why its own model's refresh failed).
        /// Three names, one meaning.
        ///
        /// ⚠️ Each window is paired with the model's name by looking **around it**, not by splitting
        /// the body on braces: an object here has nested ones (`details`) and a split puts the window in a
        /// different piece from the name that identifies it — which is exactly how the first version of this
        /// silently found nothing on a response that plainly carried the number.
        ///
        /// ⚠️ Never guesses between models: a response that lists many and names none of them getting this
        /// window yields 0. A wrong window is worse than no window, because the engine measures every run
        /// against it.
        /// </summary>
        internal static long ExtractContextWindow(string body, string model)
        {
            if (string.IsNullOrWhiteSpace(body))
                return 0;

            string wanted = (model ?? string.Empty).Trim();

            MatchCollection windows = Regex.Matches(body, "\"(?:context_length|max_model_len|n_ctx)\"\\s*:\\s*(\\d+)");

            if (windows.Count == 0)
                return 0;

            const int AROUND = 800;

            foreach (Match match in windows)
            {
                if (!long.TryParse(match.Groups[1].Value, out long window) || window <= 0)
                    continue;

                if (wanted.Length == 0)
                    return window;

                // Anchor on the name field that PRECEDES this window and is nearest to it — `id` for an
                // OpenAI-shaped list, `model`/`name` for Ollama. A window in the same object as the name
                // belongs to that model; one whose object names a different model is skipped, however
                // close it happens to sit. (The earlier ±800-char search was too loose for any list with
                // more than one model in it: measured 2026-10-14, a two-model response returned the other
                // model's 8192 instead of ours. It only looked right because vLLM serves one model.)
                //
                // ⚠️ THE ID COMES FIRST, AND THAT ORDER IS THE FIX (2026-11-16). An entry carries BOTH an
                // identifier (what a caller names: `deepseek/deepseek-v4.1-flash-1017`) and a display name
                // (`DeepSeek: DeepSeek V4.1 Flash 1017`). Taking whichever quoted field sits nearest the
                // window picks the DISPLAY NAME on OpenRouter — which never contains the id — so a response
                // that plainly reported 1,048,576 was read as "the endpoint did not report a context window",
                // and the console's refresh button failed on every OpenRouter connection. Identify by the id
                // when the response has one; fall back to `model`/`name` only when it does not.
                Match idBefore = NearestName(body, match.Index, "\"id\"\\s*:\\s*\"([^\"]*)\"");

                if (idBefore.Success)
                {
                    if (SameModel(idBefore.Groups[1].Value, wanted))
                        return window;

                    // An identifier is present and it is somebody else's: this window is not ours.
                    continue;
                }

                Match nameBefore = NearestName(body, match.Index, "\"(?:model|name)\"\\s*:\\s*\"([^\"]*)\"");

                if (nameBefore.Success)
                {
                    if (SameModel(nameBefore.Groups[1].Value, wanted))
                        return window;

                    continue;
                }

                // No name in front of it at all: fall back to the loose neighbourhood check.
                int start = Math.Max(0, match.Index - AROUND);
                int length = Math.Min(body.Length - start, AROUND * 2);

                if (body.Substring(start, length).IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0)
                    return window;
            }

            // One window in the whole response and the model is named somewhere in it: that is Ollama's
            // running-models answer, where there is nothing to confuse it with. Two or more, and no name
            // beside either, means this response cannot say which one is ours.
            if (windows.Count == 1 && wanted.Length > 0 && body.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (long.TryParse(windows[0].Groups[1].Value, out long only) && only > 0)
                    return only;
            }

            return 0;
        }

        /// <summary>
        /// The nearest text in <paramref name="body"/> BEFORE <paramref name="index"/> that matches
        /// <paramref name="pattern"/>, searched backwards so "nearest" means the one belonging to this object
        /// rather than to the first one in the list.
        /// </summary>
        static Match NearestName(string body, int index, string pattern) =>
            Regex.Match(body.Substring(0, index), pattern, RegexOptions.RightToLeft);

        /// <summary>
        /// Whether two spellings name the same model. Containment either way, because a provider may quote the
        /// identifier with a prefix (`deepseek/deepseek-v4.1-flash`) while the connection names the whole id,
        /// and Ollama answers with the bare model name.
        /// </summary>
        static bool SameModel(string candidate, string wanted)
        {
            string near = (candidate ?? string.Empty).Trim();

            return near.Length > 0
                   && (near.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0
                       || wanted.IndexOf(near, StringComparison.OrdinalIgnoreCase) >= 0);
        }
    }
}