using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ES.Central.Ui;

namespace ES.Web.Central.Harness
{
    // ---------------------------------------------------------------- rows, as the KB states them

    // The payload shapes live in ES.Central.Ui now, so the console and the phone render the same types. They were
    // duplicated here first, and two KbHit/KbCommit/KbStat in one compilation unit is an ambiguity error in every
    // file that names one — the same trap the plan records for FileEntry and SkillSummary.

    /// <summary>
    /// The knowledge base's HTTP surface, in the console's terms.
    ///
    /// ⚠️ /manifest and /map are NOT under /api — they are the retrieval surface the Python service
    /// published, kept byte-for-byte (see KbEndpoints). /api/manifest answers 404, which the first draft
    /// of this page reported as "the KB has no documents".
    ///
    /// Two properties of the service decide the shape here:
    ///   * /doc, /map and /api/revision answer RAW MARKDOWN, not JSON — so they are read as text;
    ///   * a write needs `X-KB-Write: 1` and `Content-Type: application/json` (a media upload needs the
    ///     header only, because bytes are not JSON), and whether writes are allowed at all is a
    ///     QUESTION the service answers — /api/capabilities — so the page can show read-only instead of
    ///     failing on the first click.
    /// </summary>
    public sealed class KbApi : IDisposable
    {
        private readonly JsonEndpoint _endpoint;

        public ConsoleService Service { get; }

        private KbApi(ConsoleService service, JsonEndpoint endpoint)
        {
            Service = service;
            _endpoint = endpoint;
        }

        public static KbApi Open(ServiceDirectory directory, out string error)
        {
            ConsoleService service = directory.Active(ServiceKind.KnowledgeBase);
            JsonEndpoint endpoint = JsonEndpoint.Open(service, TimeSpan.FromSeconds(60), out error);

            return endpoint == null ? null : new KbApi(service, endpoint);
        }

        public void Dispose() => _endpoint.Dispose();

        /// <summary>The CSRF guard, exactly as the service states it.</summary>
        private static (string, string)[] Write() => new[]
        {
            // X-KB-Write is the CSRF guard (a cross-site form cannot set it). X-KB-User is the name the
            // service writes into the commit message — the KB's UserHeader, not a header of my invention.
            ("X-KB-Write", "1"), ("X-KB-User", "ecosystem-central")
        };

        // ---------------------------------------------------------------- where ask points
        public sealed class AskSettings
        {
            public string Host { get; set; } = "";
            public int Port { get; set; }
            public List<string> Connections { get; set; } = new();
            public bool FromFile { get; set; }
            public bool Reachable { get; set; }

            /// <summary>What the proxy called itself. Empty until a proxy is new enough to say.</summary>
            public string Name { get; set; } = "";

            public string Version { get; set; } = "";
            public List<AskTier> Tiers { get; set; } = new();

            /// <summary>
            /// Every address this KB has been asked about, with what answered and when. Kept by the KB, because
            /// an address only means something to the box that dialled it.
            /// </summary>
            public List<AskCandidate> Candidates { get; set; } = new();
        }

        public sealed class AskCandidate
        {
            public string Host { get; set; } = "";
            public int Port { get; set; }
            public bool Reachable { get; set; }

            /// <summary>The proxy's own name, or the label the caller used for that address.</summary>
            public string Name { get; set; } = "";

            public string Version { get; set; } = "";
            public DateTime CheckedAt { get; set; }

            public string Endpoint => $"{Host}:{Port}";
        }

        public sealed class AskTier
        {
            public int Rank { get; set; }
            public string Id { get; set; } = "";
            public string Name { get; set; }
            public string Model { get; set; }
        }

        public sealed class AskConnection
        {
            public string Id { get; set; } = "";
            public string Name { get; set; }
            public string Model { get; set; }
        }

        private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

        public async Task<AskSettings> GetAskSettingsAsync()
        {
            JsonElement root = await _endpoint.GetAsync("/api/ask-settings");

            return root.Deserialize<AskSettings>(Json) ?? new AskSettings();
        }

        public async Task<List<AskConnection>> ListAskConnectionsAsync()
        {
            JsonElement root = await _endpoint.GetAsync("/api/ask-connections");

            // The service answers { reachable, connections: [...] } — the list is what the page needs.
            return root.TryGetProperty("connections", out JsonElement list)
                ? list.Deserialize<List<AskConnection>>(Json) ?? new List<AskConnection>()
                : new List<AskConnection>();
        }

        /// <summary>
        /// Save the ladder. The service requires X-KB-Settings — its guard for a configuration change, which
        /// is deliberately not the corpus's write header.
        /// </summary>
        public async Task<AskSettings> SaveAskSettingsAsync(string host, int port, IEnumerable<string> connections)
        {
            JsonElement root = await _endpoint.SendJsonAsync(HttpMethod.Post, "/api/ask-settings",
                new { host, port, connections = connections.ToList() },
                ("X-KB-Settings", "1"));

            return root.Deserialize<AskSettings>(Json) ?? new AskSettings();
        }

        /// <summary>
        /// Ask the knowledge base to dial these addresses itself and remember what answered.
        ///
        /// The point of routing this through the KB rather than pinging from here: the console and the KB reach
        /// the same proxy on different addresses (127.0.0.1 versus a LAN address), so what gets stored has to be
        /// the address THIS box reached, not the address this page happens to use.
        /// </summary>
        public async Task<List<AskCandidate>> ProbeAskCandidatesAsync(
            IEnumerable<(string Host, int Port, string Label)> candidates)
        {
            JsonElement root = await _endpoint.SendJsonAsync(HttpMethod.Post, "/api/ask-settings/probe",
                new
                {
                    candidates = candidates.Select(c => new { host = c.Host, port = c.Port, label = c.Label }).ToList()
                },
                ("X-KB-Settings", "1"));

            return root.TryGetProperty("candidates", out JsonElement list)
                ? list.Deserialize<List<AskCandidate>>(Json) ?? new List<AskCandidate>()
                : new List<AskCandidate>();
        }

        // ---------------------------------------------------------------- what a caller may do

        public async Task<(bool Write, string Reason)> CapabilitiesAsync()
        {
            JsonElement root = await _endpoint.GetAsync("/api/capabilities");

            bool write = root.ValueKind == JsonValueKind.Object
                         && root.TryGetProperty("write", out JsonElement flag)
                         && flag.ValueKind == JsonValueKind.True;

            return (write, Text(root, "reason") ?? string.Empty);
        }

        // ---------------------------------------------------------------- reads

        public async Task<string> MapAsync() => await _endpoint.GetTextAsync("/map");

        public async Task<List<KbDocument>> ManifestAsync()
        {
            JsonElement root = await _endpoint.GetAsync("/manifest");

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("documents", out JsonElement documents)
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
            JsonElement root = await _endpoint.GetAsync($"/api/stat?path={Uri.EscapeDataString(path)}");

            return new KbStat(Flag(root, "exists"), Text(root, "sha"), Long(root, "bytes"),
                              Long(root, "mtime"), Flag(root, "writable"));
        }

        public async Task<string> ReadAsync(string path) =>
            await _endpoint.GetTextAsync($"/doc?path={Uri.EscapeDataString(path)}");

        public async Task<List<KbCommit>> RecentAsync(int limit = 30)
        {
            JsonElement root = await _endpoint.GetAsync($"/api/recent?limit={limit}");
            return Commits(root).ToList();
        }

        public async Task<List<KbCommit>> HistoryAsync(string path)
        {
            JsonElement root = await _endpoint.GetAsync($"/api/history?path={Uri.EscapeDataString(path)}");
            return Commits(root).ToList();
        }

        public async Task<string> RevisionAsync(string path, string rev) =>
            await _endpoint.GetTextAsync($"/api/revision?path={Uri.EscapeDataString(path)}&rev={Uri.EscapeDataString(rev)}");

        public async Task<List<KbHit>> SearchAsync(string query, int k = 20)
        {
            JsonElement root = await _endpoint.GetAsync($"/search?q={Uri.EscapeDataString(query ?? string.Empty)}&k={k}");

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("results", out JsonElement results)
                || results.ValueKind != JsonValueKind.Array)
                return new List<KbHit>();

            return results.EnumerateArray()
                          .Select(r => new KbHit(Text(r, "path") ?? string.Empty, Text(r, "heading"),
                                                 Text(r, "snippet") ?? Text(r, "text")))
                          .Where(h => h.Path.Length > 0)
                          .ToList();
        }

        public async Task<(List<KbImage> Images, long MaxBytes, int MaxDimension)> MediaAsync()
        {
            JsonElement root = await _endpoint.GetAsync("/api/media");

            var images = new List<KbImage>();

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("images", out JsonElement list)
                && list.ValueKind == JsonValueKind.Array)
                images = list.EnumerateArray()
                             .Select(i => new KbImage(Text(i, "path") ?? string.Empty, Long(i, "bytes"),
                                                      Text(i, "mime"), Text(i, "description")))
                             .ToList();

            return (images, Long(root, "max_bytes"), (int)Long(root, "max_dimension"));
        }

        public async Task<(byte[] Bytes, string Mime, string Name)> ImageAsync(string path) =>
            await _endpoint.GetFileAsync($"/media/{path.TrimStart('/')}");

        // ---------------------------------------------------------------- writes

        public async Task<KbWriteResult> WriteFileAsync(string path, string content, string baseSha, string message)
        {
            JsonElement root = await _endpoint.SendJsonAsync(HttpMethod.Post, "/api/file",
                new { path, content, baseSha, message }, Write());

            return Result(root);
        }

        public async Task<KbWriteResult> DeleteAsync(string path, string baseSha)
        {
            JsonElement root = await _endpoint.SendJsonAsync(HttpMethod.Delete, "/api/file",
                new { path, baseSha }, Write());

            return Result(root);
        }

        public async Task<KbWriteResult> MakeDirectoryAsync(string path)
        {
            JsonElement root = await _endpoint.SendJsonAsync(HttpMethod.Post, "/api/mkdir", new { path }, Write());
            return Result(root);
        }

        public async Task<KbWriteResult> MoveAsync(string from, string to)
        {
            JsonElement root = await _endpoint.SendJsonAsync(HttpMethod.Post, "/api/move", new { from, to }, Write());
            return Result(root);
        }

        public async Task<KbWriteResult> RevertAsync(string path, string rev)
        {
            JsonElement root = await _endpoint.SendJsonAsync(HttpMethod.Post, "/api/revert", new { path, rev }, Write());
            return Result(root);
        }

        /// <summary>
        /// A media upload is RAW BYTES with the path in the query string — the service reads the body
        /// itself, so sending JSON here would store the JSON. Only the X-KB-Write header guards it.
        /// </summary>
        public async Task<KbWriteResult> UploadMediaAsync(string path, byte[] bytes, string mime, string note)
        {
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
                string.IsNullOrWhiteSpace(mime) ? "application/octet-stream" : mime);

            var headers = new List<(string, string)>(Write());

            if (!string.IsNullOrWhiteSpace(note))
                headers.Add(("X-KB-Note", note));

            JsonElement root = await _endpoint.SendAsync(HttpMethod.Post,
                $"/api/media?path={Uri.EscapeDataString(path)}", content, headers.ToArray());

            return Result(root);
        }

        public async Task<KbWriteResult> DeleteMediaAsync(string path)
        {
            JsonElement root = await _endpoint.SendAsync(HttpMethod.Delete,
                $"/api/media?path={Uri.EscapeDataString(path)}", null, Write());

            return Result(root);
        }

        // ---------------------------------------------------------------- mapping

        private static KbWriteResult Result(JsonElement root) =>
            new(Text(root, "action"), Text(root, "path"), Text(root, "sha"), Text(root, "commit"), Text(root, "message"));

        private static IEnumerable<KbCommit> Commits(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("commits", out JsonElement commits)
                || commits.ValueKind != JsonValueKind.Array)
                return Array.Empty<KbCommit>();

            return commits.EnumerateArray().Select(Commit).ToList();
        }

        /// <summary>/api/history omits the files; /api/recent includes them. One mapper, so a caller cannot tell.</summary>
        private static KbCommit Commit(JsonElement c)
        {
            var files = new List<KbFileChange>();

            if (c.ValueKind == JsonValueKind.Object && c.TryGetProperty("files", out JsonElement list)
                && list.ValueKind == JsonValueKind.Array)
                files = list.EnumerateArray()
                            .Select(f => new KbFileChange(Text(f, "status") ?? "?", Text(f, "path") ?? string.Empty))
                            .Where(f => f.Path.Length > 0)
                            .ToList();

            return new KbCommit(Text(c, "sha"), Text(c, "short"), Text(c, "author"), Text(c, "date"),
                                Text(c, "subject"), files);
        }

        private static bool Flag(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.True;

        private static string Text(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static long Long(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long parsed) ? parsed : 0;
    }
}
