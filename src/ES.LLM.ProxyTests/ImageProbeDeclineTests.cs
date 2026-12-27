using ES.LLM.RpcWrapper.Service;
using ES.Proto.LLM;
using Fe.Core.ClassFactory;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace ES.LLM.ProxyTests
{
    /// <summary>
    /// Card #28: the context-window and model-list probes DECLINE for an image connection instead of
    /// inventing an answer.
    ///
    /// Every refusal runs against a live loopback listener that counts requests: a probe that ran and then
    /// threw its answer away would still register one, so "no HTTP call was made" is asserted, not assumed.
    /// </summary>
    public sealed class ImageProbeDeclineTests
    {
        const string REFUSAL = "Not applicable to an image connection";

        static ImageProbeDeclineTests()
        {
            // The probes log, and Logging needs a registered ILogger. Registered here rather than via
            // IClassFixture so it cannot be built twice if xUnit initialises two classes at once (which is
            // what TestLoggingFixture exists for); guarded, because the registry refuses a second
            // registration of the same interface.
            try { ClassRegistry.RegisterSingleton<Fe.Core.Interfaces.Logging.ILogger>(typeof(Fe.Linux.LinuxLogger)); }
            catch (Exception) { }
        }

        static Capabilities Declared(bool generatesImages) =>
            new Capabilities() { Declared = true, OutputDeclared = true, GeneratesImages = generatesImages };

        [Fact]
        public async Task RefreshContextWindow_DeclaredImageRefusesAndStoresNothing()
        {
            using (ImageStubEndpoint provider = ModelsEndpoint())
            {
                LLMConnection connection = Connection("probe-model", provider.Url, Declared(generatesImages: true));
                connection.Contextwindow = 4096;              // whatever was already stored stays stored

                LLMProxyImpl service = ServiceWith(connection);
                LLMConnectionReply reply = await service.RefreshContextWindow(
                    new LLMConnectionRequest() { Connectionid = connection.Id }, null);

                Assert.False(reply.Status.Success);
                string message = Assert.Single(reply.Status.Messages);
                Assert.StartsWith(REFUSAL, message);

                // Not the chat failure shape: this endpoint was never asked, so nothing "did not report".
                Assert.DoesNotContain("did not report", message);
                Assert.Equal(0, provider.Calls);
                Assert.Equal(4096, reply.Connection.Contextwindow);
                Assert.Equal(4096, connection.Contextwindow);
            }
        }

        [Fact]
        public async Task AddLLMConnection_DeclaredImageStoresNoProbedWindow()
        {
            // The console's import button lands here through this same handler, which is why this third
            // site of the same defect is gated too.
            using (ImageStubEndpoint provider = ModelsEndpoint())
            {
                LLMProxyImpl service = ServiceWith();
                AddLLMConnectionReply reply = await service.AddLLMConnection(new AddLLMConnectionRequest()
                {
                    Url = provider.Url,
                    Model = "probe-model",
                    Capabilities = Declared(generatesImages: true)
                }, null);

                Assert.True(reply.Status.Success);
                Assert.False(string.IsNullOrWhiteSpace(reply.Id));

                // Added, and with NO invented window: 0 already means "not told", which the engine handles.
                Assert.Equal(0, Cache(service)[reply.Id].Contextwindow);
                Assert.Equal(0, provider.Calls);
            }
        }

        [Fact]
        public async Task RefreshContextWindow_DeclaredTextStillAsksTheEndpoint()
        {
            using (ImageStubEndpoint provider = ModelsEndpoint())
            {
                LLMConnection connection = Connection("probe-model", provider.Url, Declared(generatesImages: false));
                LLMProxyImpl service = ServiceWith(connection);

                LLMConnectionReply reply = await service.RefreshContextWindow(
                    new LLMConnectionRequest() { Connectionid = connection.Id }, null);

                Assert.True(reply.Status.Success, string.Join("; ", reply.Status.Messages));
                Assert.Contains("32768 tokens", Assert.Single(reply.Status.Messages));
                Assert.Equal(32768, reply.Connection.Contextwindow);
                Assert.True(provider.Calls > 0, "The probe did not run for a declared text model.");
            }
        }

        [Theory]
        [InlineData(false)]   // output undetermined, and the image bit false
        [InlineData(true)]    // ⚠️ undetermined output must not become a refusal even with the bit set
        public async Task RefreshContextWindow_UndeterminedOutputIsNotARefusal(bool generatesImages)
        {
            using (ImageStubEndpoint provider = ModelsEndpoint())
            {
                // No OutputDeclared anywhere: nobody answered about output. Silence is not a refusal.
                LLMConnection connection = Connection("probe-model", provider.Url,
                    new Capabilities() { Declared = false, GeneratesImages = generatesImages });

                LLMProxyImpl service = ServiceWith(connection);
                LLMConnectionReply reply = await service.RefreshContextWindow(
                    new LLMConnectionRequest() { Connectionid = connection.Id }, null);

                Assert.True(reply.Status.Success, $"Silence refused the probe: {string.Join("; ", reply.Status.Messages)}");
                Assert.True(provider.Calls > 0, "The probe did not run for an undetermined output.");
            }
        }

        [Fact]
        public async Task ListRemoteModels_ImageEndpointDeclinesBeforeAnyCall()
        {
            // No connection record on this path (RemoteModelsRequest carries url + apikey only), so the
            // decision comes from the URL — the case it CAN catch is a raw image address.
            using (ImageStubEndpoint provider = new ImageStubEndpoint("/v1/images/generations"))
            {
                LLMProxyImpl service = ServiceWith();
                RemoteModelsReply reply = await service.ListRemoteModels(new RemoteModelsRequest()
                {
                    Url = $"http://127.0.0.1:{new Uri(provider.Url).Port}/v1/images/generations"
                }, null);

                Assert.False(reply.Status.Success);
                string message = Assert.Single(reply.Status.Messages);
                Assert.StartsWith(REFUSAL, message);
                Assert.DoesNotContain("No model list", message);
                Assert.Empty(reply.Models);
                Assert.Equal(0, provider.Calls);
            }
        }

        [Fact]
        public async Task ListRemoteModels_ChatUrlStillLists()
        {
            using (ImageStubEndpoint provider = ModelsEndpoint())
            {
                LLMProxyImpl service = ServiceWith();
                RemoteModelsReply reply = await service.ListRemoteModels(new RemoteModelsRequest()
                {
                    Url = provider.Url   // …/v1/models, what ChatEndpoint() normalises to
                }, null);

                Assert.True(reply.Status.Success);
                Assert.Single(reply.Models);
                Assert.True(provider.Calls > 0);
            }
        }

        /// <summary>A models body carrying a window, so the probe has something true to find.</summary>
        static ImageStubEndpoint ModelsEndpoint()
        {
            return new ImageStubEndpoint("/v1/models")
            {
                ResponseBody = Encoding.UTF8.GetBytes(
                    "{\"data\":[{\"id\":\"probe-model\",\"context_length\":32768}]}")
            };
        }

        static LLMConnection Connection(string model, string url, Capabilities capabilities)
        {
            return new LLMConnection()
            {
                Id = "decline-test",
                Model = model,
                Url = url,
                Apikey = "",
                Capabilities = capabilities
            };
        }

        static LLMProxyImpl ServiceWith(params LLMConnection[] connections)
        {
            // Same harness as ImageGenerationTests: the production constructor loads caches from disk, and
            // these tests exercise only the three probe sites.
            LLMProxyImpl service = (LLMProxyImpl)RuntimeHelpers.GetUninitializedObject(typeof(LLMProxyImpl));
            FieldInfo cache = typeof(LLMProxyImpl).GetField("_llmConnectionCache",
                BindingFlags.Instance | BindingFlags.NonPublic);
            IDictionary<string, LLMConnection> values = new Dictionary<string, LLMConnection>();

            foreach (LLMConnection connection in connections)
                values[connection.Id] = connection;

            cache.SetValue(service, values);
            return service;
        }

        static IDictionary<string, LLMConnection> Cache(LLMProxyImpl service)
        {
            FieldInfo cache = typeof(LLMProxyImpl).GetField("_llmConnectionCache",
                BindingFlags.Instance | BindingFlags.NonPublic);

            return (IDictionary<string, LLMConnection>)cache.GetValue(service);
        }
    }
}
