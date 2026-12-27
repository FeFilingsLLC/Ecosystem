using ES.Proto.LLM;
using Fe.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace ES.LLM.RpcWrapper.Service
{
    /// <summary>
    /// Asking a provider what models it offers, so a console can import a batch of connections
    /// instead of a person typing one row per model.
    ///
    /// ⚠️ **It reports what the endpoint PUBLISHED, and never what it guessed.** The providers are
    /// not comparable: an OpenAI-compatible `/v1/models` names its models and says nothing about
    /// what they can do; OpenRouter adds `input_modalities`, `supported_parameters` and `pricing`;
    /// vLLM adds `max_model_len`; Ollama's `/api/ps` adds `context_length` but only for models it
    /// currently has loaded. So `Capabilities.Declared`, `Capabilities.OutputDeclared` and
    /// `Pricing.Declared` are FALSE when the provider was silent about that side — "cannot see",
    /// "text-only output" and "free" are answers, and a silent provider did not give one. The
    /// difference decides whether a consumer may act on it at all.
    ///
    /// ⚠️ Card #28: callers decline before calling this for an address that names an IMAGE endpoint. A
    /// listing derived from a chat address still answers for such an endpoint, and "N models offered" would
    /// then read as though those models could be imported as chat connections. List itself stays unaware of
    /// capabilities — the decision belongs to the caller, where the connection record lives.
    ///
    /// A regex reader rather than a parser, for the same reason as ContextWindowProbe: this
    /// assembly is netstandard2.0 with no JSON library, and the shapes differ per provider anyway.
    /// The one structural job — cutting the response into per-model objects — is done by walking
    /// the array's braces with string awareness, because these objects NEST (`architecture`,
    /// `pricing`, `permission`), and splitting on braces puts a model's nested objects in the
    /// wrong piece.
    /// </summary>
    internal static class RemoteModelProbe
    {
        /// <summary>Longer than the window probe's: this fetches a catalogue, not one number, and
        /// OpenRouter's list is hundreds of models.</summary>
        const int TIMEOUT_SECONDS = 20;

        /// <summary>
        /// The models a provider offers, and which URL answered.
        ///
        /// ⚠️ The `/models` derivations are tried BEFORE Ollama's running-models endpoint, though
        /// ContextWindowProbe prefers the opposite order: `/api/ps` answers with only what is
        /// loaded right now, which is fine for reading one model's window and wrong for "what can
        /// I import".
        /// </summary>
        internal static List<RemoteModel> List(string chatUrl, string apiKey, out string source, out string error)
        {
            source = null;
            error = null;

            List<RemoteModel> models = new List<RemoteModel>();

            if (string.IsNullOrWhiteSpace(chatUrl) || !Uri.IsWellFormedUriString(chatUrl, UriKind.Absolute))
            {
                error = "The URL must be an absolute address, e.g. https://openrouter.ai/api/v1/chat/completions";

                return models;
            }

            List<string> candidates = ContextWindowProbe.Candidates(chatUrl);

            // Catalogue first, running-models last: see the note above.
            candidates.Sort(delegate (string a, string b)
            {
                bool aModels = a.EndsWith("/models", StringComparison.OrdinalIgnoreCase);
                bool bModels = b.EndsWith("/models", StringComparison.OrdinalIgnoreCase);

                return aModels == bModels ? 0 : (aModels ? -1 : 1);
            });

            List<string> tried = new List<string>();

            foreach (string url in candidates)
            {
                tried.Add(url);

                string body;

                try
                {
                    body = Fetch(url, apiKey);
                }
                catch (Exception exc)
                {
                    // Normal: plenty of providers offer no list at all, and a host that is not an
                    // OpenAI-compatible server answers 404 or something that is not JSON.
                    Logging.Info($"No model list at {url}: {exc.Message}");

                    continue;
                }

                List<string> objects = ExtractObjects(body);

                if (objects.Count == 0)
                {
                    // A 200 that is not a model list (a proxy's own error page, an HTML index).
                    Logging.Info($"No models in the response from {url}");

                    continue;
                }

                models.Clear();

                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (string obj in objects)
                {
                    RemoteModel model = ParseModel(obj);

                    if (model == null || !seen.Add(model.Id))
                        continue;

                    models.Add(model);
                }

                if (models.Count > 0)
                {
                    models.Sort(delegate (RemoteModel a, RemoteModel b) { return string.CompareOrdinal(a.Id, b.Id); });

                    source = url;

                    Logging.Info($"Listed {models.Count} model(s) from {url}");

                    return models;
                }
            }

            error = $"No model list at any of: {string.Join(", ", tried)}";

            return models;
        }

        private static string Fetch(string url, string apiKey)
        {
            using (HttpClient http = new HttpClient() { Timeout = TimeSpan.FromSeconds(TIMEOUT_SECONDS) })
            {
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    http.DefaultRequestHeaders.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
                }

                return http.GetStringAsync(url).Result;
            }
        }

        /// <summary>
        /// The per-model objects out of a models response.
        ///
        /// Walks the `"data"`/`"models"` array with a brace depth counter that ignores braces
        /// inside strings, so a nested object stays part of ITS model and a `}` inside a name does
        /// not end one early.
        /// </summary>
        internal static List<string> ExtractObjects(string body)
        {
            List<string> found = new List<string>();

            if (string.IsNullOrWhiteSpace(body))
                return found;

            Match arrayStart = Regex.Match(body, "\"(?:data|models)\"\\s*:\\s*\\[");

            if (!arrayStart.Success)
                return found;

            int index = arrayStart.Index + arrayStart.Length;   // just past the '['
            int depth = 1;                                      // inside the array
            int objectStart = -1;
            bool inString = false;
            bool escape = false;

            for (; index < body.Length; index++)
            {
                char c = body[index];

                if (inString)
                {
                    if (escape) escape = false;
                    else if (c == '\\') escape = true;
                    else if (c == '"') inString = false;

                    continue;
                }

                if (c == '"') { inString = true; continue; }

                if (c == '{')
                {
                    if (depth == 1) objectStart = index;

                    depth++;

                    continue;
                }

                if (c == '}')
                {
                    depth--;

                    if (depth == 1 && objectStart >= 0)
                    {
                        found.Add(body.Substring(objectStart, index - objectStart + 1));

                        objectStart = -1;
                    }

                    continue;
                }

                if (c == '[') { depth++; continue; }

                if (c == ']')
                {
                    depth--;

                    if (depth == 0) break;   // the array closed
                }
            }

            return found;
        }

        /// <summary>One model out of its own object, or null when the object names no model.</summary>
        internal static RemoteModel ParseModel(string obj)
        {
            if (string.IsNullOrWhiteSpace(obj))
                return null;

            string id = First(obj, "\"id\"\\s*:\\s*\"([^\"]*)\"");

            if (string.IsNullOrWhiteSpace(id))
                id = First(obj, "\"(?:model|name)\"\\s*:\\s*\"([^\"]*)\"");

            if (string.IsNullOrWhiteSpace(id))
                return null;

            RemoteModel model = new RemoteModel() { Id = id.Trim() };

            Match window = Regex.Match(obj, "\"(?:context_length|max_model_len|context_window|n_ctx)\"\\s*:\\s*(\\d+)");

            if (window.Success && long.TryParse(window.Groups[1].Value, out long tokens) && tokens > 0)
            {
                model.Contextwindow = tokens > int.MaxValue ? int.MaxValue : (int)tokens;
            }

            model.Capabilities = ParseCapabilities(obj);

            model.Pricing = ParsePricing(obj);

            return model;
        }

        private static Capabilities ParseCapabilities(string obj)
        {
            Capabilities capabilities = new Capabilities() { Declared = false };

            // Modality: OpenRouter's `input_modalities: ["text","image"]`, or its older single
            // `modality: "text+image->text"`. In the arrow form only the LEFT side is input: an
            // output-only "image" must not turn a text-only model into a vision model.
            string modalities = First(obj, "\"input_modalities\"\\s*:\\s*\\[([^\\]]*)\\]");
            string modality = First(obj, "\"modality\"\\s*:\\s*\"([^\"]*)\"");

            if (modalities != null)
            {
                capabilities.Declared = true;
                capabilities.Vision = Contains(modalities, "image");
            }
            else if (modality != null)
            {
                capabilities.Declared = true;

                int arrow = modality.IndexOf("->", StringComparison.Ordinal);
                capabilities.Vision = Contains(arrow >= 0 ? modality.Substring(0, arrow) : modality, "image");
            }

            // Output has its OWN answer bit. An output-only image model leaves the shared input
            // Declared false, and a provider silent about output leaves OutputDeclared false rather
            // than turning silence into a definite "no".
            string outputs = First(obj, "\"output_modalities\"\\s*:\\s*\\[([^\\]]*)\\]");

            if (outputs != null)
            {
                capabilities.OutputDeclared = true;
                capabilities.GeneratesImages = Contains(outputs, "image");
            }
            else if (modality != null)
            {
                int arrow = modality.IndexOf("->", StringComparison.Ordinal);

                if (arrow >= 0)
                {
                    capabilities.OutputDeclared = true;
                    capabilities.GeneratesImages = Contains(modality.Substring(arrow + 2), "image");
                }
            }

            // OpenRouter's supported_parameters is the only place a provider says which optional
            // request fields it honours. Silence here is not "no" — it is "this provider does not
            // publish it", so it must not clear Declared on its own.
            string supported = First(obj, "\"supported_parameters\"\\s*:\\s*\\[([^\\]]*)\\]");

            if (supported != null)
            {
                capabilities.Declared = true;
                capabilities.Tools = Contains(supported, "\"tools\"");
                capabilities.JsonSchema = Contains(supported, "response_format");
                capabilities.Reasoning = Contains(supported, "reasoning");
            }

            return capabilities;
        }

        private static Pricing ParsePricing(string obj)
        {
            Pricing pricing = new Pricing() { Declared = false };

            // OpenRouter quotes prices as STRINGS ("0.000000048") and per token in USD. A missing
            // block is "not published", never zero — the estate's free-before-paid rule would
            // otherwise read every silent provider as free.
            string block = First(obj, "\"pricing\"\\s*:\\s*\\{([^}]*)\\}");

            if (block == null)
                return pricing;

            pricing.PromptPerToken = Decimal(First(block, "\"prompt\"\\s*:\\s*\"?([0-9.eE+-]+)\"?"));
            pricing.CompletionPerToken = Decimal(First(block, "\"completion\"\\s*:\\s*\"?([0-9.eE+-]+)\"?"));
            pricing.Declared = true;

            return pricing;
        }

        private static bool Contains(string haystack, string needle)
        {
            return haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static double Decimal(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return 0;

            double parsed;

            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) ? parsed : 0;
        }

        /// <summary>The first capture group of a pattern, or null when it does not match.</summary>
        private static string First(string text, string pattern)
        {
            Match match = Regex.Match(text, pattern);

            return match.Success ? match.Groups[1].Value : null;
        }
    }
}
