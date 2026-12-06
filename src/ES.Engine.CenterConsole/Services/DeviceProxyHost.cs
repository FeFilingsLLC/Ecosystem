using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Central.Ui;
using ES.Proto.Engine;
using ES.Proto.LLM;
using Fe.Proto.Clients;
using Fe.Proto.Config;
using Fe.Proto.TimeKeeping;
using Grpc.Net.Client;

namespace ES.Engine.CenterConsole.Services
{
    /// <summary>
    /// The phone's answer to <see cref="IProxyHost"/>: the engine's catalogue of proxy services, and the models
    /// each one offers.
    ///
    /// ⚠️ Two transports, deliberately. The CATALOGUE is the engine's (<c>GetLLMProxyList</c> over the device's
    /// engine channel), while a service's MODELS are that proxy's own connections, asked at the URL the catalogue
    /// entry names — which may be a different box. Asking the engine's own proxy and showing the answer under
    /// another URL would offer a choice the engine cannot honour.
    ///
    /// Mirrors the web console's ServerProxyHost one-for-one, including the carried config pairs: the engine
    /// REPLACES a connection on save, so every pair the form does not edit has to travel with the draft.
    /// </summary>
    public sealed class DeviceProxyHost : IProxyHost
    {
        private readonly DeviceCentralHost _central;

        public DeviceProxyHost(DeviceCentralHost central) => _central = central;

        private static ClientId NewClient() => new() { Id = "centerconsole" };

        private static TimeStamp Now() => new() { Unixtime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() };

        private esengine.esengineClient Engine()
        {
            GrpcChannel channel = _central.ChannelTo(ServiceKind.Engine, out string error);

            if (channel == null)
                throw new InvalidOperationException(error);

            return new esengine.esengineClient(channel);
        }

        public async Task<List<ProxyRow>> ListAsync()
        {
            esengine.esengineClient engine = Engine();

            LLMProxyListReply reply = await Task.Run(() => engine.GetLLMProxyList(
                new LLMProxyListRequest { Clientid = NewClient(), Timestamp = Now() }));

            Require(reply?.Status, "list the proxies");

            return reply?.Proxies?.Select(ToRow).ToList() ?? new List<ProxyRow>();
        }

        public async Task<ProxyDraft> DraftAsync(string id)
        {
            esengine.esengineClient engine = Engine();

            LLMProxyListReply reply = await Task.Run(() => engine.GetLLMProxyList(
                new LLMProxyListRequest { Clientid = NewClient(), Timestamp = Now() }));

            LLMConnection connection = reply?.Proxies?.FirstOrDefault(
                p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

            return connection == null ? null : ToDraft(connection);
        }

        public async Task<string> SaveAsync(ProxyDraft draft)
        {
            var request = new SaveLLMProxyRequest
            {
                Clientid = NewClient(),
                Timestamp = Now(),
                Proxy = ToProto(draft)
            };

            esengine.esengineClient engine = Engine();

            if (draft.IsNew)
            {
                LLMProxyReply added = await Task.Run(() => engine.AddLLMProxy(request));

                Require(added?.Status, "add the proxy");

                return added.Id;
            }

            LLMProxyReply saved = await Task.Run(() => engine.UpdateLLMProxy(request));

            Require(saved?.Status, "save the proxy");

            return saved.Id;
        }

        public async Task DeleteAsync(string id)
        {
            esengine.esengineClient engine = Engine();

            LLMProxyReply reply = await Task.Run(() => engine.DeleteLLMProxy(
                new DeleteLLMProxyRequest { Clientid = NewClient(), Id = id, Timestamp = Now() }));

            Require(reply?.Status, $"delete {id}");
        }

        public async Task<ProbeResult> TestAsync(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
                return new ProbeResult("refused", "bad", $"'{url}' is not a URL");

            DateTime started = DateTime.UtcNow;

            try
            {
                GrpcChannel channel = _central.ChannelToAddress(uri.Host, uri.Port, out string error);

                if (channel == null)
                    return new ProbeResult("unauthorised", "bad", error ?? "no channel");

                PingReply reply = await Task.Run(() => new LLMRPC.LLMRPCClient(channel)
                    .Ping(new PingRequest(), deadline: DateTime.UtcNow.AddSeconds(6)));

                int elapsed = (int)(DateTime.UtcNow - started).TotalMilliseconds;

                return reply?.Status?.Success == true
                    ? new ProbeResult("up", "ok", $"answered as an LLM proxy ({reply.Name}), {elapsed} ms")
                    : new ProbeResult("refused", "bad", "answered but refused: "
                        + string.Join(" ", reply?.Status?.Messages ?? Enumerable.Empty<string>()));
            }
            catch (Exception exc)
            {
                return new ProbeResult("down", "bad",
                    (exc.GetType().Name + ": " + exc.Message).Split('\n')[0]);
            }
        }

        public async Task<List<ProxyModelRow>> ModelsAsync(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
                throw new InvalidOperationException("the address is not a URL");

            GrpcChannel channel = _central.ChannelToAddress(uri.Host, uri.Port, out string error);

            if (channel == null)
                throw new InvalidOperationException(error ?? "no channel to that address");

            var client = new LLMRPC.LLMRPCClient(channel);

            LLMConnectionListReply ids = await Task.Run(() => client.GetLLMConnectionList(
                new LLMConnectionListRequest { Clientid = NewClient(), Timestamp = Now() }));

            var models = new List<ProxyModelRow>();

            foreach (string id in ids.Ids)
            {
                LLMConnectionReply reply = await Task.Run(() => client.GetLLMConnection(
                    new LLMConnectionRequest { Clientid = NewClient(), Connectionid = id, Timestamp = Now() }));

                if (reply.Status?.Success == true && reply.Connection != null)
                    models.Add(new ProxyModelRow(reply.Connection.Id, reply.Connection.Model));
            }

            return models;
        }

        private static void Require(Status status, string what)
        {
            if (status == null)
                throw new InvalidOperationException($"{what}: the engine returned nothing");

            if (!status.Success)
                throw new InvalidOperationException($"{what}: " + string.Join("; ", status.Messages));
        }

        private static ProxyRow ToRow(LLMConnection connection) => new(
            connection.Id,
            connection.Url,
            connection.Model,
            ReadDescription(connection),
            connection.Contextwindow,
            ToCapabilities(connection.Capabilities),
            ToPricing(connection.Pricing));

        private static ProxyDraft ToDraft(LLMConnection connection) => new()
        {
            Id = connection.Id,
            Url = connection.Url,
            Model = connection.Model,
            ApiKey = connection.Apikey,
            Description = ReadDescription(connection),
            ContextWindow = connection.Contextwindow > 0 ? connection.Contextwindow.ToString() : string.Empty,
            Capabilities = ToCapabilities(connection.Capabilities),
            Pricing = ToPricing(connection.Pricing),
            OtherConfig = connection.Config?.Pairs
                .Where(p => !string.Equals(p.Key, "description", StringComparison.OrdinalIgnoreCase))
                .Select(p => new KeyValuePair<string, string>(p.Key, p.Value))
                .ToList() ?? new List<KeyValuePair<string, string>>()
        };

        private static LLMConnection ToProto(ProxyDraft draft)
        {
            var config = new Configuration();

            // Everything the entry already carried, then the description the form edits.
            foreach (KeyValuePair<string, string> pair in draft.OtherConfig ?? new List<KeyValuePair<string, string>>())
                config.Pairs.Add(new ConfigPair { Key = pair.Key, Value = pair.Value ?? string.Empty });

            config.Pairs.Add(new ConfigPair { Key = "description", Value = draft.Description ?? string.Empty });

            return new LLMConnection
            {
                Id = draft.Id ?? string.Empty,
                Url = draft.Url ?? string.Empty,
                Model = draft.Model ?? string.Empty,
                Apikey = draft.ApiKey ?? string.Empty,
                Config = config,

                // Blank means "not told": 0 is the engine's own default, not a window of zero.
                Contextwindow = int.TryParse(draft.ContextWindow, out int window) && window > 0 ? window : 0,

                Capabilities = new Capabilities
                {
                    Declared = draft.Capabilities?.Declared ?? false,
                    Vision = draft.Capabilities?.Vision ?? false,
                    Reasoning = draft.Capabilities?.Reasoning ?? false,
                    Tools = draft.Capabilities?.Tools ?? false,
                    JsonSchema = draft.Capabilities?.JsonSchema ?? false
                },

                Pricing = new Pricing
                {
                    Declared = draft.Pricing?.Declared ?? false,
                    PromptPerToken = draft.Pricing?.PromptPerToken ?? 0,
                    CompletionPerToken = draft.Pricing?.CompletionPerToken ?? 0
                }
            };
        }

        private static string ReadDescription(LLMConnection connection) =>
            connection?.Config?.Pairs
                .FirstOrDefault(p => string.Equals(p.Key, "description", StringComparison.OrdinalIgnoreCase))?.Value
            ?? string.Empty;

        private static ProxyCapabilities ToCapabilities(Capabilities capabilities) => new()
        {
            Declared = capabilities?.Declared ?? false,
            Vision = capabilities?.Vision ?? false,
            Reasoning = capabilities?.Reasoning ?? false,
            Tools = capabilities?.Tools ?? false,
            JsonSchema = capabilities?.JsonSchema ?? false
        };

        private static ProxyPricing ToPricing(Pricing pricing) => new()
        {
            Declared = pricing?.Declared ?? false,
            PromptPerToken = pricing?.PromptPerToken ?? 0,
            CompletionPerToken = pricing?.CompletionPerToken ?? 0
        };
    }
}
