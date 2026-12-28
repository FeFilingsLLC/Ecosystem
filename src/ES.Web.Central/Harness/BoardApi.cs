using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using ES.Central.Ui;

namespace ES.Web.Central.Harness
{
    /// <summary>
    /// The project board's REST surface, in the console's terms.
    ///
    /// Three rules of the service shape this class and are the reason it exists instead of ad-hoc
    /// HTTP in the page:
    ///   * every MUTATION needs `X-Board-Request: 1` — the CSRF guard, which a cross-site form cannot
    ///     set — and an `If-Match` version, because the board refuses a blind write;
    ///   * `X-Board-Actor` names who acted in the board's own audit log, so a change made here reads
    ///     the same as one made from the standalone UI;
    ///   * a refusal is a sentence, so the exceptions carry the service's words rather than a code.
    /// </summary>
    public sealed class BoardApi : IBoardHost
    {
        private readonly JsonEndpoint _endpoint;

        public ConsoleService Service { get; }

        private BoardApi(ConsoleService service, JsonEndpoint endpoint)
        {
            Service = service;
            _endpoint = endpoint;
        }

        public static BoardApi Open(ServiceDirectory directory, out string error)
        {
            ConsoleService service = directory.Active(ServiceKind.ProjectBoard);
            JsonEndpoint endpoint = JsonEndpoint.Open(service, TimeSpan.FromSeconds(30), out error);

            return endpoint == null ? null : new BoardApi(service, endpoint);
        }

        public void Dispose() => _endpoint.Dispose();

        /// <summary>The two headers every write carries. Actor is the console, so the board's log says so.</summary>
        private static (string, string)[] Guard(int? version)
        {
            var headers = new List<(string, string)>
            {
                ("X-Board-Request", "1"),
                ("X-Board-Actor", "ecosystem-central")
            };

            if (version.HasValue)
                headers.Add(("If-Match", version.Value.ToString()));

            return headers.ToArray();
        }

        // ---------------------------------------------------------------- boards

        public async Task<List<BoardRow>> ListBoardsAsync(bool includeArchived = false)
        {
            JsonElement root = await _endpoint.GetAsync($"/api/v1/boards?includeArchived={(includeArchived ? "true" : "false")}");
            return Items(root).Select(Board).ToList();
        }

        public async Task<BoardRow> CreateBoardAsync(string slug, string name, string description) =>
            Board(await _endpoint.SendJsonAsync(HttpMethod.Post, "/api/v1/boards",
                new { slug, name, description = description ?? string.Empty }, Guard(null)));

        public async Task UpdateBoardAsync(BoardRow board, string name, string description) =>
            await _endpoint.SendJsonAsync(HttpMethod.Patch, $"/api/v1/boards/{Uri.EscapeDataString(board.Slug)}",
                new { name, description = description ?? string.Empty }, Guard(board.Version));

        public async Task SetBoardArchivedAsync(BoardRow board, bool archived) =>
            await _endpoint.SendJsonAsync(HttpMethod.Post,
                $"/api/v1/boards/{Uri.EscapeDataString(board.Slug)}/{(archived ? "archive" : "restore")}",
                new { }, Guard(board.Version));

        // ---------------------------------------------------------------- permanent removal
        // ⚠️ DELETE, and the confirm goes in the query string because that is what the service compares.
        // No If-Match: the confirm token is what stands in for it here — asking for a version on a thing
        // that is about to cease existing only adds a way to fail late.

        public async Task DeleteBoardAsync(BoardRow board, string confirm) =>
            await _endpoint.SendJsonAsync(HttpMethod.Delete,
                $"/api/v1/boards/{Uri.EscapeDataString(board.Slug)}?confirm={Uri.EscapeDataString(confirm)}",
                new { }, Guard(null));

        public async Task DeleteColumnAsync(ColumnRow column, string confirm) =>
            await _endpoint.SendJsonAsync(HttpMethod.Delete,
                $"/api/v1/columns/{column.Id}?confirm={Uri.EscapeDataString(confirm)}", new { }, Guard(null));

        public async Task DeleteCardAsync(CardRow card, string confirm) =>
            await _endpoint.SendJsonAsync(HttpMethod.Delete,
                $"/api/v1/cards/{card.Id}?confirm={Uri.EscapeDataString(confirm)}", new { }, Guard(null));

        // ---------------------------------------------------------------- columns

        public async Task<List<ColumnRow>> ListColumnsAsync(string slug, bool includeArchived = false)
        {
            JsonElement root = await _endpoint.GetAsync(
                $"/api/v1/boards/{Uri.EscapeDataString(slug)}/columns?includeArchived={(includeArchived ? "true" : "false")}");
            return Items(root).Select(Column).ToList();
        }

        public async Task CreateColumnAsync(string slug, string name) =>
            await _endpoint.SendJsonAsync(HttpMethod.Post, $"/api/v1/boards/{Uri.EscapeDataString(slug)}/columns",
                new { name }, Guard(null));

        public async Task RenameColumnAsync(ColumnRow column, string name) =>
            await _endpoint.SendJsonAsync(HttpMethod.Patch, $"/api/v1/columns/{column.Id}", new { name },
                Guard(column.Version));

        /// <summary>
        /// Position is the service's raw ordering key, and a tie is broken by id — so a caller that
        /// sends a TARGET INDEX can land the column on the wrong side of its neighbour (two rows share
        /// the position and the sort decides). The page therefore sends a value just past the
        /// neighbour, and the service renumbers afterwards.
        /// </summary>
        public async Task MoveColumnAsync(ColumnRow column, long position) =>
            await _endpoint.SendJsonAsync(HttpMethod.Post, $"/api/v1/columns/{column.Id}/move",
                new { position = (int)position }, Guard(column.Version));

        public async Task SetColumnArchivedAsync(ColumnRow column, bool archived) =>
            await _endpoint.SendJsonAsync(HttpMethod.Post,
                $"/api/v1/columns/{column.Id}/{(archived ? "archive" : "restore")}", new { },
                Guard(column.Version));

        // ---------------------------------------------------------------- cards

        public async Task<List<CardRow>> ListCardsAsync(string slug, bool includeArchived = false,
                                                        long? columnId = null, string assignedAgentId = null,
                                                        long? categoryId = null, bool? overdue = null)
        {
            // Unset filters stay out of the query string, so existing callers retain the old request.
            var query = new List<string> { $"includeArchived={(includeArchived ? "true" : "false")}" };
            if (columnId.HasValue) query.Add($"columnId={columnId.Value}");
            if (!string.IsNullOrWhiteSpace(assignedAgentId))
                query.Add($"assignedAgentId={Uri.EscapeDataString(assignedAgentId)}");
            if (categoryId.HasValue) query.Add($"categoryId={categoryId.Value}");
            if (overdue.HasValue) query.Add($"overdue={(overdue.Value ? "true" : "false")}");

            JsonElement root = await _endpoint.GetAsync(
                $"/api/v1/boards/{Uri.EscapeDataString(slug)}/cards?{string.Join("&", query)}");
            return Items(root).Select(Card).ToList();
        }

        public async Task<Dictionary<long, List<long>>> CategoryMapAsync(string slug)
        {
            JsonElement root = await _endpoint.GetAsync($"/api/v1/boards/{Uri.EscapeDataString(slug)}/card-categories");

            var map = new Dictionary<long, List<long>>();

            if (root.ValueKind == JsonValueKind.Object)
                foreach (JsonProperty property in root.EnumerateObject())
                    if (long.TryParse(property.Name, out long cardId) && property.Value.ValueKind == JsonValueKind.Array)
                        map[cardId] = property.Value.EnumerateArray()
                                               .Where(v => v.ValueKind == JsonValueKind.Number)
                                               .Select(v => v.GetInt64()).ToList();

            return map;
        }

        public async Task<List<CategoryRow>> ListCategoriesAsync(string slug, bool includeArchived = false)
        {
            JsonElement root = await _endpoint.GetAsync(
                $"/api/v1/boards/{Uri.EscapeDataString(slug)}/categories?includeArchived={(includeArchived ? "true" : "false")}");

            return Items(root).Select(Category).ToList();
        }

        public async Task<CategoryRow> CreateCategoryAsync(string slug, string name, string colour) =>
            Category(await _endpoint.SendJsonAsync(HttpMethod.Post,
                $"/api/v1/boards/{Uri.EscapeDataString(slug)}/categories",
                new { name, colour = colour ?? string.Empty }, Guard(null)));

        public async Task UpdateCategoryAsync(CategoryRow category, string name, string colour) =>
            await _endpoint.SendJsonAsync(HttpMethod.Patch, $"/api/v1/categories/{category.Id}",
                new { name, colour = colour ?? string.Empty }, Guard(category.Version));

        public async Task SetCategoryArchivedAsync(CategoryRow category, bool archived) =>
            await _endpoint.SendJsonAsync(HttpMethod.Post,
                $"/api/v1/categories/{category.Id}/{(archived ? "archive" : "restore")}", new { },
                Guard(category.Version));

        public async Task<CardRow> CreateCardAsync(string slug, long columnId, string title, string description,
                                                  string dueDate, string engineId, string agentId, string tier,
                                                  IEnumerable<long> categoryIds) =>
            Card(await _endpoint.SendJsonAsync(HttpMethod.Post, $"/api/v1/boards/{Uri.EscapeDataString(slug)}/cards",
                new
                {
                    columnId, title, description = description ?? string.Empty, dueDate = dueDate ?? string.Empty,
                    engineId = engineId ?? string.Empty,
                    assignedAgentId = agentId ?? string.Empty,
                    tier = string.IsNullOrWhiteSpace(tier) ? null : tier,
                    categoryIds = categoryIds?.ToArray() ?? Array.Empty<long>()
                },
                Guard(null)));

        public async Task UpdateCardAsync(CardRow card, string title, string description, string dueDate,
                                          string engineId, string agentId, string tier,
                                          IEnumerable<long> categoryIds) =>
            await _endpoint.SendJsonAsync(HttpMethod.Patch, $"/api/v1/cards/{card.Id}",
                new
                {
                    title, description = description ?? string.Empty, dueDate = dueDate ?? string.Empty,
                    engineId = engineId ?? string.Empty,
                    assignedAgentId = agentId ?? string.Empty,
                    // ⚠️ Sent even when blank: the board treats an ABSENT tier as "leave it alone" and a
                    // present blank as "clear it", and this form is the one that shows the whole card.
                    tier = tier ?? string.Empty,
                    categoryIds = categoryIds?.ToArray() ?? Array.Empty<long>()
                },
                Guard(card.Version));

        /// <summary>Position null means the end of the target column — the point of a "move right" button.</summary>
        public async Task MoveCardAsync(CardRow card, long columnId, long? position) =>
            await _endpoint.SendJsonAsync(HttpMethod.Post, $"/api/v1/cards/{card.Id}/move",
                new { columnId, position = position.HasValue ? (int?)position.Value : null }, Guard(card.Version));

        public async Task SetCardArchivedAsync(CardRow card, bool archived) =>
            await _endpoint.SendJsonAsync(HttpMethod.Post, $"/api/v1/cards/{card.Id}/{(archived ? "archive" : "restore")}",
                new { }, Guard(card.Version));

        // ---------------------------------------------------------------- one card, in full

        public async Task<CardView> GetCardAsync(long id)
        {
            JsonElement root = await _endpoint.GetAsync($"/api/v1/cards/{id}");

            JsonElement card = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("card", out JsonElement inner)
                ? inner : root;

            var categories = new List<long>();

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("categoryIds", out JsonElement ids)
                && ids.ValueKind == JsonValueKind.Array)
                categories = ids.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Number).Select(v => v.GetInt64()).ToList();

            List<LinkRow> links = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("links", out JsonElement l)
                ? Items(l).Select(Link).ToList() : new List<LinkRow>();

            List<AttachmentRow> attachments = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("attachments", out JsonElement a)
                ? Items(a).Select(Attachment).ToList() : new List<AttachmentRow>();

            List<EventRow> events = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("events", out JsonElement e)
                ? Items(e).Select(Event).ToList() : new List<EventRow>();

            return new CardView(Card(card), categories, links, attachments, events);
        }

        public async Task AddNoteAsync(long cardId, string text) =>
            await _endpoint.SendJsonAsync(HttpMethod.Post, $"/api/v1/cards/{cardId}/notes", new { text },
                Guard(null));

        public async Task AddLinkAsync(long cardId, string kind, string target) =>
            await _endpoint.SendJsonAsync(HttpMethod.Post, $"/api/v1/cards/{cardId}/links", new { kind, target },
                Guard(null));

        public async Task ArchiveLinkAsync(long linkId) =>
            await _endpoint.SendJsonAsync(HttpMethod.Post, $"/api/v1/links/{linkId}/archive", new { }, Guard(null));

        // ---------------------------------------------------------------- attachments

        /// <summary>
        /// The bytes go up as multipart because that is the shape the route binds (IFormFile); the
        /// board's guard allows multipart precisely because an upload cannot be JSON.
        /// </summary>
        public async Task UploadAttachmentAsync(long cardId, string filename, byte[] bytes, string mime)
        {
            var content = new MultipartFormDataContent();
            var file = new ByteArrayContent(bytes);

            file.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(mime) ? "application/octet-stream" : mime);
            content.Add(file, "file", filename);

            await _endpoint.SendAsync(HttpMethod.Post, $"/api/v1/cards/{cardId}/attachments", content, Guard(null));
        }

        public async Task ArchiveAttachmentAsync(long attachmentId) =>
            await _endpoint.SendJsonAsync(HttpMethod.Post, $"/api/v1/attachments/{attachmentId}/archive", new { },
                Guard(null));

        public async Task<(byte[] Bytes, string Mime, string Name)> DownloadAttachmentAsync(long attachmentId) =>
            await _endpoint.GetFileAsync($"/api/v1/attachments/{attachmentId}");

        // ---------------------------------------------------------------- engines, roster, launch, burn

        /// <summary>The engines this board may call — the default (the one it was started with) plus any added.</summary>
        public async Task<List<BoardEngineRow>> ListEnginesAsync()
        {
            JsonElement root = await _endpoint.GetAsync("/api/v1/engines");

            return Items(root).Select(e => new BoardEngineRow(
                       Text(e, "id") ?? "default",
                       Text(e, "label") ?? Text(e, "id") ?? "this engine",
                       Text(e, "endpoint") ?? string.Empty,
                       Flag(e, "isDefault"),
                       Flag(e, "enabled"))).ToList();
        }

        public async Task<List<AgentFactRow>> ListAgentFactsAsync(string engineId = null)
        {
            string path = "/api/v1/agents?detail=1"
                          + (string.IsNullOrWhiteSpace(engineId) ? string.Empty
                             : "&engine=" + Uri.EscapeDataString(engineId));

            JsonElement root = await _endpoint.GetAsync(path);

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("detail", out JsonElement detail)
                || detail.ValueKind != JsonValueKind.Array)
                return new List<AgentFactRow>();

            return detail.EnumerateArray()
                         .Select(e => new AgentFactRow(
                             Text(e, "id") ?? "?", Text(e, "name") ?? string.Empty, Text(e, "description") ?? string.Empty,
                             Text(e, "model") ?? string.Empty, Text(e, "proxy") ?? string.Empty,
                             (int)Long(e, "tools"), (int)Long(e, "skills"), (int)Long(e, "liveCards")))
                         .ToList();
        }

        // ---------------------------------------------------------------- tiers

        public async Task<Dictionary<string, List<TierEntryRow>>> GetTiersAsync()
        {
            JsonElement root = await _endpoint.GetAsync("/api/v1/tiers");

            Dictionary<string, List<TierEntryRow>> map =
                new Dictionary<string, List<TierEntryRow>>(StringComparer.OrdinalIgnoreCase);

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("tiers", out JsonElement tiers)
                && tiers.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty tier in tiers.EnumerateObject())
                {
                    List<TierEntryRow> entries = new List<TierEntryRow>();

                    if (tier.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in tier.Value.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.Object)
                                entries.Add(new TierEntryRow(Text(item, "engine") ?? "default", Text(item, "agent") ?? ""));
                            else if (item.ValueKind == JsonValueKind.String)
                                entries.Add(new TierEntryRow("default", item.GetString()));
                        }
                    }

                    map[tier.Name] = entries;
                }
            }

            return map;
        }

        public async Task<Dictionary<string, List<TierEntryRow>>> SaveTiersAsync(Dictionary<string, List<TierEntryRow>> tiers)
        {
            var sending = tiers.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.Select(e => new { engine = e.Engine, agent = e.Agent }).ToArray(),
                StringComparer.OrdinalIgnoreCase);

            await _endpoint.SendJsonAsync(HttpMethod.Put, "/api/v1/tiers", new { tiers = sending }, Guard(null));

            return await GetTiersAsync();
        }

        // ---------------------------------------------------------------- the engine directory
        // ⚠️ `id` is what a card stores; it is fixed at creation. The address may move under it, which is why
        // editing sends host/port and never the id.

        public async Task<BoardEngineRow> AddEngineAsync(string id, string label, string host, int port) =>
            Engine(await _endpoint.SendJsonAsync(HttpMethod.Post, "/api/v1/engines",
                new { id, label, host, port, enabled = true }, Guard(null)));

        public async Task<BoardEngineRow> EditEngineAsync(string id, string label, string host, int port, bool enabled) =>
            Engine(await _endpoint.SendJsonAsync(HttpMethod.Put, $"/api/v1/engines/{Uri.EscapeDataString(id)}",
                new { label, host, port, enabled }, Guard(null)));

        public async Task RemoveEngineAsync(string id) =>
            await _endpoint.SendJsonAsync(HttpMethod.Delete, $"/api/v1/engines/{Uri.EscapeDataString(id)}",
                new { }, Guard(null));

        public async Task<(bool Ok, List<string> Agents, string Error)> ProbeEngineAsync(string id)
        {
            JsonElement root = await _endpoint.SendJsonAsync(HttpMethod.Post,
                $"/api/v1/engines/{Uri.EscapeDataString(id)}/probe", new { }, Guard(null));

            var agents = new List<string>();

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("agents", out JsonElement list)
                && list.ValueKind == JsonValueKind.Array)
                agents = list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String)
                            .Select(v => v.GetString()).ToList();

            bool ok = root.ValueKind == JsonValueKind.Object && Flag(root, "ok");
            string error = root.ValueKind == JsonValueKind.Object ? Text(root, "error") : null;

            return (ok, agents, error);
        }

        static BoardEngineRow Engine(JsonElement e) => new BoardEngineRow(
            Text(e, "id") ?? "default",
            Text(e, "label") ?? Text(e, "id") ?? "this engine",
            Text(e, "endpoint") ?? string.Empty,
            Flag(e, "isDefault"),
            Flag(e, "enabled"));

        /// <summary>
        /// The agents a board may assign on one engine: that engine's LIVE roster, minus anything the board's
        /// allow-list excludes. `available` is not decoration — "the engine could not be asked" and "no agents"
        /// look alike in a bare list, and only the first means an assignment must wait.
        ///
        /// ⚠️ Both halves are asked for the SAME engine id. A picker that mixed one engine's roster with another
        /// engine's list would offer an assignment the board refuses.
        /// </summary>
        public async Task<(bool Available, List<string> Agents, bool Restricted)> ListAssignableAsync(
            string slug, string engineId = null)
        {
            string engine = string.IsNullOrWhiteSpace(engineId) ? "default" : engineId.Trim().ToLowerInvariant();

            JsonElement root = await _endpoint.GetAsync(
                "/api/v1/agents?engine=" + Uri.EscapeDataString(engine));

            var agents = new List<string>();

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("agents", out JsonElement list)
                && list.ValueKind == JsonValueKind.Array)
                agents = list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String)
                            .Select(v => v.GetString()).ToList();

            bool available = root.ValueKind == JsonValueKind.Object
                             && root.TryGetProperty("available", out JsonElement flag)
                             && flag.ValueKind == JsonValueKind.True;

            var allowed = new List<string>();

            if (!string.IsNullOrWhiteSpace(slug))
            {
                JsonElement rows = await _endpoint.GetAsync(
                    $"/api/v1/boards/{Uri.EscapeDataString(slug)}/agents");

                foreach (JsonElement row in Items(rows))
                {
                    if (!string.Equals(Text(row, "engine"), engine, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (row.TryGetProperty("agents", out JsonElement ids) && ids.ValueKind == JsonValueKind.Array)
                        allowed = ids.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String)
                                     .Select(v => v.GetString()).ToList();
                }
            }

            return (available,
                    allowed.Count == 0 ? agents : agents.Where(a => allowed.Contains(a)).ToList(),
                    allowed.Count > 0);
        }

        /// <summary>`available` is not decoration: "the engine could not be asked" and "no agents" look alike.</summary>
        public async Task<(bool Available, List<string> Agents)> ListAgentsAsync()
        {
            JsonElement root = await _endpoint.GetAsync("/api/v1/agents");

            var agents = new List<string>();

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("agents", out JsonElement list)
                && list.ValueKind == JsonValueKind.Array)
                agents = list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String)
                            .Select(v => v.GetString()).ToList();

            bool available = root.ValueKind == JsonValueKind.Object
                             && root.TryGetProperty("available", out JsonElement flag)
                             && flag.ValueKind == JsonValueKind.True;

            return (available, agents);
        }

        public async Task<(string ThreadId, string Agent, string Mode)> LaunchAsync(long cardId, string mode, string agentId)
        {
            JsonElement root = await _endpoint.SendJsonAsync(HttpMethod.Post, $"/api/v1/cards/{cardId}/launch",
                new { mode, agentId = agentId ?? string.Empty }, Guard(null));

            return (Text(root, "threadId"), Text(root, "agent"), Text(root, "mode"));
        }

        public async Task<(long Id, string State)> StartBurnAsync(string slug, string orchestratorAgentId, string engineId,
                                                                  IEnumerable<long> pendingColumns,
                                                                  IEnumerable<long> doneColumns,
                                                                  long? blockedColumn)
        {
            JsonElement root = await _endpoint.SendJsonAsync(HttpMethod.Post,
                $"/api/v1/boards/{Uri.EscapeDataString(slug)}/burn",
                new
                {
                    orchestratorAgentId,
                    engineId = string.IsNullOrWhiteSpace(engineId) ? "default" : engineId,
                    pendingColumnIds = pendingColumns?.ToArray() ?? Array.Empty<long>(),
                    doneColumnIds = doneColumns?.ToArray() ?? Array.Empty<long>(),
                    blockedColumnId = blockedColumn
                },
                Guard(null));

            return (Long(root, "burnId"), Text(root, "state"));
        }

        /// <summary>A burn that has finished is still reported — "last burn completed, 7 done" is the answer asked for.</summary>
        public async Task<(bool Active, BurnRow Burn, long Pending)> GetBurnAsync(string slug)
        {
            JsonElement root = await _endpoint.GetAsync($"/api/v1/boards/{Uri.EscapeDataString(slug)}/burn");

            bool active = root.ValueKind == JsonValueKind.Object
                          && root.TryGetProperty("active", out JsonElement flag)
                          && flag.ValueKind == JsonValueKind.True;

            long pending = Long(root, "pending");

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("burn", out JsonElement burn)
                || burn.ValueKind != JsonValueKind.Object)
                return (false, null, 0);

            // ⚠️ `progress` is a SIBLING of `burn` in the reply, not a child of it. Reading it from the
            // burn row silently produced 0 done / 0 parked for a burn that had completed one card.
            JsonElement progress = root.TryGetProperty("progress", out JsonElement top) ? top : default;

            if (progress.ValueKind != JsonValueKind.Object && burn.TryGetProperty("progress", out JsonElement nested))
                progress = nested;

            int started = (int)Long(progress, "started");
            int completed = (int)Long(progress, "completed");
            int failed = (int)Long(progress, "failed");

            long? current = burn.TryGetProperty("currentCardId", out JsonElement cur) && cur.ValueKind == JsonValueKind.Number
                ? cur.GetInt64() : null;

            var row = new BurnRow(Long(burn, "id"), Text(burn, "state") ?? "?", Text(burn, "orchestratorAgentId"),
                                  current, started, completed, failed, Text(burn, "lastReason"));

            return (active, row, pending);
        }

        public async Task StopBurnAsync(long burnId) =>
            await _endpoint.SendJsonAsync(HttpMethod.Post, $"/api/v1/burns/{burnId}/stop", new { }, Guard(null));

        // ---------------------------------------------------------------- mapping

        private static BoardRow Board(JsonElement e) =>
            new(Long(e, "id"), Text(e, "slug") ?? string.Empty, Text(e, "name") ?? "(unnamed)",
                Text(e, "description"), (int)Long(e, "version"), Text(e, "archivedAt") != null);

        private static ColumnRow Column(JsonElement e) =>
            new(Long(e, "id"), Long(e, "boardId"), Text(e, "name") ?? "(unnamed)", Long(e, "position"),
                (int)Long(e, "version"), Text(e, "archivedAt") != null);

        private static CategoryRow Category(JsonElement e) =>
            new(Long(e, "id"), Text(e, "name") ?? "(unnamed)", Text(e, "colour") ?? string.Empty,
                (int)Long(e, "version"), Text(e, "archivedAt") != null);

        private static CardRow Card(JsonElement e) =>
            new(Long(e, "id"), Long(e, "boardId"), Long(e, "columnId"), Text(e, "title") ?? "(untitled)",
                Text(e, "description"), Text(e, "dueDate"), Text(e, "engineId"), Text(e, "assignedAgentId"),
                Long(e, "position"), (int)Long(e, "version"), Text(e, "archivedAt") != null, Text(e, "tier"));

        private static LinkRow Link(JsonElement e) =>
            new(Long(e, "id"), Text(e, "kind") ?? "link", Text(e, "target"), Text(e, "createdAt"));

        private static EventRow Event(JsonElement e) =>
            new(Long(e, "id"), Text(e, "at"), Text(e, "actor") ?? "?", Text(e, "action") ?? "?",
                Text(e, "before"), Text(e, "after"));

        private static AttachmentRow Attachment(JsonElement e) =>
            new(Long(e, "id"), Long(e, "cardId"), Text(e, "filename") ?? "(file)", Text(e, "mime"),
                Long(e, "size"), Text(e, "uploadedBy"), Text(e, "uploadedAt"), Text(e, "archivedAt") != null);

        internal static IEnumerable<JsonElement> Items(JsonElement root)
        {
            if (root.ValueKind == JsonValueKind.Array) return root.EnumerateArray().ToList();

            if (root.ValueKind == JsonValueKind.Object)
                foreach (JsonProperty property in root.EnumerateObject())
                    if (property.Value.ValueKind == JsonValueKind.Array)
                        return property.Value.EnumerateArray().ToList();

            return Array.Empty<JsonElement>();
        }

        private static string Text(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static long Long(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long parsed) ? parsed : 0;

        private static bool Flag(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.True;
    }

}
