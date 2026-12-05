using ES.Proto.LLM;
using Fe.Core;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;

namespace ES.LLM.RpcWrapper.Service
{
    /// <summary>
    /// How a connection authenticates.
    /// </summary>
    internal enum LlmAuthScheme
    {
        /// <summary>`Authorization: Bearer &lt;key&gt;`. What every OpenAI-compatible backend has taken so far.</summary>
        Bearer,

        /// <summary>`api-key: &lt;key&gt;`. Azure OpenAI and Azure AI Foundry, in every cloud.</summary>
        ApiKey,

        /// <summary>No credential at all. A model behind a reverse proxy that authenticates the caller itself.</summary>
        None,

        /// <summary>
        /// OAuth2 client-credentials, then `Authorization: Bearer &lt;token&gt;`. For a tenant that has
        /// disabled local keys — common in government subscriptions, and the reason this exists at all.
        /// </summary>
        Entra
    }

    /// <summary>
    /// Everything about a connection that is not its URL, key or model: how it authenticates, what else
    /// it needs on the request, and whether it wants a reasoning budget.
    ///
    /// ⚠️ Written to be ABSENT-SAFE. A connection with no relevant keys must produce byte-for-byte the
    /// request this proxy sent before this class existed — same Bearer header, same URL, same body. Every
    /// backend in the estate is configured that way, and a proxy upgrade that quietly changed their
    /// requests would break models that are working today.
    ///
    /// Configured from the connection's existing free-form pair list, so nothing in the wire format or
    /// the stored cache changes shape:
    ///
    ///   auth=api-key                 bearer (default) | api-key | none | entra
    ///   query.api-version=2024-10-21 appended to the endpoint as ?api-version=…
    ///   header.Ocp-Apim-Subscription-Key=…  any extra header, verbatim
    ///   reasoning_effort=none        none | minimal | low | medium | high — sent only when present
    ///   entra.tenant=… entra.client_id=… entra.client_secret=… entra.scope=… entra.authority=…
    /// </summary>
    internal sealed class LlmRequestOptions
    {
        #region Constants
        public const string KEY_AUTH = "auth";
        public const string KEY_REASONING_EFFORT = "reasoning_effort";
        public const string KEY_TIMEOUT_SECONDS = "timeout_seconds";
        public const string PREFIX_HEADER = "header.";
        public const string PREFIX_QUERY = "query.";
        public const string PREFIX_ENTRA = "entra.";

        /// <summary>The header Azure reads a key from. Not configurable: it is not a preference.</summary>
        public const string AZURE_KEY_HEADER = "api-key";

        /// <summary>Government clouds. The commercial ones are listed too, one code path for both.</summary>
        static readonly string[] AZURE_SUFFIXES =
        {
            ".openai.azure.us", ".openai.azure.com",
            ".cognitiveservices.azure.us", ".cognitiveservices.azure.com",
            ".services.ai.azure.us", ".services.ai.azure.com"
        };

        /// <summary>Where a government tenant issues tokens. Commercial is the fallback below.</summary>
        const string GOV_AUTHORITY = "https://login.microsoftonline.us";
        const string PUBLIC_AUTHORITY = "https://login.microsoftonline.com";
        const string GOV_SCOPE = "https://cognitiveservices.azure.us/.default";
        const string PUBLIC_SCOPE = "https://cognitiveservices.azure.com/.default";
        #endregion

        #region Members
        string _entraToken = string.Empty;
        DateTime _entraTokenExpires = DateTime.MinValue;

        static readonly HttpClient TokenClient = new HttpClient() { Timeout = TimeSpan.FromSeconds(30) };
        #endregion

        #region Properties
        public LlmAuthScheme Auth { get; private set; } = LlmAuthScheme.Bearer;

        public string ReasoningEffort { get; private set; }

        /// <summary>
        /// How long ONE attempt may take, when the connection knows better than the service default.
        ///
        /// ⚠️ A self-hosted model can be an order of magnitude slower per token than a hosted one
        /// (measured: 2 tokens/s on the estate's the inference host under load, against ~10 warm). At the service
        /// default of 120 s, any answer longer than ~240 tokens times out, is retried, and the run dies
        /// with "the LLM proxy returned no response" — which reads like a broken model rather than a
        /// short deadline. Null means "use the service's setting".
        /// </summary>
        public int? TimeoutSeconds { get; private set; }

        public Dictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> Query { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public string EntraTenant { get; private set; } = string.Empty;

        public string EntraClientId { get; private set; } = string.Empty;

        public string EntraClientSecret { get; private set; } = string.Empty;

        public string EntraScope { get; private set; } = string.Empty;

        public string EntraAuthority { get; private set; } = string.Empty;

        /// <summary>True when the endpoint is one of Azure's, in either cloud.</summary>
        public bool IsAzure { get; private set; }

        /// <summary>
        /// What this connection will do, in one line, for a log or a person reading a failure.
        /// </summary>
        public string Describe()
        {
            string description = $"{Auth}";

            if (!string.IsNullOrEmpty(ReasoningEffort))
                description += $", reasoning_effort={ReasoningEffort}";

            if (TimeoutSeconds.HasValue)
                description += $", timeout={TimeoutSeconds}s";

            if (Query.Count > 0)
                description += $", query={string.Join("&", Query.Keys)}";

            if (Headers.Count > 0)
                description += $", headers={string.Join(",", Headers.Keys)}";

            return description;
        }
        #endregion

        #region Construction
        public static LlmRequestOptions From(string url, LLMConnection connection)
        {
            LlmRequestOptions options = new LlmRequestOptions();

            options.IsAzure = IsAzureHost(url);

            // Azure takes an api-key header, and a connection pointed at an Azure host that says nothing
            // about auth is an Azure connection. Before this, that connection was sent a Bearer header it
            // ignored, and the call came back 401 — the whole reason the gov models "would not connect".
            if (options.IsAzure)
                options.Auth = LlmAuthScheme.ApiKey;

            if (connection == null || connection.Config == null || connection.Config.Pairs == null)
                return options;

            foreach (ConfigPair pair in connection.Config.Pairs)
            {
                if (pair == null || string.IsNullOrEmpty(pair.Key))
                    continue;

                string key = pair.Key.Trim();
                string value = pair.Value ?? string.Empty;

                if (key.Equals(KEY_AUTH, StringComparison.OrdinalIgnoreCase))
                {
                    options.Auth = ParseAuth(value);
                }
                else if (key.Equals(KEY_TIMEOUT_SECONDS, StringComparison.OrdinalIgnoreCase))
                {
                    int seconds;

                    if (int.TryParse(value, out seconds) && seconds > 0)
                        options.TimeoutSeconds = seconds;
                }
                else if (key.Equals(KEY_REASONING_EFFORT, StringComparison.OrdinalIgnoreCase))
                {
                    options.ReasoningEffort = value.Trim().ToLowerInvariant();
                }
                else if (key.StartsWith(PREFIX_HEADER, StringComparison.OrdinalIgnoreCase))
                {
                    options.Headers[key.Substring(PREFIX_HEADER.Length)] = value;
                }
                else if (key.StartsWith(PREFIX_QUERY, StringComparison.OrdinalIgnoreCase))
                {
                    options.Query[key.Substring(PREFIX_QUERY.Length)] = value;
                }
                else if (key.StartsWith(PREFIX_ENTRA, StringComparison.OrdinalIgnoreCase))
                {
                    switch (key.Substring(PREFIX_ENTRA.Length).ToLowerInvariant())
                    {
                        case "tenant": options.EntraTenant = value; break;
                        case "client_id": options.EntraClientId = value; break;
                        case "client_secret": options.EntraClientSecret = value; break;
                        case "scope": options.EntraScope = value; break;
                        case "authority": options.EntraAuthority = value; break;
                    }
                }
            }

            // Entra needs a tenant, a client and a secret; without them it is not a scheme, it is a typo.
            // Falling back to Bearer keeps the call alive and the failure legible.
            if (options.Auth == LlmAuthScheme.Entra
                && (options.EntraTenant.Length == 0 || options.EntraClientId.Length == 0 || options.EntraClientSecret.Length == 0))
            {
                Logging.Warn($"Connection [{connection.Id}] asks for auth=entra without tenant/client_id/client_secret; using Bearer.");
                options.Auth = LlmAuthScheme.Bearer;
            }

            if (options.Auth == LlmAuthScheme.Entra)
            {
                options.EntraAuthority = options.EntraAuthority.Length > 0
                    ? options.EntraAuthority.TrimEnd('/')
                    : (options.IsAzure && url != null && url.IndexOf(".azure.us", StringComparison.OrdinalIgnoreCase) >= 0
                        ? GOV_AUTHORITY
                        : PUBLIC_AUTHORITY);

                if (options.EntraScope.Length == 0)
                    options.EntraScope = options.EntraAuthority.IndexOf(".us", StringComparison.OrdinalIgnoreCase) >= 0
                        ? GOV_SCOPE
                        : PUBLIC_SCOPE;
            }

            return options;
        }

        static LlmAuthScheme ParseAuth(string value)
        {
            string auth = (value ?? string.Empty).Trim().ToLowerInvariant().Replace("_", "-");

            switch (auth)
            {
                case "api-key":
                case "apikey":
                case "key":
                    return LlmAuthScheme.ApiKey;
                case "none":
                case "anonymous":
                    return LlmAuthScheme.None;
                case "entra":
                case "aad":
                case "azure-ad":
                    return LlmAuthScheme.Entra;
                default:
                    return LlmAuthScheme.Bearer;
            }
        }

        /// <summary>
        /// True for the keys that shape a REQUEST. Used to merge a console edit into a connection without
        /// discarding the pairs it did not touch — a description, a note, something hand-written.
        /// </summary>
        public static bool IsTransportKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return false;

            string trimmed = key.Trim();

            return trimmed.Equals(KEY_AUTH, StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals(KEY_TIMEOUT_SECONDS, StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals(KEY_REASONING_EFFORT, StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith(PREFIX_HEADER, StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith(PREFIX_QUERY, StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith(PREFIX_ENTRA, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsAzureHost(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return false;

            string host;

            try
            {
                host = new Uri(url).Host;
            }
            catch (Exception)
            {
                return false;
            }

            foreach (string suffix in AZURE_SUFFIXES)
            {
                if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
        #endregion

        #region Request shaping
        /// <summary>
        /// The URL to POST to: the configured endpoint with the connection's query parameters appended.
        /// Returned unchanged when there are none.
        /// </summary>
        public string ApplyToUrl(string url)
        {
            if (Query.Count == 0 || string.IsNullOrEmpty(url))
                return url;

            int fragment = url.IndexOf('#');
            string tail = fragment >= 0 ? url.Substring(fragment) : string.Empty;
            string head = fragment >= 0 ? url.Substring(0, fragment) : url;

            bool hasQuery = head.IndexOf('?') >= 0;

            foreach (KeyValuePair<string, string> pair in Query)
            {
                head += (hasQuery ? "&" : "?")
                    + Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value);

                hasQuery = true;
            }

            return head + tail;
        }

        /// <summary>
        /// The credential for this call. Entra fetches (and caches) a token; the others are the key itself.
        /// Returns an empty header name when nothing should be sent.
        /// </summary>
        public void ApplyToClient(HttpClient client, string apiKey)
        {
            foreach (KeyValuePair<string, string> header in Headers)
            {
                try
                {
                    client.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
                }
                catch (Exception exc)
                {
                    Logging.Warn($"Could not add header [{header.Key}] to the model request", exc);
                }
            }

            switch (Auth)
            {
                case LlmAuthScheme.None:
                    break;

                case LlmAuthScheme.ApiKey:
                    // ⚠️ Not Authorization. Azure reads the key from `api-key`, and a Bearer header beside
                    // it is not an error there — it is simply ignored, which is why the failure looked like
                    // a bad key rather than a bad header.
                    client.DefaultRequestHeaders.Remove(AZURE_KEY_HEADER);
                    client.DefaultRequestHeaders.TryAddWithoutValidation(AZURE_KEY_HEADER, apiKey ?? string.Empty);
                    break;

                case LlmAuthScheme.Entra:
                    client.DefaultRequestHeaders.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token());
                    break;

                default:
                    client.DefaultRequestHeaders.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey ?? string.Empty);
                    break;
            }
        }

        /// <summary>
        /// A client-credentials token, refreshed shortly before it expires. Throws with the provider's own
        /// words when the tenant refuses — an OAuth failure that says only "401" is indistinguishable from
        /// a bad key.
        /// </summary>
        string Token()
        {
            if (_entraToken.Length > 0 && DateTime.UtcNow < _entraTokenExpires)
                return _entraToken;

            string endpoint = $"{EntraAuthority}/{EntraTenant}/oauth2/v2.0/token";

            Dictionary<string, string> form = new Dictionary<string, string>
            {
                { "grant_type", "client_credentials" },
                { "client_id", EntraClientId },
                { "client_secret", EntraClientSecret },
                { "scope", EntraScope }
            };

            using (HttpResponseMessage response = TokenClient
                .PostAsync(endpoint, new FormUrlEncodedContent(form)).Result)
            {
                string body = response.Content.ReadAsStringAsync().Result;

                if (!response.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException(
                        $"Entra token request to {Endpoint(endpoint)} failed: {(int)response.StatusCode} " +
                        response.ReasonPhrase + " — " + Trim(body));
                }

                using (JsonDocument document = JsonDocument.Parse(body))
                {
                    _entraToken = document.RootElement.GetProperty("access_token").GetString();

                    int seconds = document.RootElement.TryGetProperty("expires_in", out JsonElement expiry)
                        ? expiry.GetInt32()
                        : 3600;

                    // Renew a minute early: a token that expires while a long completion is in flight turns
                    // into a 401 in the middle of a run, which is far worse than an extra token request.
                    _entraTokenExpires = DateTime.UtcNow.AddSeconds(Math.Max(60, seconds - 60));
                }
            }

            return _entraToken;
        }

        static string Endpoint(string url)
        {
            Uri parsed;

            return Uri.TryCreate(url, UriKind.Absolute, out parsed) ? parsed.GetLeftPart(UriPartial.Path) : url;
        }

        static string Trim(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            return text.Length <= 400 ? text : text.Substring(0, 400) + "…";
        }
        #endregion
    }
}
