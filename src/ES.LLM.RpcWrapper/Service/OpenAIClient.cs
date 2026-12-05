using ES.Proto.Chat;
using ES.LLM.Shared;
using Fe.Core;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ES.LLM.RpcWrapper.Service
{
    internal class OpenAIClient
    {
        #region Constants
        /// <summary>
        /// How long ONE attempt at a completion may take before that attempt is abandoned.
        ///
        /// ⚠️ This used to be 600 seconds for the WHOLE call, and the failure it produced is exactly what a
        /// hung model looked like: a six-minute silence, the engine giving up at its own 600-second client
        /// limit, and a run dying with "the LLM proxy returned no response" — with nothing in either log that
        /// said which attempt or what went wrong. A shorter attempt with retries behind it turns the same
        /// hang into a slower call that still answers.
        ///
        /// ⚠️ Whatever calls this service waits for the whole thing. The engine's own call has no deadline of
        /// its own — it blocks on gRPC until the reply arrives — so `attempts × this + backoff` is how long a
        /// caller hears nothing before it is told the call failed. Keep the product in mind when raising either
        /// number: the engine's run deadline keeps ticking while it waits.
        /// </summary>
        public const int DEFAULT_QUERY_TIMEOUT_SECONDS = 120;

        /// <summary>How many times one completion is attempted before the call is declared failed.</summary>
        public const int DEFAULT_ATTEMPTS = 3;

        /// <summary>Seconds before the second attempt. Doubled for each attempt after that.</summary>
        public const int DEFAULT_BACKOFF_SECONDS = 2;
        #endregion

        #region Members
        string _queryUrl = string.Empty;
        string _apiKey = string.Empty;
        HttpClient _httpClient;
        LlmRequestOptions _options;
        int _attempts = DEFAULT_ATTEMPTS;
        int _backoffSeconds = DEFAULT_BACKOFF_SECONDS;
        #endregion

        #region Constructor
        public OpenAIClient(string queryUrl, string apiKey)
            : this(queryUrl, apiKey, TimeSpan.FromSeconds(DEFAULT_QUERY_TIMEOUT_SECONDS), DEFAULT_ATTEMPTS, DEFAULT_BACKOFF_SECONDS)
        {
        }

        public OpenAIClient(string queryUrl, string apiKey, TimeSpan queryTimeout)
            : this(queryUrl, apiKey, queryTimeout, DEFAULT_ATTEMPTS, DEFAULT_BACKOFF_SECONDS)
        {
        }

        public OpenAIClient(string queryUrl, string apiKey, TimeSpan queryTimeout, int attempts, int backoffSeconds)
            : this(queryUrl, apiKey, LlmRequestOptions.From(queryUrl, null), queryTimeout, attempts, backoffSeconds)
        {
        }

        /// <summary>
        /// The full form: how this connection authenticates, what else the request needs, and whether it
        /// wants a reasoning budget. The three simpler constructors land here with defaults that reproduce
        /// the Bearer-plus-given-URL request exactly, so a connection that configures nothing is unaffected.
        /// </summary>
        public OpenAIClient(string queryUrl, string apiKey, LlmRequestOptions options,
                            TimeSpan queryTimeout, int attempts, int backoffSeconds)
        {
            _options = options ?? LlmRequestOptions.From(queryUrl, null);
            _queryUrl = _options.ApplyToUrl(queryUrl);
            _apiKey = apiKey;
            _attempts = attempts < 1 ? 1 : attempts;
            _backoffSeconds = backoffSeconds < 0 ? 0 : backoffSeconds;

            _httpClient = new HttpClient() { Timeout = queryTimeout };

            _options.ApplyToClient(_httpClient, _apiKey);

            // One line per connection, at construction: when a model suddenly refuses calls, the scheme
            // and the URL it was actually sent are the first two things worth knowing.
            Logging.Info($"LLM connection shaped as {_options.Describe()} -> {_queryUrl}");
        }
        #endregion

        #region Methods
        /// <summary>
        /// Sends a single query with system prompt
        /// </summary>
        public bool SendLLMQuery(string prompt,
                                 string modelName,
                                 string systemPrompt,
                                 out string llmResponse)
        {
            // Empty response by default
            llmResponse = string.Empty;

            try
            {
                // Create request text
                OpenAIChatRequest chatRequest = new OpenAIChatRequest()
                {
                    Model = modelName
                };

                // Add system prompt
                chatRequest.Messages.Add(new ChatMessage() { Role = "system", Content = systemPrompt });

                // Add user prompt
                chatRequest.Messages.Add(new ChatMessage() { Role = "user", Content = prompt });

                Logging.Info($"Sending LLM query. Prompt: {prompt}, Model: {modelName}, System Prompt: {systemPrompt}");

                if (!PostWithRetries(chatRequest, modelName, out string body, out string failure))
                {
                    Logging.Error($"LLM query for model [{modelName}] failed after {_attempts} attempt(s): {failure}");

                    return false;
                }

                llmResponse = body;
                Logging.Info("LLM response -> " + body);

                OpenAIChatResponse chatResponse = OpenAIResponseNormalizer.ParseChatResponse(llmResponse);

                if (chatResponse.Choices.Count > 0)
                {
                    llmResponse = chatResponse.Choices[0].Message.Content;
                }
                else
                {
                    // The call answered; the answer just carried nothing. Not a retry: this is a reply, and the
                    // caller decides what an empty one means.
                    Logging.Warn($"LLM response did not contain any choices. Full response: {llmResponse}");
                    llmResponse = string.Empty;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Exception while sending LLM query in {nameof(OpenAIClient)}", exc);

                return false;
            }

            return true;
        }

        /// <summary>
        /// Send a chat history as a query to the LLM.
        /// </summary>
        public bool SendLLMQuery(ChatHistory fullHistory, string modelName, out string llmResponse,
                                 out int promptTokens, out int cachedTokens, out List<ToolCall> toolCalls)
        {
            llmResponse = string.Empty;
            promptTokens = 0;
            cachedTokens = 0;
            toolCalls = new List<ToolCall>();

            try
            {
                // Create request text
                OpenAIChatRequest chatRequest = new OpenAIChatRequest()
                {
                    Model = modelName
                };

                // ⚠️ Strip the reasoning channel on the way out. This contract serialises
                // reasoning_content as an ARRAY of objects, and Herdsman refuses that shape on the way
                // IN — HTTP 500, "type must be string, but is array" — which is a trap because the
                // response normaliser produces exactly that shape and the engine hands its own history
                // straight back. The model does not need its own earlier thinking replayed either:
                // only what it decided and what the tools returned. Kept in the session record, where
                // a person reads it.
                chatRequest.Messages.AddRange(WireFormat.WithoutReasoning(fullHistory.Messages));

                // The tools this run offers — the native terminator, for now. Copied verbatim onto the
                // body; it is a request concern and nothing stores it.
                chatRequest.Tools.AddRange(fullHistory.Tools);

                Logging.Info($"Sending LLM query. Model: {modelName}");

                if (!PostWithRetries(chatRequest, modelName, out string body, out string failure))
                {
                    Logging.Error($"LLM query for model [{modelName}] failed after {_attempts} attempt(s): {failure}");

                    return false;
                }

                llmResponse = body;
                Logging.Info("LLM response -> " + llmResponse);

                // ⚠️ What the model says the prompt cost, read from the whole body before the content is
                // narrowed to the message below. This is the number the engine's compaction runs on.
                promptTokens = PromptTokens(body);
                cachedTokens = CachedTokens(body);

                OpenAIChatResponse chatResponse = OpenAIResponseNormalizer.ParseChatResponse(llmResponse);

                if (chatResponse.Choices.Count > 0)
                {
                    // ⚠️ Carry the TOOL CALLS as well as the words. A turn that called a native tool has
                    // empty content, so returning the content alone is what would make the terminator
                    // invisible to the engine — the whole point of offering it.
                    ChatMessage reply = chatResponse.Choices[0].Message;

                    llmResponse = reply.Content;
                    toolCalls.AddRange(reply.ToolCalls);
                }
                else
                {
                    Logging.Warn($"LLM response did not contain any choices. Full response: {llmResponse}");
                    llmResponse = string.Empty;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Exception while sending LLM query in {nameof(OpenAIClient)}", exc);

                return false;
            }

            return true;
        }

        /// <summary>
        /// What the model said the prompt cost, in tokens, or 0 when it did not say.
        ///
        /// ⚠️ This is the only honest measure of how full the context was. The engine estimated at four
        /// characters per token, which is right for prose and wrong for everything an agent handles — tool
        /// results, code, JSON. A step the provider billed at 164,977 tokens was being estimated at about
        /// 50,000, so compaction fired far too late and every step prefilled a 165k-token context.
        /// </summary>
        internal static int PromptTokens(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return 0;

            Match match = Regex.Match(body, "\"prompt_tokens\"\\s*:\\s*(\\d+)", RegexOptions.IgnoreCase);

            return match.Success && int.TryParse(match.Groups[1].Value, out int tokens) ? tokens : 0;
        }

        /// <summary>
        /// How many of the prompt's tokens the server served from a cached prefix, or 0 when it did not say.
        ///
        /// ⚠️ This is the number that settles the argument. vLLM reports it as
        /// <c>usage.prompt_tokens_details.cached_tokens</c>; other providers use
        /// <c>usage.prompt_cache_hit_tokens</c>, so both spellings are read. A response with
        /// NEITHER is not a cache miss — it is a provider that does not report, and the engine
        /// distinguishes the two rather than printing a confident 0%.
        /// </summary>
        internal static int CachedTokens(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return 0;

            Match match = Regex.Match(body,
                                      "\"cached_tokens\"\\s*:\\s*(\\d+)", RegexOptions.IgnoreCase);

            if (!match.Success)
                match = Regex.Match(body,
                                    "\"prompt_cache_hit_tokens\"\\s*:\\s*(\\d+)", RegexOptions.IgnoreCase);

            return match.Success && int.TryParse(match.Groups[1].Value, out int tokens) ? tokens : 0;
        }

        /// <summary>
        /// POST the request, retrying the failures that are worth retrying.
        ///
        /// **Retried:** a timeout, a dropped connection, a 5xx, and an empty response body. The last one is
        /// here because an empty answer from a struggling model reaches the caller as "no response" either
        /// way, and asking again often works.
        ///
        /// **Not retried:** any other 4xx, and 408/429 are the exceptions because both mean "later", not
        /// "never". A rejected request will be rejected again, and retrying it turns one bad request into
        /// three bad requests and a slower failure.
        ///
        /// Every attempt says which number it was, so a log can be read afterwards.
        /// </summary>
        bool PostWithRetries(OpenAIChatRequest chatRequest, string modelName, out string body, out string failure)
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

                        Logging.Warn($"Retrying the LLM call for model [{modelName}]: attempt {attempt} of {_attempts}, after {backoff}s");

                        Thread.Sleep(backoff * 1000);
                    }

                    HttpResponseMessage response = _httpClient
                        .PostAsync(_queryUrl, new StringContent(WireFormat.ToOpenAIBody(chatRequest, _options.ReasoningEffort), Encoding.UTF8, "application/json"))
                        .Result;

                    int status = (int)response.StatusCode;

                    if (!response.IsSuccessStatusCode)
                    {
                        // ⚠️ Read the body BEFORE deciding. The status line alone ("HTTP 400 Bad
                        // Request") is the half that says nothing; the body is usually the backend
                        // naming the problem in a sentence. Throwing it away is why a reasoning model
                        // rejecting every request looked like a timeout for hours.
                        string errorBody = null;

                        try
                        {
                            errorBody = response.Content.ReadAsStringAsync().Result;
                        }
                        catch (Exception readFailure)
                        {
                            Logging.Warn($"Could not read the error body for model [{modelName}]: {readFailure.Message}");
                        }

                        failure = WireFormat.DescribeFailure(status, response.ReasonPhrase, errorBody);

                        bool worthRetrying = status >= 500 || status == 408 || status == 429;

                        if (!worthRetrying)
                        {
                            Logging.Error($"LLM call for model [{modelName}] failed and will not be retried: {failure}");

                            return false;
                        }
                    }
                    else
                    {
                        body = response.Content.ReadAsStringAsync().Result;

                        if (!string.IsNullOrWhiteSpace(body))
                        {
                            if (attempt > 1)
                                Logging.Info($"The LLM call for model [{modelName}] answered on attempt {attempt} of {_attempts}");

                            return true;
                        }

                        body = string.Empty;
                        failure = "an empty response body";
                    }
                }
                catch (Exception exc)
                {
                    failure = $"{exc.GetType().Name}: {exc.Message}";
                }

                Logging.Warn($"LLM call for model [{modelName}] attempt {attempt} of {_attempts} failed: {failure}");
            }

            return false;
        }
        #endregion
    }
}