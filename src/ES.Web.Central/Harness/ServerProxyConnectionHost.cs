using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Central.Ui;
using ES.Proto.LLM;
using Fe.Proto.Clients;
using Fe.Proto.Config;
using Fe.Proto.TimeKeeping;

namespace ES.Web.Central.Harness
{
    /// <summary>
    /// The web console's answer to <see cref="IProxyConnectionHost"/>: the proxy's own connection list.
    ///
    /// ⚠️ This talks to the PROXY (ServiceKind.LlmProxy), not to the engine. The engine keeps a catalogue of proxy
    /// services; the proxy keeps the models it serves. Two lists, two boxes, the same message shape.
    /// </summary>
    public sealed class ServerProxyConnectionHost : IProxyConnectionHost
    {
        private readonly HarnessClients _clients;

        public ServerProxyConnectionHost(HarnessClients clients) => _clients = clients;

        private static ClientId NewClient() => new() { Id = "es-web-central" };

        private static TimeStamp Now() => new() { Unixtime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() };

        public async Task<List<ProxyRow>> ListAsync()
        {
            LLMConnectionListReply reply = await Task.Run(() => _clients.LlmProxy.GetLLMConnectionList(
                new LLMConnectionListRequest { Clientid = NewClient(), Timestamp = Now() }));

            Require(reply?.Status, "read the proxy's connections");

            // ⚠️ The list reply carries IDS ONLY. Each connection is a second call — a host that expected the
            // reply to carry the connections reads an empty list and reports "this proxy serves nothing".
            var rows = new List<ProxyRow>();

            foreach (string id in reply?.Ids ?? Enumerable.Empty<string>())
            {
                LLMConnectionReply one = await Task.Run(() => _clients.LlmProxy.GetLLMConnection(
                    new LLMConnectionRequest { Clientid = NewClient(), Timestamp = Now(), Connectionid = id }));

                if (one?.Connection != null)
                    rows.Add(ToRow(one.Connection));
            }

            return rows;
        }

        public async Task<ProxyDraft> DraftAsync(string id)
        {
            LLMConnectionReply reply = await Task.Run(() => _clients.LlmProxy.GetLLMConnection(
                new LLMConnectionRequest { Clientid = NewClient(), Timestamp = Now(), Connectionid = id }));

            LLMConnection connection = reply?.Connection;

            return connection == null ? null : ToDraft(connection);
        }

        public async Task<string> SaveAsync(ProxyDraft draft)
        {
            AddLLMConnectionReply reply = draft.IsNew
                ? await Task.Run(() => _clients.LlmProxy.AddLLMConnection(new AddLLMConnectionRequest
                {
                    // ⚠️ No Timestamp field on AddLLMConnectionRequest, unlike every other request here.
                    Clientid = NewClient(),
                    Url = draft.Url ?? string.Empty,
                    Apikey = draft.ApiKey ?? string.Empty,
                    Model = draft.Model ?? string.Empty,
                    Config = BuildConfig(draft),
                    Capabilities = ToCapabilities(draft.Capabilities),
                    Pricing = ToPricing(draft.Pricing),

                    // ⚠️ MUST BE SENT. Omitting it writes 0, and 0 means "not told" — so every save silently
                    // erased the model's declared window. Measured: a connection declaring 262,144 tokens came
                    // back "default ctx" after a save that changed nothing.
                    Contextwindow = Window(draft)
                }))
                : await Task.Run(() => _clients.LlmProxy.UpdateLLMConnection(new UpdateLLMConnectionRequest
                {
                    Clientid = NewClient(),
                    Timestamp = Now(),
                    Id = draft.Id ?? string.Empty,
                    Url = draft.Url ?? string.Empty,
                    Apikey = draft.ApiKey ?? string.Empty,
                    Model = draft.Model ?? string.Empty,
                    Config = BuildConfig(draft),
                    Contextwindow = Window(draft),
                    Capabilities = ToCapabilities(draft.Capabilities),
                    Pricing = ToPricing(draft.Pricing)
                }));

            Require(reply?.Status, draft.IsNew ? "add the connection" : "save the connection");

            return reply.Id;
        }

        public async Task RemoveAsync(string id)
        {
            RemoveLLMConnectionReply reply = await Task.Run(() => _clients.LlmProxy.RemoveLLMConnection(
                new RemoveLLMConnectionRequest { Clientid = NewClient(), Id = id }));

            Require(reply?.Status, $"remove {id}");
        }

        public async Task<List<RemoteModelRow>> RemoteModelsAsync(string url, string apiKey)
        {
            RemoteModelsReply reply = await Task.Run(() => _clients.LlmProxy.ListRemoteModels(
                new RemoteModelsRequest { Clientid = NewClient(), Timestamp = Now(), Url = url, Apikey = apiKey }));

            Require(reply?.Status, "list the provider's models");

            return reply?.Models?.Select(m => new RemoteModelRow(m.Id, m.Contextwindow)).ToList()
                   ?? new List<RemoteModelRow>();
        }

        public async Task<int> RefreshContextWindowAsync(string id)
        {
            LLMConnectionReply reply = await Task.Run(() => _clients.LlmProxy.RefreshContextWindow(
                new LLMConnectionRequest { Clientid = NewClient(), Timestamp = Now(), Connectionid = id }));

            Require(reply?.Status, "refresh the context window");

            return reply?.Connection?.Contextwindow ?? 0;
        }

        private static void Require(Status status, string what)
        {
            if (status == null)
                throw new InvalidOperationException($"{what}: the proxy returned nothing");

            if (!status.Success)
                throw new InvalidOperationException($"{what}: " + string.Join("; ", status.Messages));
        }

        /// <summary>Blank means "not told": 0 is the engine's own default, not a window of zero.</summary>
        private static int Window(ProxyDraft draft) =>
            int.TryParse(draft.ContextWindow, out int window) && window > 0 ? window : 0;

        /// <summary>The description lives in the same key/value bag as everything else the proxy stores.</summary>
        private static Configuration BuildConfig(ProxyDraft draft)
        {
            var config = new Configuration();

            foreach (KeyValuePair<string, string> pair in draft.OtherConfig ?? new List<KeyValuePair<string, string>>())
                config.Pairs.Add(new ConfigPair { Key = pair.Key, Value = pair.Value ?? string.Empty });

            config.Pairs.Add(new ConfigPair { Key = "description", Value = draft.Description ?? string.Empty });

            return config;
        }

        private static ProxyRow ToRow(LLMConnection connection) => new(
            connection.Id, connection.Url, connection.Model, ReadDescription(connection),
            connection.Contextwindow, ToRclCapabilities(connection.Capabilities), ToRclPricing(connection.Pricing));

        private static ProxyDraft ToDraft(LLMConnection connection) => new()
        {
            Id = connection.Id,
            Url = connection.Url,
            Model = connection.Model,
            ApiKey = connection.Apikey,
            Description = ReadDescription(connection),
            ContextWindow = connection.Contextwindow > 0 ? connection.Contextwindow.ToString() : string.Empty,
            Capabilities = ToRclCapabilities(connection.Capabilities),
            Pricing = ToRclPricing(connection.Pricing),
            OtherConfig = connection.Config?.Pairs
                .Where(p => !string.Equals(p.Key, "description", StringComparison.OrdinalIgnoreCase))
                .Select(p => new KeyValuePair<string, string>(p.Key, p.Value))
                .ToList() ?? new List<KeyValuePair<string, string>>()
        };

        private static string ReadDescription(LLMConnection connection) =>
            connection?.Config?.Pairs
                .FirstOrDefault(p => string.Equals(p.Key, "description", StringComparison.OrdinalIgnoreCase))?.Value
            ?? string.Empty;

        private static Capabilities ToCapabilities(ProxyCapabilities capabilities) => new()
        {
            Declared = capabilities?.Declared ?? false,
            Vision = capabilities?.Vision ?? false,
            Reasoning = capabilities?.Reasoning ?? false,
            Tools = capabilities?.Tools ?? false,
            JsonSchema = capabilities?.JsonSchema ?? false
        };

        private static Pricing ToPricing(ProxyPricing pricing) => new()
        {
            Declared = pricing?.Declared ?? false,
            PromptPerToken = pricing?.PromptPerToken ?? 0,
            CompletionPerToken = pricing?.CompletionPerToken ?? 0
        };

        private static ProxyCapabilities ToRclCapabilities(Capabilities capabilities) => new()
        {
            Declared = capabilities?.Declared ?? false,
            Vision = capabilities?.Vision ?? false,
            Reasoning = capabilities?.Reasoning ?? false,
            Tools = capabilities?.Tools ?? false,
            JsonSchema = capabilities?.JsonSchema ?? false
        };

        private static ProxyPricing ToRclPricing(Pricing pricing) => new()
        {
            Declared = pricing?.Declared ?? false,
            PromptPerToken = pricing?.PromptPerToken ?? 0,
            CompletionPerToken = pricing?.CompletionPerToken ?? 0
        };
    }
}
