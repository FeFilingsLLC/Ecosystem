using ES.Proto.LLM;
using Fe.Core;
using Google.Protobuf;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using WireFormat = ES.LLM.Shared.WireFormat;

namespace ES.LLM.RpcWrapper.Service
{
    /// <summary>
    /// Outbound client for an OpenAI-compatible image endpoint. This is deliberately NOT OpenAIClient:
    /// chat builds a messages body and parses chat choices, neither of which describes /v1/images/generations.
    /// </summary>
    internal sealed class ImageClient
    {
        #region Constants
        /// <summary>
        /// How long ONE image generation may take. 270 seconds leaves room for a slow local generation
        /// that legitimately takes tens of seconds, instead of cutting it off at chat's 120 seconds and
        /// starting another expensive generation. The engine waits on this gRPC call. Its current step
        /// deadline credits waiting time back, but its absolute wall cap still applies, so attempts ×
        /// timeout + backoff remains time the caller cannot interrupt. A connection's timeout_seconds
        /// override still wins in LLMProxyImpl.
        /// </summary>
        public const int DEFAULT_QUERY_TIMEOUT_SECONDS = 270;

        /// <summary>
        /// One attempt by default: a second full image generation is expensive, and retrying an already
        /// slow server can outlast the caller's run. The retry machinery remains available to an explicit
        /// caller, and non-retryable 4xx responses are still reported as "will not be retried".
        /// </summary>
        public const int DEFAULT_ATTEMPTS = 1;

        /// <summary>Seconds before an explicitly configured second attempt; doubled thereafter.</summary>
        public const int DEFAULT_BACKOFF_SECONDS = 2;

        /// <summary>
        /// Hard ceiling for one image: 32 MiB (33,554,432 bytes). Both Content-Length and the actual
        /// stream are checked for URL fetches, so a lying or absent length cannot buffer without bound.
        /// </summary>
        public const int DEFAULT_MAX_IMAGE_BYTES = 32 * 1024 * 1024;

        const int COPY_BUFFER_BYTES = 81920;
        #endregion

        #region Members
        readonly string _queryUrl;
        readonly HttpClient _httpClient;
        readonly LlmRequestOptions _options;
        readonly int _attempts;
        readonly int _backoffSeconds;
        readonly long _maxImageBytes;
        #endregion

        #region Constructor
        public ImageClient(string queryUrl, string apiKey, LlmRequestOptions options,
                           TimeSpan queryTimeout, int attempts, int backoffSeconds)
            : this(queryUrl, apiKey, options, queryTimeout, attempts, backoffSeconds, DEFAULT_MAX_IMAGE_BYTES)
        {
        }

        /// <summary>
        /// The size ceiling is injectable so the refusal path can be tested without allocating 32 MiB.
        /// Production callers use the named 32 MiB default above.
        /// </summary>
        public ImageClient(string queryUrl, string apiKey, LlmRequestOptions options,
                           TimeSpan queryTimeout, int attempts, int backoffSeconds, long maxImageBytes)
        {
            if (maxImageBytes < 1)
                throw new ArgumentOutOfRangeException(nameof(maxImageBytes), "The image size ceiling must be positive.");

            _options = options ?? LlmRequestOptions.From(queryUrl, null);
            _queryUrl = _options.ApplyToUrl(queryUrl);
            _attempts = attempts < 1 ? 1 : attempts;
            _backoffSeconds = backoffSeconds < 0 ? 0 : backoffSeconds;
            _maxImageBytes = maxImageBytes;

            // The generation response is JSON and can contain base64 images. Its buffer allowance covers
            // two ceiling-sized images plus JSON/base64 overhead; URL fetches additionally use
            // ResponseHeadersRead and their own capped stream copy below.
            _httpClient = new HttpClient()
            {
                Timeout = queryTimeout,
                MaxResponseContentBufferSize = checked(_maxImageBytes * 2 + COPY_BUFFER_BYTES)
            };

            _options.ApplyToClient(_httpClient, apiKey);

            Logging.Info($"LLM image connection shaped as {_options.Describe()} -> {_queryUrl}");
        }
        #endregion

        #region Methods
        /// <summary>
        /// Generate images and return their actual bytes. A provider b64_json value is decoded as-is;
        /// a provider url is fetched by THIS proxy under the same connection options.
        /// </summary>
        public bool GenerateImage(string prompt, string modelName, string size, int n,
                                  out List<GeneratedImage> images, out string failure)
        {
            images = new List<GeneratedImage>();
            failure = null;

            try
            {
                JsonObject request = new JsonObject();

                if (!string.IsNullOrWhiteSpace(modelName))
                    request["model"] = modelName;

                request["prompt"] = prompt ?? string.Empty;

                if (!string.IsNullOrWhiteSpace(size))
                    request["size"] = size;

                request["n"] = n < 1 ? 1 : n;

                // ⚠️ Deliberately NO response_format. gpt-image-* models refuse that field, while
                // dall-e-3 normally needs response_format=b64_json to return bytes. Asking for nothing
                // and accepting either b64_json or url is the only shape that works across both families;
                // the proxy turns either into bytes. Do not "fix" this by adding response_format.
                string requestBody = request.ToJsonString();

                // ⚠️ A connection's URL IS the endpoint called. For images the console stores
                // …/v1/images/generations, and that URL is used verbatim apart from LlmRequestOptions'
                // explicit query parameters. There is no hidden path rewriting and no appending of
                // "/images/generations" to a chat URL or guessing a provider-specific path.
                if (!PostWithRetries(requestBody, modelName, out string body, out failure))
                {
                    Logging.Error($"LLM image call for model [{modelName}] failed after {_attempts} attempt(s): {failure}");
                    return false;
                }

                if (!TryParseImages(body, out images, out failure))
                {
                    Logging.Error($"LLM image response for model [{modelName}] was refused: {failure}");
                    return false;
                }

                return true;
            }
            catch (Exception exc)
            {
                failure = $"{exc.GetType().Name}: {exc.Message}";
                Logging.Error($"Exception while generating an image in {nameof(ImageClient)}", exc);
                images = new List<GeneratedImage>();
                return false;
            }
        }

        /// <summary>
        /// POST with the same retry shape as chat: read an error body BEFORE deciding, name attempt N
        /// of M and the failure text, and retry only 5xx, 408, 429, timeouts/dropped connections and
        /// empty bodies. Other 4xx responses say out loud that they will not be retried.
        /// </summary>
        bool PostWithRetries(string requestBody, string modelName, out string body, out string failure)
        {
            body = string.Empty;
            failure = null;

            for (int attempt = 1; attempt <= _attempts; attempt++)
            {
                try
                {
                    if (attempt > 1)
                    {
                        int backoff = _backoffSeconds * (1 << (attempt - 2));

                        Logging.Warn($"Retrying the LLM image call for model [{modelName}]: attempt {attempt} of {_attempts}, after {backoff}s");

                        Thread.Sleep(backoff * 1000);
                    }

                    using (HttpResponseMessage response = _httpClient.PostAsync(_queryUrl,
                        new StringContent(requestBody, Encoding.UTF8, "application/json")).Result)
                    {
                        int status = (int)response.StatusCode;

                        if (!response.IsSuccessStatusCode)
                        {
                            // The provider's own body usually names the actionable problem; throwing it
                            // away would reduce every rejected image request to an opaque status line.
                            string errorBody = null;

                            try
                            {
                                errorBody = response.Content.ReadAsStringAsync().Result;
                            }
                            catch (Exception readFailure)
                            {
                                Logging.Warn($"Could not read the image error body for model [{modelName}]: {readFailure.Message}");
                            }

                            failure = WireFormat.DescribeFailure(status, response.ReasonPhrase, errorBody);

                            bool worthRetrying = status >= 500 || status == 408 || status == 429;

                            if (!worthRetrying)
                            {
                                Logging.Error($"LLM image call for model [{modelName}] failed and will not be retried: {failure}");
                                return false;
                            }
                        }
                        else
                        {
                            body = response.Content.ReadAsStringAsync().Result;

                            if (!string.IsNullOrWhiteSpace(body))
                            {
                                if (attempt > 1)
                                    Logging.Info($"The LLM image call for model [{modelName}] answered on attempt {attempt} of {_attempts}");

                                return true;
                            }

                            body = string.Empty;
                            failure = "an empty response body";
                        }
                    }
                }
                catch (Exception exc)
                {
                    failure = $"{exc.GetType().Name}: {exc.Message}";
                }

                Logging.Warn($"LLM image call for model [{modelName}] attempt {attempt} of {_attempts} failed: {failure}");
            }

            return false;
        }

        bool TryParseImages(string body, out List<GeneratedImage> images, out string failure)
        {
            images = new List<GeneratedImage>();
            failure = null;

            try
            {
                using (JsonDocument document = JsonDocument.Parse(body))
                {
                    if (!document.RootElement.TryGetProperty("data", out JsonElement data)
                        || data.ValueKind != JsonValueKind.Array)
                    {
                        failure = "The image provider response did not contain a data array.";
                        return false;
                    }

                    int index = 0;

                    foreach (JsonElement item in data.EnumerateArray())
                    {
                        index++;
                        string revisedPrompt = ReadOptionalString(item, "revised_prompt");
                        byte[] bytes = null;

                        if (item.TryGetProperty("b64_json", out JsonElement encoded)
                            && encoded.ValueKind == JsonValueKind.String)
                        {
                            // Provider-supplied bytes are used as-is: no re-encoding or image processing.
                            bytes = Convert.FromBase64String(encoded.GetString());
                        }
                        else if (item.TryGetProperty("url", out JsonElement urlElement)
                            && urlElement.ValueKind == JsonValueKind.String)
                        {
                            if (!TryFetchImage(urlElement.GetString(), out bytes, out failure))
                            {
                                images = new List<GeneratedImage>();
                                return false;
                            }
                        }
                        else
                        {
                            failure = $"Image {index} in the provider response contained neither b64_json nor url.";
                            images = new List<GeneratedImage>();
                            return false;
                        }

                        if (bytes == null || bytes.Length == 0)
                        {
                            failure = $"Image {index} in the provider response contained no bytes.";
                            images = new List<GeneratedImage>();
                            return false;
                        }

                        // Apply the same hard ceiling to decoded b64_json and fetched URLs. The generation
                        // JSON has a bounded buffer; URL responses are capped by length and bytes read.
                        if (bytes.LongLength > _maxImageBytes)
                        {
                            failure = SizeRefusal(bytes.LongLength);
                            Logging.Error($"LLM image response refused: {failure}");
                            images = new List<GeneratedImage>();
                            return false;
                        }

                        images.Add(new GeneratedImage()
                        {
                            Data = ByteString.CopyFrom(bytes),
                            Revisedprompt = revisedPrompt ?? string.Empty
                        });
                    }
                }

                if (images.Count == 0)
                {
                    failure = "The image provider response contained an empty data array.";
                    return false;
                }

                return true;
            }
            catch (Exception exc) when (exc is JsonException || exc is FormatException || exc is InvalidOperationException)
            {
                failure = $"Could not parse the image provider response: {exc.Message}";
                images = new List<GeneratedImage>();
                return false;
            }
        }

        /// <summary>
        /// Fetch a provider-returned URL with the connection's own auth, extra headers and query options.
        ///
        /// ⚠️ TRUST BOUNDARY: this is NOT an SSRF filter. There is no host/IP screening and no private-range
        /// block. It is a trusted-source policy where the operator chooses the provider and its asset URLs;
        /// the minimum guard is only http/https plus the hard size ceiling. An operator must therefore use
        /// only providers and asset hosts they trust. Refusals name the refused scheme or the ceiling and
        /// actual/declared size so the operator can act, and no oversized body is ever truncated silently.
        /// </summary>
        bool TryFetchImage(string url, out byte[] bytes, out string failure)
        {
            bytes = null;
            failure = null;

            if (!Uri.TryCreate(_options.ApplyToUrl(url), UriKind.Absolute, out Uri target)
                || (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps))
            {
                string scheme = Uri.TryCreate(url, UriKind.Absolute, out Uri parsed)
                    ? parsed.Scheme
                    : "missing or invalid";

                failure = $"Refused provider image URL scheme '{scheme}': only http and https are allowed by the trusted-source policy. Configure a trusted provider that returns an http/https asset URL.";
                Logging.Error($"LLM image URL fetch refused: {failure}");
                return false;
            }

            try
            {
                // ResponseHeadersRead is essential: the default buffers the whole body before returning,
                // which would bypass the stream ceiling for a lying or absent Content-Length.
                using (HttpResponseMessage response = _httpClient.GetAsync(target, HttpCompletionOption.ResponseHeadersRead).Result)
                {
                    long? declared = response.Content.Headers.ContentLength;

                    // Error bodies are capped too: a failed asset response must not bypass the same
                    // memory bound merely because its status is not successful.
                    if (!TryReadCapped(response.Content, declared, out bytes, out failure))
                    {
                        Logging.Error($"LLM image URL fetch refused: {failure}");
                        bytes = null;
                        return false;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        string errorBody = Encoding.UTF8.GetString(bytes);
                        failure = "Provider image URL fetch failed: "
                            + WireFormat.DescribeFailure((int)response.StatusCode, response.ReasonPhrase, errorBody);
                        Logging.Error(failure);
                        bytes = null;
                        return false;
                    }
                }

                return true;
            }
            catch (Exception exc)
            {
                failure = $"Provider image URL fetch failed for {target.GetLeftPart(UriPartial.Path)}: {exc.GetType().Name}: {exc.Message}";
                Logging.Error(failure, exc);
                bytes = null;
                return false;
            }
        }

        /// <summary>
        /// Read one response body without ever retaining more than the configured ceiling. Content-Length
        /// is an early refusal only; the read loop is authoritative when the header lies or is absent.
        /// On refusal no partial buffer is returned, so an oversized body is never silently truncated.
        /// </summary>
        bool TryReadCapped(HttpContent content, long? declared, out byte[] bytes, out string failure)
        {
            bytes = null;
            failure = null;

            if (declared.HasValue && declared.Value > _maxImageBytes)
            {
                failure = SizeRefusal(declared.Value, true);
                return false;
            }

            using (Stream source = content.ReadAsStreamAsync().Result)
            using (MemoryStream destination = declared.HasValue && declared.Value <= int.MaxValue
                ? new MemoryStream((int)declared.Value)
                : new MemoryStream())
            {
                byte[] buffer = new byte[COPY_BUFFER_BYTES];
                int read;

                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (destination.Length + read > _maxImageBytes)
                    {
                        failure = SizeRefusal(destination.Length + read, false);
                        return false;
                    }

                    destination.Write(buffer, 0, read);
                }

                bytes = destination.ToArray();
                return true;
            }
        }

        string SizeRefusal(long size, bool declared = false)
        {
            string configuredCeiling = _maxImageBytes == DEFAULT_MAX_IMAGE_BYTES
                ? $"{_maxImageBytes}-byte (32 MiB)"
                : $"{_maxImageBytes}-byte (test-injected)";

            return $"Refused provider image because its {(declared ? "declared " : "streamed ")}size {size} bytes exceeds the hard {configuredCeiling} ceiling. No bytes were returned or truncated; use a trusted provider that returns a smaller image.";
        }

        static string ReadOptionalString(JsonElement item, string name)
        {
            return item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        #endregion
    }
}
