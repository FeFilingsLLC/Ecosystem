using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Central.Ui;
using ES.Proto.Engine;
using Fe.Proto.Clients;
using Fe.Proto.Config;
using Fe.Proto.TimeKeeping;

namespace ES.Web.Central.Harness
{
    /// <summary>
    /// The web console's answer to <see cref="IEngineSettingsHost"/>: the engine's behaviour bag.
    /// </summary>
    public sealed class ServerEngineSettingsHost : IEngineSettingsHost
    {
        private readonly HarnessClients _clients;

        public ServerEngineSettingsHost(HarnessClients clients) => _clients = clients;

        private static ClientId NewClient() => new() { Id = "es-web-central" };

        private static TimeStamp Now() => new() { Unixtime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() };

        public async Task<Dictionary<string, string>> GetAsync()
        {
            // ⚠️ Built explicitly. The sub-message is not created for you in this protobuf version, so
            // `request.Config.Pairs.Add(...)` on a fresh request throws NullReferenceException — which this page
            // did once, and which a client only checking the status could not see.
            var request = new ConfigRequest
            {
                Clientid = NewClient(),
                Timestamp = Now(),
                Config = new Configuration()
            };

            foreach (EngineSetting setting in EngineSettingCatalogue.All)
                request.Config.Pairs.Add(new ConfigPair { Key = setting.Key });

            ConfigReply reply = await Task.Run(() => _clients.Engine.GetConfig(request));

            if (reply?.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", reply.Status.Messages));

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (ConfigPair pair in reply?.Config?.Pairs ?? Enumerable.Empty<ConfigPair>())
                values[pair.Key] = pair.Value;

            return values;
        }

        public async Task SaveAsync(Dictionary<string, string> values)
        {
            var request = new ConfigRequest
            {
                Clientid = NewClient(),
                Timestamp = Now(),
                Config = new Configuration()
            };

            // Only the keys this page owns. Writing the whole bag back would mean this page could erase a key it
            // never showed.
            foreach (EngineSetting setting in EngineSettingCatalogue.All)
            {
                string value = values != null && values.TryGetValue(setting.Key, out string found)
                    ? found
                    : setting.Default;

                request.Config.Pairs.Add(new ConfigPair { Key = setting.Key, Value = value ?? string.Empty });
            }

            ConfigReply reply = await Task.Run(() => _clients.Engine.SetConfig(request));

            if (reply == null)
                throw new InvalidOperationException("the engine returned nothing");

            if (reply.Status?.Success == false)
                throw new InvalidOperationException(string.Join("; ", reply.Status.Messages));
        }
    }
}
