using ES.LLM.RpcWrapper.Service;
using ES.Proto.LLM;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace ES.LLM.ProxyTests
{
    /// <summary>
    /// A real loopback HTTP listener. Each instance records requests as a provider would and returns a
    /// configurable status/body, including an optional chunked response with no Content-Length.
    /// </summary>
    sealed class ImageStubEndpoint : IDisposable
    {
        readonly HttpListener _listener = new HttpListener();
        readonly Task _loop;

        public string Url { get; }
        public string Path { get; private set; } = string.Empty;
        public Dictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string Query { get; private set; } = string.Empty;
        public string Body { get; private set; } = string.Empty;
        public int Calls { get; private set; }
        public int StatusCode { get; set; } = 200;
        public byte[] ResponseBody { get; set; } = Array.Empty<byte>();
        public string ContentType { get; set; } = "application/json";
        public bool Chunked { get; set; }
        public TimeSpan ResponseDelay { get; set; } = TimeSpan.Zero;

        public ImageStubEndpoint(string path = "/v1/images/generations")
        {
            int port;

            using (TcpListener probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }

            Url = $"http://127.0.0.1:{port}{path}";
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
                Path = context.Request.Url.AbsolutePath;
                Query = context.Request.Url.Query;

                foreach (string name in context.Request.Headers.AllKeys)
                    Headers[name] = context.Request.Headers[name];

                using (StreamReader reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                    Body = await reader.ReadToEndAsync();

                if (ResponseDelay > TimeSpan.Zero)
                    await Task.Delay(ResponseDelay);

                context.Response.StatusCode = StatusCode;
                context.Response.ContentType = ContentType;
                context.Response.SendChunked = Chunked;

                if (!Chunked)
                    context.Response.ContentLength64 = ResponseBody.Length;

                await context.Response.OutputStream.WriteAsync(ResponseBody, 0, ResponseBody.Length);
                context.Response.OutputStream.Close();
            }
        }

        public void Await(int calls = 1)
        {
            for (int i = 0; i < 200 && Calls < calls; i++)
                System.Threading.Thread.Sleep(25);
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch (Exception) { }
            try { _listener.Close(); } catch (Exception) { }

            try { _loop.Wait(1000); } catch (Exception) { }
        }
    }

    [Collection("Proxy tests")]
    public class ImageGenerationTests
    {
        static LLMConnection Connection(string url, params (string Key, string Value)[] pairs)
        {
            LLMConnection connection = new LLMConnection()
            {
                Id = "image-test",
                Url = url,
                Apikey = "SECRET-KEY",
                Model = "image-model",
                Config = new Configuration()
            };

            foreach ((string key, string value) in pairs)
                connection.Config.Pairs.Add(new ConfigPair() { Key = key, Value = value });

            return connection;
        }

        static ImageClient Client(LLMConnection connection, int attempts = 1, long? ceiling = null)
        {
            return new ImageClient(connection.Url, connection.Apikey, LlmRequestOptions.From(connection.Url, connection),
                TimeSpan.FromSeconds(20), attempts, 0, ceiling ?? ImageClient.DEFAULT_MAX_IMAGE_BYTES);
        }

        static ImageStubEndpoint JsonEndpoint(string json, int status = 200)
        {
            return new ImageStubEndpoint()
            {
                StatusCode = status,
                ResponseBody = Encoding.UTF8.GetBytes(json)
            };
        }

        [Fact]
        public void B64Response_UsesConnectionUrlVerbatimSendsImageBodyAndBearerAndReturnsBytes()
        {
            byte[] first = { 0, 1, 2, 127, 128, 255 };
            byte[] second = { 42, 43, 44 };
            string json = "{\"data\":[{\"b64_json\":\"" + Convert.ToBase64String(first)
                + "\",\"revised_prompt\":\"first revised\"},{\"b64_json\":\"" + Convert.ToBase64String(second)
                + "\",\"revised_prompt\":\"second revised\"}]}";

            using (ImageStubEndpoint stub = JsonEndpoint(json))
            {
                LLMConnection connection = Connection(stub.Url);

                Assert.True(Client(connection).GenerateImage("a fox", "image-model", "1024x1024", 2,
                    out List<GeneratedImage> images, out string failure), failure);

                stub.Await();
                Assert.Equal("/v1/images/generations", stub.Path);
                Assert.Equal("Bearer SECRET-KEY", stub.Headers["Authorization"]);

                using (JsonDocument body = JsonDocument.Parse(stub.Body))
                {
                    Assert.Equal("a fox", body.RootElement.GetProperty("prompt").GetString());
                    Assert.Equal("1024x1024", body.RootElement.GetProperty("size").GetString());
                    Assert.Equal(2, body.RootElement.GetProperty("n").GetInt32());
                    Assert.Equal("image-model", body.RootElement.GetProperty("model").GetString());
                    Assert.False(body.RootElement.TryGetProperty("response_format", out JsonElement _));
                }

                Assert.Equal(2, images.Count);
                Assert.Equal(first, images[0].Data.ToByteArray());
                Assert.Equal(second, images[1].Data.ToByteArray());
                Assert.Equal("first revised", images[0].Revisedprompt);
                Assert.Equal("second revised", images[1].Revisedprompt);
            }
        }

        [Fact]
        public void UrlResponse_ProxyFetchesBytesWithConnectionsExtraHeaderAndQuery()
        {
            byte[] expected = Encoding.ASCII.GetBytes("PNG-BYTES-FROM-SECOND-LISTENER");

            using (ImageStubEndpoint asset = new ImageStubEndpoint("/asset/image.png")
            {
                ContentType = "image/png",
                ResponseBody = expected
            })
            {
                string generation = "{\"data\":[{\"url\":\"" + asset.Url + "\",\"revised_prompt\":\"revised\"}]}";

                using (ImageStubEndpoint provider = JsonEndpoint(generation))
                {
                    LLMConnection connection = Connection(provider.Url,
                        ("header.X-Image-Tenant", "tenant-7"),
                        ("query.api-version", "2025-04-01"));

                    Assert.True(Client(connection).GenerateImage("a fox", "image-model", "1024x1024", 1,
                        out List<GeneratedImage> images, out string failure), failure);

                    provider.Await();
                    asset.Await();
                    Assert.Equal(1, provider.Calls);
                    Assert.Equal(1, asset.Calls);
                    Assert.Equal("/asset/image.png", asset.Path);
                    Assert.Equal("?api-version=2025-04-01", asset.Query);
                    Assert.Equal("tenant-7", asset.Headers["X-Image-Tenant"]);
                    Assert.Equal("Bearer SECRET-KEY", asset.Headers["Authorization"]);
                    Assert.Equal(expected, Assert.Single(images).Data.ToByteArray());
                    Assert.Equal("revised", images[0].Revisedprompt);
                }
            }
        }

        [Fact]
        public void UnconfiguredConnection_MatchesChatAbsenceRuleForUrlAndBearer()
        {
            byte[] expected = { 9, 8, 7 };
            string json = "{\"data\":[{\"b64_json\":\"" + Convert.ToBase64String(expected) + "\"}]}";

            using (ImageStubEndpoint image = JsonEndpoint(json))
            using (StubEndpoint chat = new StubEndpoint())
            {
                LLMConnection imageConnection = Connection(image.Url);
                LLMConnection chatConnection = Connection(chat.Url);

                Assert.True(Client(imageConnection).GenerateImage("p", "image-model", null, 0,
                    out List<GeneratedImage> _, out string failure), failure);

                OpenAIClient chatClient = new OpenAIClient(chat.Url, chatConnection.Apikey,
                    LlmRequestOptions.From(chat.Url, chatConnection), TimeSpan.FromSeconds(20), 1, 0);

                Assert.True(chatClient.SendLLMQuery("p", "image-model", "s", out string _));
                image.Await();
                chat.Await();

                // Same absence rule on both paths: configured URL used unchanged, no added query or api-key,
                // and exactly the same Bearer credential. Only the endpoint path/body differ by operation.
                Assert.Equal(new Uri(image.Url).AbsolutePath, image.Path);
                Assert.Equal(string.Empty, image.Query);
                Assert.Equal(string.Empty, chat.Query);
                Assert.Equal(chat.Headers["Authorization"], image.Headers["Authorization"]);
                Assert.Equal("Bearer SECRET-KEY", image.Headers["Authorization"]);
                Assert.False(image.Headers.ContainsKey("api-key"));
                Assert.False(chat.Headers.ContainsKey("api-key"));
            }
        }

        [Fact]
        public void NonHttpProviderUrl_IsRefusedWithActionableSchemeReason()
        {
            using (ImageStubEndpoint provider = JsonEndpoint("{\"data\":[{\"url\":\"file:///etc/passwd\"}]}"))
            {
                LLMConnection connection = Connection(provider.Url);

                Assert.False(Client(connection).GenerateImage("p", "image-model", null, 1,
                    out List<GeneratedImage> images, out string failure));

                Assert.Empty(images);
                Assert.Contains("scheme 'file'", failure);
                Assert.Contains("only http and https", failure);
                Assert.Contains("trusted-source policy", failure);
                Assert.Equal(1, provider.Calls);
            }
        }

        [Fact]
        public void DeclaredBodyPastCeiling_IsRefusedWithoutReturningTruncatedBytes()
        {
            using (ImageStubEndpoint asset = new ImageStubEndpoint("/large")
            {
                ContentType = "application/octet-stream",
                ResponseBody = new byte[65]
            })
            {
                using (ImageStubEndpoint provider = JsonEndpoint("{\"data\":[{\"url\":\"" + asset.Url + "\"}]}"))
                {
                    LLMConnection connection = Connection(provider.Url);

                    Assert.False(Client(connection, ceiling: 64).GenerateImage("p", "image-model", null, 1,
                        out List<GeneratedImage> images, out string failure));

                    Assert.Empty(images);
                    Assert.Contains("declared size 65 bytes", failure);
                    Assert.Contains("64-byte", failure);
                    Assert.Contains("No bytes were returned or truncated", failure);
                    Assert.Equal(1, asset.Calls);
                }
            }
        }

        [Fact]
        public void ChunkedBodyPastCeiling_IsRefusedByStreamCapEvenWithoutContentLength()
        {
            using (ImageStubEndpoint asset = new ImageStubEndpoint("/large-chunked")
            {
                ContentType = "application/octet-stream",
                ResponseBody = new byte[65],
                Chunked = true
            })
            {
                using (ImageStubEndpoint provider = JsonEndpoint("{\"data\":[{\"url\":\"" + asset.Url + "\"}]}"))
                {
                    LLMConnection connection = Connection(provider.Url);

                    Assert.False(Client(connection, ceiling: 64).GenerateImage("p", "image-model", null, 1,
                        out List<GeneratedImage> images, out string failure));

                    Assert.Empty(images);
                    Assert.Contains("streamed size 65 bytes", failure);
                    Assert.Contains("64-byte", failure);
                    Assert.Equal(1, asset.Calls);
                }
            }
        }

        [Fact]
        public void FailedAssetResponseAlso_ObeysTheStreamCeiling()
        {
            using (ImageStubEndpoint asset = new ImageStubEndpoint("/failed-large")
            {
                StatusCode = 500,
                ContentType = "text/plain",
                ResponseBody = new byte[65],
                Chunked = true
            })
            {
                using (ImageStubEndpoint provider = JsonEndpoint("{\"data\":[{\"url\":\"" + asset.Url + "\"}]}"))
                {
                    LLMConnection connection = Connection(provider.Url);

                    Assert.False(Client(connection, ceiling: 64).GenerateImage("p", "image-model", null, 1,
                        out List<GeneratedImage> images, out string failure));

                    Assert.Empty(images);
                    Assert.Contains("streamed size 65 bytes", failure);
                    Assert.Contains("64-byte", failure);
                    Assert.Equal(1, asset.Calls);
                }
            }
        }

        [Fact]
        public void NonRetryable4xx_ReturnsProviderErrorBodyAndDoesNotRetry()
        {
            const string providerError = "{\"error\":{\"message\":\"prompt was refused by safety policy\",\"code\":\"bad_prompt\"}}";

            using (ImageStubEndpoint provider = JsonEndpoint(providerError, 400))
            {
                LLMConnection connection = Connection(provider.Url);

                Assert.False(Client(connection, attempts: 3).GenerateImage("p", "image-model", null, 1,
                    out List<GeneratedImage> images, out string failure));

                provider.Await();
                Assert.Empty(images);
                Assert.Equal(1, provider.Calls);
                Assert.Contains("HTTP 400", failure);
                Assert.Contains("prompt was refused by safety policy", failure);
                Assert.Contains("bad_prompt", failure);
            }
        }

        [Fact]
        public async Task ServiceGenerateImage_MapsClientOutcomeAndUsesConnectionCache()
        {
            byte[] expected = { 4, 5, 6 };
            string json = "{\"data\":[{\"b64_json\":\"" + Convert.ToBase64String(expected) + "\"}]}";

            using (ImageStubEndpoint provider = JsonEndpoint(json))
            {
                LLMProxyImpl service = ServiceWith(Connection(provider.Url));
                GenerateImageRequest request = new GenerateImageRequest()
                {
                    Connectionid = "image-test",
                    Prompt = "a fox",
                    Size = "512x512",
                    N = 1
                };

                GenerateImageReply reply = await service.GenerateImage(request, null);

                Assert.True(reply.Status.Success, string.Join("; ", reply.Status.Messages));
                Assert.Equal(expected, Assert.Single(reply.Images).Data.ToByteArray());
                Assert.Equal("/v1/images/generations", provider.Path);
            }
        }

        [Fact]
        public async Task ServiceGenerateImage_ConnectionTimeoutOverrideWinsOverImageDefault()
        {
            // A one-second override makes a stubborn endpoint fail quickly; the image default is 270 seconds.
            // This proves precedence behaviorally rather than merely asserting the constant's value.
            using (ImageStubEndpoint provider = new ImageStubEndpoint())
            {
                provider.ResponseDelay = TimeSpan.FromSeconds(5);
                provider.ResponseBody = Encoding.UTF8.GetBytes("{\"data\":[]}");

                LLMProxyImpl service = ServiceWith(Connection(provider.Url, ("timeout_seconds", "1")));
                DateTime started = DateTime.UtcNow;
                GenerateImageReply reply = await service.GenerateImage(
                    new GenerateImageRequest() { Connectionid = "image-test", Prompt = "p", N = 1 }, null);
                TimeSpan elapsed = DateTime.UtcNow - started;

                Assert.False(reply.Status.Success);
                string status = Assert.Single(reply.Status.Messages);
                Assert.Contains("Failed to generate image", status);
                Assert.True(elapsed >= TimeSpan.FromMilliseconds(700), $"Returned before the override could fire: {elapsed}");
                Assert.True(elapsed < TimeSpan.FromSeconds(4), $"The one-second override did not win: {elapsed}");
                Assert.Equal(1, provider.Calls);
                Assert.Equal(270, ImageClient.DEFAULT_QUERY_TIMEOUT_SECONDS);
                Assert.Equal(1, ImageClient.DEFAULT_ATTEMPTS);
            }
        }

        [Fact]
        public async Task ServiceGenerateImage_UnknownConnectionUsesChatFailureShape()
        {
            LLMProxyImpl service = ServiceWith();
            GenerateImageReply reply = await service.GenerateImage(
                new GenerateImageRequest() { Connectionid = "missing" }, null);

            Assert.False(reply.Status.Success);
            Assert.Contains("Connection ID missing not found", reply.Status.Messages);
            Assert.Empty(reply.Images);
        }

        static LLMProxyImpl ServiceWith(params LLMConnection[] connections)
        {
            // The production constructor loads and may create real cache/config files. These tests exercise
            // only GenerateImage, so initialize the object without that unrelated I/O and supply its cache.
            LLMProxyImpl service = (LLMProxyImpl)RuntimeHelpers.GetUninitializedObject(typeof(LLMProxyImpl));
            FieldInfo cache = typeof(LLMProxyImpl).GetField("_llmConnectionCache",
                BindingFlags.Instance | BindingFlags.NonPublic);
            IDictionary<string, LLMConnection> values = new Dictionary<string, LLMConnection>();

            foreach (LLMConnection connection in connections)
                values[connection.Id] = connection;

            cache.SetValue(service, values);
            return service;
        }
    }
}
