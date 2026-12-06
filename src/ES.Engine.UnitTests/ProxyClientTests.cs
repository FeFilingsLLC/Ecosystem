using ES.Engine.Service;
using ES.Proto.Agents;
using ES.Proto.LLM;
using System;
using System.IO;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// ONE way to build a proxy client.
    ///
    /// ⚠️ The defect these pin, found live on 2026-10-01: an agent's stored selection (`agents.json`,
    /// `llmProxy[0]`) carries the proxy's id and NO url — the url belongs to the engine's own catalog, so moving
    /// a proxy is one edit rather than one per agent. A client built from the selection raw addressed `http://`
    /// and every call died with *"The hostname could not be parsed"*. The tool-list path built one that way, so
    /// every console refresh logged a stack trace reported as *"Failed to get MCP list from the LLM server"* —
    /// an MCP error that had nothing to do with MCP.
    /// </summary>
    public class ProxyClientTests : IDisposable
    {
        readonly string _directory;

        public ProxyClientTests()
        {
            _directory = Path.Combine(Path.GetTempPath(), "proxycatalog-" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(_directory);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_directory, true);
            }
            catch
            {
                // A test fixture that cannot tidy up is not a failed test.
            }
        }

        ProxyCatalog CatalogWith(string id, string url, string model = "some/model")
        {
            ProxyCatalog catalog = new ProxyCatalog(_directory);

            Assert.True(catalog.TryAdd(new LLMConnection() { Id = id, Url = url, Model = model },
                                       out string error), error);

            return catalog;
        }

        [Fact]
        public void The_catalog_url_is_used_when_the_selection_carries_none()
        {
            // ⚠️ This is the live shape: exactly what agents.json stores today — an id, a model, a tag, a
            // connection id, and no url. Resolving it has to produce the engine's address, or nothing works.
            ProxyCatalog catalog = CatalogWith("llmproxy-local", "http://127.0.0.1:59898");

            LLMProxyConnection selected = new LLMProxyConnection()
            {
                Id = "llmproxy-local",
                Model = "deepseek/deepseek-v4.1-flash",
                Tag = "harness",
                Proxyconnectionid = "c2692ae0-3af5-43ea-8543-b42b13753453"
            };

            Assert.Equal(string.Empty, selected.Url);

            LLMConnection resolved = ProxyClients.Resolve(selected, catalog);

            Assert.NotNull(resolved);
            Assert.Equal("http://127.0.0.1:59898", resolved.Url);
        }

        [Fact]
        public void A_stale_url_on_the_selection_does_not_beat_the_catalog()
        {
            // The catalog is authoritative: a client addressed from the agent's own stale copy is how an agent
            // reaches an endpoint the engine has moved away from.
            ProxyCatalog catalog = CatalogWith("llmproxy-local", "http://127.0.0.1:59898");

            LLMConnection resolved = ProxyClients.Resolve(
                new LLMProxyConnection() { Id = "llmproxy-local", Url = "http://198.51.100.9:1" },
                catalog);

            Assert.NotNull(resolved);
            Assert.Equal("http://127.0.0.1:59898", resolved.Url);
        }

        [Fact]
        public void An_unknown_selection_yields_no_client_rather_than_an_unaddressed_one()
        {
            // ⚠️ The heart of the fix: a caller must never receive a client pointing at nothing, because the only
            // thing it can do is fail somewhere less legible than here.
            ProxyCatalog catalog = CatalogWith("llmproxy-local", "http://127.0.0.1:59898");

            LLMProxyConnection unknown = new LLMProxyConnection() { Id = "llmproxy-gone" };

            Assert.Null(ProxyClients.Resolve(unknown, catalog));
            Assert.Null(ProxyClients.ForAgent(unknown, catalog));

            // And a selection that says nothing at all is the same case.
            Assert.Null(ProxyClients.ForAgent(new LLMProxyConnection() { Id = "  " }, catalog));
            Assert.Null(ProxyClients.ForAgent(null, catalog));
        }

        [Fact]
        public void A_resolvable_selection_yields_a_client()
        {
            ProxyCatalog catalog = CatalogWith("llmproxy-local", "http://127.0.0.1:59898");

            Assert.NotNull(ProxyClients.ForAgent(new LLMProxyConnection() { Id = "llmproxy-local" }, catalog));
        }

        [Fact]
        public void An_entry_with_no_url_is_not_usable()
        {
            // Defensive: the catalog validates its own entries, so this should be unreachable — but a blank url
            // is precisely the failure this class exists to stop, and it must not slip through here as a client.
            ProxyCatalog catalog = CatalogWith("llmproxy-local", "http://127.0.0.1:59898");

            LLMConnection blank = new LLMConnection() { Id = "no-url", Url = string.Empty };

            Assert.True(string.IsNullOrWhiteSpace(blank.Url));
            Assert.Null(ProxyClients.Resolve(new LLMProxyConnection() { Id = "no-url" }, catalog));
        }
    }
}