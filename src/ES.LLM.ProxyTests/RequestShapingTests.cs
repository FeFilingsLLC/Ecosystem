using ES.LLM.RpcWrapper.Service;
using ES.LLM.Shared;
using ES.Proto.Chat;
using ES.Proto.LLM;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.Logging;
using Fe.Linux;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace ES.LLM.ProxyTests
{
    /// <summary>
    /// A real HTTP listener standing in for a model endpoint, so these tests read the request the way a
    /// provider would — headers, query string and body — instead of asserting on our own objects.
    /// </summary>
    sealed class StubEndpoint : IDisposable
    {
        readonly HttpListener _listener = new HttpListener();
        readonly Task _loop;

        public string Url { get; }

        public Dictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public string Query { get; private set; } = string.Empty;

        public string Body { get; private set; } = string.Empty;

        public int Calls { get; private set; }

        public StubEndpoint()
        {
            int port;

            using (TcpListener probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }

            Url = $"http://127.0.0.1:{port}/v1/chat/completions";

            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();

            _loop = Task.Run(Loop);
        }

        async Task Loop()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;

                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception)
                {
                    return;
                }

                Calls++;
                Query = context.Request.Url.Query;

                foreach (string name in context.Request.Headers.AllKeys)
                    Headers[name] = context.Request.Headers[name];

                using (StreamReader reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                    Body = await reader.ReadToEndAsync();

                byte[] payload = Encoding.UTF8.GetBytes(
                    "{\"id\":\"stub\",\"object\":\"chat.completion\",\"choices\":[{\"index\":0,\"message\":" +
                    "{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]," +
                    "\"usage\":{\"prompt_tokens\":11,\"completion_tokens\":1,\"total_tokens\":12}}");

                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = payload.Length;
                context.Response.OutputStream.Write(payload, 0, payload.Length);
                context.Response.OutputStream.Close();
            }
        }

        /// <summary>Waits for the call to arrive; a test that asserts too early reads an empty request.</summary>
        public void Await(int calls = 1)
        {
            for (int i = 0; i < 200 && Calls < calls; i++)
                System.Threading.Thread.Sleep(25);
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch (Exception) { }
            try { _listener.Close(); } catch (Exception) { }
        }
    }

    public class RequestShapingTests
    {
        /// <summary>
        /// Fe.Core's Logging throws until a logger is registered, and the client writes one line per
        /// connection at construction — a line worth keeping rather than silencing for the sake of a test.
        /// This is the same wiring every other test context in this repo does.
        /// </summary>
        static RequestShapingTests()
        {
            ClassRegistry.RegisterSingleton<ILogger>(typeof(LinuxLogger));
        }

        static LLMConnection Connection(string url, params (string Key, string Value)[] pairs)
        {
            LLMConnection connection = new LLMConnection()
            {
                Id = "test",
                Url = url,
                Apikey = "SECRET-KEY",
                Model = "test-model",
                Config = new Configuration()
            };

            foreach ((string key, string value) in pairs)
                connection.Config.Pairs.Add(new ConfigPair() { Key = key, Value = value });

            return connection;
        }

        static ChatHistory History()
        {
            ChatHistory history = new ChatHistory() { Model = "test-model" };

            history.Messages.Add(new ChatMessage() { Role = "user", Content = "hello" });

            return history;
        }

        static OpenAIClient Client(string url, LLMConnection connection)
        {
            return new OpenAIClient(url, connection.Apikey, LlmRequestOptions.From(url, connection),
                                    TimeSpan.FromSeconds(20), 1, 0);
        }

        [Fact]
        public void LegacyConnection_SendsBearerWithNoExtraHeadersAndNoReasoningEffort()
        {
            using (StubEndpoint stub = new StubEndpoint())
            {
                LLMConnection connection = Connection(stub.Url);

                Assert.True(Client(stub.Url, connection).SendLLMQuery(History(), "test-model", out string reply,
                                                                      out int _, out int _, out List<ToolCall> _));

                stub.Await();

                Assert.Equal("ok", reply);
                Assert.Equal("Bearer SECRET-KEY", stub.Headers["Authorization"]);

                // ⚠️ The compatibility promise, asserted rather than assumed: a connection that configures
                // nothing must not gain an api-key header, a query string, or a body field.
                Assert.False(stub.Headers.ContainsKey("api-key"));
                Assert.Equal(string.Empty, stub.Query);
                Assert.DoesNotContain("reasoning_effort", stub.Body);
            }
        }

        [Fact]
        public void ConfiguredConnection_SendsApiKeyHeaderQueryParameterAndReasoningEffort()
        {
            using (StubEndpoint stub = new StubEndpoint())
            {
                LLMConnection connection = Connection(stub.Url,
                    ("auth", "api-key"),
                    ("query.api-version", "2024-10-21"),
                    ("reasoning_effort", "none"),
                    ("header.Ocp-Apim-Subscription-Key", "apim-1"));

                Assert.True(Client(stub.Url, connection).SendLLMQuery(History(), "test-model", out string reply,
                                                                      out int _, out int _, out List<ToolCall> _));

                stub.Await();

                Assert.Equal("ok", reply);
                Assert.Equal("SECRET-KEY", stub.Headers["api-key"]);
                Assert.False(stub.Headers.ContainsKey("Authorization"));
                Assert.Equal("apim-1", stub.Headers["Ocp-Apim-Subscription-Key"]);
                Assert.Equal("?api-version=2024-10-21", stub.Query);

                // The field that makes gpt-5.6+ accept a request carrying function tools.
                Assert.Contains("\"reasoning_effort\":\"none\"", stub.Body.Replace(" ", ""));
            }
        }

        [Fact]
        public void AzureHosts_DefaultToTheApiKeyHeaderWithoutBeingTold()
        {
            LLMConnection connection = Connection("https://itest.openai.azure.us/openai/deployments/gpt/chat/completions");

            LlmRequestOptions options = LlmRequestOptions.From(connection.Url, connection);

            Assert.True(options.IsAzure);
            Assert.Equal(LlmAuthScheme.ApiKey, options.Auth);
        }

        [Fact]
        public void AzureHostDetection_CoversBothCloudsAndRefusesLookalikes()
        {
            Assert.True(LlmRequestOptions.IsAzureHost("https://r.openai.azure.us/openai/deployments/d/chat/completions"));
            Assert.True(LlmRequestOptions.IsAzureHost("https://r.openai.azure.com/openai/v1/chat/completions"));
            Assert.True(LlmRequestOptions.IsAzureHost("https://r.cognitiveservices.azure.us/openai/v1/chat/completions"));
            Assert.True(LlmRequestOptions.IsAzureHost("https://r.services.ai.azure.com/models/chat/completions"));

            Assert.False(LlmRequestOptions.IsAzureHost("http://192.0.2.111:11434/v1/chat/completions"));
            Assert.False(LlmRequestOptions.IsAzureHost("https://openrouter.ai/api/v1/chat/completions"));
            Assert.False(LlmRequestOptions.IsAzureHost("https://notopenai.azure.us.evil.test/v1/chat/completions"));
        }

        [Fact]
        public void EntraWithoutCredentials_FallsBackToBearerRatherThanThrowing()
        {
            LLMConnection connection = Connection("https://api.example.test/v1/chat/completions", ("auth", "entra"));

            LlmRequestOptions options = LlmRequestOptions.From(connection.Url, connection);

            Assert.Equal(LlmAuthScheme.Bearer, options.Auth);
        }

        [Fact]
        public void ReasoningEffort_IsOnlyTouchedWhenAsked()
        {
            OpenAIChatRequest request = new OpenAIChatRequest() { Model = "m" };
            request.Messages.Add(new ChatMessage() { Role = "user", Content = "hi" });

            // Byte-for-byte what the proxy sent before reasoning_effort existed.
            Assert.Equal(request.ToString(), WireFormat.ToOpenAIBody(request));
            Assert.Equal(request.ToString(), WireFormat.ToOpenAIBody(request, null));
            Assert.Equal(request.ToString(), WireFormat.ToOpenAIBody(request, "  "));

            Assert.Contains("\"reasoning_effort\":\"high\"",
                            WireFormat.ToOpenAIBody(request, "HIGH").Replace(" ", ""));
        }

        [Fact]
        public void TransportKeys_AreTheOnlyOnesAnEditMayOverwrite()
        {
            Assert.True(LlmRequestOptions.IsTransportKey("auth"));
            Assert.True(LlmRequestOptions.IsTransportKey("reasoning_effort"));
            Assert.True(LlmRequestOptions.IsTransportKey("query.api-version"));
            Assert.True(LlmRequestOptions.IsTransportKey("header.Ocp-Apim-Subscription-Key"));
            Assert.True(LlmRequestOptions.IsTransportKey("entra.tenant"));

            // The per-connection per-attempt timeout must be an editable transport key: an empty value is how
            // the console removes an override and returns the connection to the service default.
            Assert.True(LlmRequestOptions.IsTransportKey("timeout_seconds"));

            // A description somebody hand-wrote into the cache is not a transport key, so Save cannot eat it.
            Assert.False(LlmRequestOptions.IsTransportKey("description"));
        }

        [Fact]
        public void ConnectionTimeout_IsReadWhenValidAndIgnoredWhenBlankOrInvalid()
        {
            LLMConnection withTimeout = Connection("http://127.0.0.1:1/v1/chat/completions", ("timeout_seconds", "600"));
            LLMConnection blankTimeout = Connection("http://127.0.0.1:1/v1/chat/completions", ("timeout_seconds", ""));
            LLMConnection badTimeout = Connection("http://127.0.0.1:1/v1/chat/completions", ("timeout_seconds", "soon"));

            Assert.Equal(600, LlmRequestOptions.From(withTimeout.Url, withTimeout).TimeoutSeconds);
            Assert.Null(LlmRequestOptions.From(blankTimeout.Url, blankTimeout).TimeoutSeconds);
            Assert.Null(LlmRequestOptions.From(badTimeout.Url, badTimeout).TimeoutSeconds);
        }
    }
}
