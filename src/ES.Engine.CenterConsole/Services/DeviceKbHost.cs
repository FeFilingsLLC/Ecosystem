using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using ES.Central.Ui;

namespace ES.Engine.CenterConsole.Services
{
    /// <summary>
    /// The phone's answer to <see cref="IKbHost"/>: the corpus over HTTPS, with this profile's certificate.
    ///
    /// ⚠️ The trust decision is NOT made here. <see cref="DeviceCentralHost.CreateHttpClient"/> builds the handler
    /// that presents the certificate and refuses a server which does not chain to the profile's CA, and every
    /// service the app dials goes through it. A second copy of that logic would be a second place to get trust
    /// wrong.
    ///
    /// Reads are implemented; the write paths throw <see cref="Later"/>. That is deliberate and visible: a write
    /// that silently did nothing would be worse than a page that says the phone cannot write yet.
    /// </summary>
    public sealed class DeviceKbHost : IKbHost
    {
        private readonly DeviceCentralHost _host;
        private readonly DeviceProfileStore _profiles;

        public DeviceKbHost(DeviceCentralHost host, DeviceProfileStore profiles)
        {
            _host = host;
            _profiles = profiles;
        }

        private HttpClient Open(ConsoleService service, out string error)
        {
            HttpClient client = _host.CreateHttpClient(service, out error);

            return client;
        }

        /// <summary>The KB this profile points at, or a refusal in the service's own words.</summary>
        private HttpClient OpenActive(out string error)
        {
            ConsoleService service = DeviceProfileStore.ActiveRow(_profiles.Active, ServiceKind.KnowledgeBase);

            if (service == null)
            {
                error = "no knowledge base in this profile — add one on Setup";

                return null;
            }

            return Open(service, out error);
        }

        // ---------------------------------------------------------------- reads

        public async Task<(bool Write, string Reason)> CapabilitiesAsync()
        {
            using HttpClient client = OpenActive(out string error);

            if (client == null) throw new InvalidOperationException(error);

            JsonElement root = await GetJsonAsync(client, "/api/capabilities");

            bool write = root.ValueKind == JsonValueKind.Object
                         && root.TryGetProperty("write", out JsonElement flag)
                         && flag.ValueKind == JsonValueKind.True;

            return (write, Text(root, "reason") ?? string.Empty);
        }

        public async Task<string> MapAsync() => await GetTextAsync("/map");

        public async Task<List<KbDocument>> ManifestAsync()
        {
            using HttpClient client = OpenActive(out string error);

            if (client == null) throw new InvalidOperationException(error);

            JsonElement root = await GetJsonAsync(client, "/manifest");

            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("documents", out JsonElement documents)
                || documents.ValueKind != JsonValueKind.Array)
                return new List<KbDocument>();

            return documents.EnumerateArray()
                            .Select(d => new KbDocument(Text(d, "path") ?? string.Empty,
                                                        Text(d, "title") ?? Text(d, "path"),
                                                        Long(d, "bytes")))
                            .Where(d => d.Path.Length > 0)
                            .OrderBy(d => d.Path, StringComparer.OrdinalIgnoreCase)
                            .ToList();
        }

        public async Task<KbStat> StatAsync(string path)
        {
            using HttpClient client = OpenActive(out string error);

            if (client == null) throw new InvalidOperationException(error);

            JsonElement root = await GetJsonAsync(client, $"/api/stat?path={Uri.EscapeDataString(path)}");

            return new KbStat(Flag(root, "exists"), Text(root, "sha"), Long(root, "bytes"),
                              Long(root, "mtime"), Flag(root, "writable"));
        }

        public async Task<string> ReadAsync(string path) =>
            await GetTextAsync($"/doc?path={Uri.EscapeDataString(path)}");

        public async Task<List<KbCommit>> RecentAsync(int limit = 30)
        {
            using HttpClient client = OpenActive(out string error);

            if (client == null) throw new InvalidOperationException(error);

            return Commits(await GetJsonAsync(client, $"/api/recent?limit={limit}")).ToList();
        }

        public async Task<List<KbCommit>> HistoryAsync(string path)
        {
            using HttpClient client = OpenActive(out string error);

            if (client == null) throw new InvalidOperationException(error);

            return Commits(await GetJsonAsync(client, $"/api/history?path={Uri.EscapeDataString(path)}")).ToList();
        }

        public async Task<string> RevisionAsync(string path, string revision) =>
            await GetTextAsync($"/api/revision?path={Uri.EscapeDataString(path)}&rev={Uri.EscapeDataString(revision)}");

        public async Task<List<KbHit>> SearchAsync(string query, int k = 20)
        {
            using HttpClient client = OpenActive(out string error);

            if (client == null) throw new InvalidOperationException(error);

            JsonElement root = await GetJsonAsync(client,
                $"/search?q={Uri.EscapeDataString(query ?? string.Empty)}&k={k}");

            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("results", out JsonElement results)
                || results.ValueKind != JsonValueKind.Array)
                return new List<KbHit>();

            return results.EnumerateArray()
                          .Select(r => new KbHit(Text(r, "path") ?? string.Empty, Text(r, "heading"),
                                                 Text(r, "snippet") ?? Text(r, "text")))
                          .Where(h => h.Path.Length > 0)
                          .ToList();
        }

        public async Task<KbMediaLimits> MediaAsync()
        {
            using HttpClient client = OpenActive(out string error);

            if (client == null) throw new InvalidOperationException(error);

            JsonElement root = await GetJsonAsync(client, "/api/media");

            List<KbImage> images = root.ValueKind == JsonValueKind.Object
                                   && root.TryGetProperty("images", out JsonElement list)
                                   && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray()
                      .Select(i => new KbImage(Text(i, "path") ?? string.Empty, Long(i, "bytes"),
                                               Text(i, "mime"), Text(i, "description")))
                      .Where(i => i.Path.Length > 0)
                      .ToList()
                : new List<KbImage>();

            return new KbMediaLimits(images, Long(root, "maxBytes"), (int)Long(root, "maxDimension"));
        }

        public async Task<KbMedia> ImageAsync(string path)
        {
            using HttpClient client = OpenActive(out string error);

            if (client == null) throw new InvalidOperationException(error);

            string stripped = path != null && path.StartsWith("media/", StringComparison.Ordinal)
                ? path.Substring(6)
                : path;

            // Relative to the KB's own address: the phone talks to the store directly, no proxy in the way.
            using HttpResponseMessage response = await client.GetAsync("/media/" + stripped);

            response.EnsureSuccessStatusCode();

            byte[] bytes = await response.Content.ReadAsByteArrayAsync();

            return new KbMedia(bytes,
                               response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream",
                               path);
        }

        /// <summary>
        /// The KB box serves a stored image at /media/&lt;path minus the media/ prefix&gt;, and the phone reaches it
        /// directly — it holds a certificate, so there is no proxy in the way.
        /// </summary>
        public string MediaUrl(string path)
        {
            ConsoleService service = DeviceProfileStore.ActiveRow(_profiles.Active, ServiceKind.KnowledgeBase);

            string stripped = path != null && path.StartsWith("media/", StringComparison.Ordinal)
                ? path.Substring(6)
                : path;

            return service == null
                ? stripped
                : $"https://{service.Host}:{service.Port}/media/{stripped}";
        }

        // ---------------------------------------------------------------- writes

        public Task<KbWriteResult> WriteFileAsync(string path, string content, string baseSha, string message) =>
            throw Later("writing a document");

        public Task<KbWriteResult> DeleteAsync(string path, string baseSha) => throw Later("deleting a document");

        public Task<KbWriteResult> MakeDirectoryAsync(string path) => throw Later("creating a folder");

        public Task<KbWriteResult> MoveAsync(string from, string to) => throw Later("moving a document");

        public Task<KbWriteResult> RevertAsync(string path, string revision) => throw Later("reverting");

        public Task<KbWriteResult> UploadMediaAsync(string path, byte[] bytes, string mime, string note) =>
            throw Later("uploading an image");

        public Task<KbWriteResult> DeleteMediaAsync(string path) => throw Later("deleting an image");

        public Task<KbAskSettings> GetAskSettingsAsync() => throw Later("the ask settings");

        public Task<List<KbAskConnection>> ListAskConnectionsAsync() => throw Later("the proxy's connection list");

        public Task<KbAskSettings> SaveAskSettingsAsync(string host, int port, IEnumerable<string> connections) =>
            throw Later("saving the ask settings");

        public Task<List<KbAskCandidate>> ProbeAskCandidatesAsync(
            IEnumerable<(string Host, int Port, string Label)> candidates) => throw Later("probing proxies");

        private static NotSupportedException Later(string what) =>
            new($"Not on the device yet: {what}. The page renders this instead of pretending it worked.");

        // ---------------------------------------------------------------- plumbing

        private async Task<string> GetTextAsync(string path)
        {
            using HttpClient client = OpenActive(out string error);

            if (client == null) throw new InvalidOperationException(error);

            using HttpResponseMessage response = await client.GetAsync(path);

            response.EnsureSuccessStatusCode();

            return await response.Content.ReadAsStringAsync();
        }

        private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
        {
            using HttpResponseMessage response = await client.GetAsync(path);

            response.EnsureSuccessStatusCode();

            string text = await response.Content.ReadAsStringAsync();

            using JsonDocument document = JsonDocument.Parse(text);

            return document.RootElement.Clone();
        }

        private static IEnumerable<KbCommit> Commits(JsonElement root)
        {
            JsonElement list = root;

            if (root.ValueKind == JsonValueKind.Object
                && (root.TryGetProperty("commits", out JsonElement commits) || root.TryGetProperty("history", out commits)))
                list = commits;

            if (list.ValueKind != JsonValueKind.Array)
                yield break;

            foreach (JsonElement c in list.EnumerateArray())
            {
                var files = new List<KbFileChange>();

                if (c.TryGetProperty("files", out JsonElement fs) && fs.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement f in fs.EnumerateArray())
                    {
                        // A file entry is either {status, path} or a bare path string; both appear in the store.
                        if (f.ValueKind == JsonValueKind.String)
                            files.Add(new KbFileChange(string.Empty, f.GetString() ?? string.Empty));
                        else
                            files.Add(new KbFileChange(Text(f, "status") ?? string.Empty, Text(f, "path") ?? string.Empty));
                    }
                }

                yield return new KbCommit(Text(c, "sha"), Text(c, "short"), Text(c, "author"), Text(c, "date"),
                                          Text(c, "subject"), files);
            }
        }

        private static string Text(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        private static long Long(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out long parsed)
                ? parsed
                : 0;

        private static bool Flag(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.True;
    }
}
