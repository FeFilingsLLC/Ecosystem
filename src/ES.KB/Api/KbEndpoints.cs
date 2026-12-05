using System.Text;
using ES.KB.Index;
using ES.KB.Llm;
using ES.KB.Options;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ES.KB.Api;

/// <summary>
/// The retrieval surface, kept compatible with kb_search.py while the harness,
/// routines and links that already call :8707 are still pointed at it.
///
/// Same paths, same query parameters, same JSON field names, and the same two
/// deliberate asymmetries:
///   * /doc and /map return raw markdown, not JSON;
///   * /ask defaults to k=8 (not 5) because exact facts sit behind overview pages.
/// </summary>
public static class KbEndpoints
{
    /// <summary>The body of a settings save. Null-tolerant: the endpoint answers 400 rather than throwing.</summary>
    public sealed record ProbeCandidateBody(string? Host, int? Port, string? Label);
    public sealed record ProbeBody(List<ProbeCandidateBody>? Candidates);

    public sealed record AskSettingsBody(string? Host, int? Port, List<string>? Connections);

    private const string AskSystem =
        "You answer strictly from the CONTEXT passages supplied by the user. " +
        "Cite the source of every claim inline as [path#heading]. " +
        "If the CONTEXT does not contain the answer, reply exactly: " +
        "\"I don't have that in the knowledge base.\" " +
        "Never use outside knowledge. Never guess. Be concise.";

    public static void MapKbApi(this WebApplication app, KbOptions options)
    {
        app.MapGet("/health", async (SqliteKbIndex index, LlmProxyAskClient ask,
                                     LlmConnectionMap connections,
                                     ES.KB.Media.KbVisionDescriber vision, CancellationToken ct) =>
        {
            var health = index.Health();
            // The ladder as the PROXY records it, so each rung arrives with the model it
            // resolves to instead of a connection id. Unreachable proxy => model is null
            // and the id still stands, which is a degraded label and not a lost answer.
            var tiers = await connections.TiersAsync(ask.Tiers(), ct);
            var visionChoice = await vision.ChooseAsync(ct);

            return Results.Json(new
            {
                status = "ok",
                docs = health.Docs,
                chunks = health.Chunks,
                vectors = health.Vectors,
                // The PRIMARY connection's model. This field is named for a model and now
                // holds one; it used to hold the primary's connection ID, which is how a
                // field with this name came to be reporting a GUID. The whole ladder,
                // named, is in ask_connections.
                ask_model = tiers.Count > 0 ? tiers[0].Model : null,
                ask_connections = tiers.Select(t => new
                {
                    rank = t.Rank,
                    name = t.Name,
                    id = t.Id,
                    model = t.Model,
                    endpoint = t.Endpoint,
                    context_window = t.ContextWindow,
                    // What the connection DECLARES. A model that can see, and whether its price is
                    // stated, are now facts the proxy holds rather than things this service guesses.
                    can_see = t.CanSee,
                    price = t.PriceKnown ? (t.IsPaid ? "paid" : "free") : "unknown",
                }),
                // The estate's "all free options before a paid one" rule, CHECKED rather than assumed.
                // `free_after_paid` names any rung that breaks it; `unpriced_rungs` says how much of
                // the ladder could not be checked at all, so an empty problem list is not read as a
                // clean bill of health while half the ladder is unstated.
                free_after_paid = LlmConnectionMap.FreeAfterPaid(tiers),
                unpriced_rungs = LlmConnectionMap.Unpriced(tiers).Select(t => t.Name).ToList(),
                // Which connection the image sweep will use, WHETHER it was chosen for declaring
                // vision, and the reason in words. A bare id cannot say whether the choice was a
                // decision or a fallback, and those need opposite responses.
                vision_connection = visionChoice.Id,
                vision_connection_declared = visionChoice.Declared,
                vision_connection_reason = visionChoice.Reason,
            });
        });

        app.MapGet("/manifest", (SqliteKbIndex index) => Results.Json(new
        {
            root = options.Root,
            documents = index.Manifest().Select(d => new { path = d.Path, title = d.Title, bytes = d.Bytes }),
        }));

        // The corpus map. START_HERE.md is the estate's convention; a fresh, generic corpus ships a
        // README.md instead, and a map endpoint that 404s there is a dead end for an agent whose first
        // move is "what is in this knowledge base?".
        app.MapGet("/map", () =>
        {
            foreach (var name in new[] { "START_HERE.md", "README.md" })
            {
                var path = Path.Combine(options.Root, name);

                if (File.Exists(path))
                    return Results.Text(File.ReadAllText(path), "text/markdown; charset=utf-8");
            }

            return Results.Json(new { error = "no START_HERE.md or README.md in the corpus" }, statusCode: 404);
        });

        app.MapGet("/doc", (string? path) =>
        {
            var full = SafeJoin(options.Root, path);
            return full is not null && File.Exists(full)
                ? Results.Text(File.ReadAllText(full), "text/markdown; charset=utf-8")
                : Results.Json(new { error = "not found" }, statusCode: 404);
        });

        app.MapGet("/search", async (string? q, int? k, string? mode,
                                     SqliteKbIndex index, EmbedClient embed, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(q))
                return Results.Json(new { error = "missing q" }, statusCode: 400);

            var take = k ?? 5;
            var m = string.IsNullOrWhiteSpace(mode) ? "hybrid" : mode!;
            var (hits, note) = await SearchAsync(index, embed, q!, take, m, options, ct);
            return Results.Json(new
            {
                query = q,
                mode = m,
                count = hits.Count,
                results = hits,
                note,
            });
        });

        // ---- where /ask points, so neither UI needs a hand-edited unit file -------------------------
        app.MapGet("/api/ask-settings", async (KbAskSettings settings, LlmProxyAskClient ask,
                                               LlmConnectionMap connections, CancellationToken ct) =>
        {
            KbAskSettings.Snapshot current = settings.Current();

            LlmProxyAskClient.Probe probe = await ask.PingAsync(ct);

            bool reachable = probe.Reachable;

            var tiers = reachable ? await connections.TiersAsync(current.Connections, ct) : Array.Empty<AskTier>();

            return Results.Json(new
            {
                host = current.Host,
                port = current.Port,
                connections = current.Connections,
                fromFile = current.FromFile,
                reachable,

                // Who answered, in its own words. Empty on a proxy old enough not to send a name, and the UIs
                // say "unnamed proxy" rather than inventing one.
                name = probe.Name,
                version = probe.Version,

                // Every address this box has been asked about, with what answered and when. The list is this
                // box's, not the console's: the same proxy is a different address from each of them.
                candidates = current.Candidates.Select(c => new
                {
                    host = c.Host,
                    port = c.Port,
                    reachable = c.Reachable,
                    name = c.Name,
                    version = c.Version,
                    checkedAt = c.CheckedAtUtc
                }),
                // Named, not guessed: the proxy owns what each id resolves to.
                tiers = tiers.Select(t => new { rank = t.Rank, id = t.Id, name = t.Name, model = t.Model }),
            });
        });

        // Check a list of proxy addresses FROM THIS BOX and remember what answered.
        //
        // This exists because an address is not portable: the console reaches the estate proxy on 127.0.0.1 and
        // this service reaches the same proxy on a LAN address. Writing the console's idea of the address into
        // this box's settings would point ask at itself. So the console offers candidates, this box dials them
        // with the same gRPC client it uses for ask, and only what it reached is remembered.
        app.MapPost("/api/ask-settings/probe", async (HttpContext http, ProbeBody body, KbAskSettings settings,
                                                       LlmProxyAskClient ask, CancellationToken ct) =>
        {
            if (http.Request.Headers["X-KB-Settings"].ToString() != "1")
                return Results.Json(new { error = "a settings change must carry X-KB-Settings: 1" },
                                    statusCode: 403);

            List<(string Host, int Port, string Label)> wanted = (body?.Candidates ?? new List<ProbeCandidateBody>())
                .Where(c => c != null && !string.IsNullOrWhiteSpace(c.Host) && c.Port > 0 && c.Port <= 65535)
                .Select(c => ((c.Host ?? "").Trim(), c.Port!.Value, (c.Label ?? "").Trim()))
                .GroupBy(c => $"{c.Item1}:{c.Item2}", StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .Take(32)
                .ToList();

            if (wanted.Count == 0)
                return Results.Json(new { error = "no candidates to check" }, statusCode: 400);

            DateTime checkedAt = DateTime.UtcNow;
            List<KbAskSettings.Candidate> results = new();

            foreach ((string host, int port, string label) in wanted)
            {
                LlmProxyAskClient.Probe probe = await ask.ProbeAsync(host, port, ct);

                // The proxy's own name if it has one, otherwise the name the caller uses for that address. The
                // difference matters: a label is somebody's word for an address, not an identity the proxy
                // asserted, so the UIs show where a name came from.
                string name = probe.Name.Length > 0 ? probe.Name : label;

                results.Add(new KbAskSettings.Candidate(host, port, probe.Reachable, name, probe.Version, checkedAt));
            }

            (bool ok, string? error, KbAskSettings.Snapshot saved) = settings.SaveCandidates(results);

            if (!ok) return Results.Json(new { error }, statusCode: 500);

            return Results.Json(new
            {
                ok = true,
                checkedAt,
                candidates = (saved?.Candidates ?? results).Select(c => new
                {
                    host = c.Host,
                    port = c.Port,
                    reachable = c.Reachable,
                    name = c.Name,
                    version = c.Version,
                    checkedAt = c.CheckedAtUtc
                })
            });
        });

        app.MapGet("/api/ask-connections", async (LlmProxyAskClient ask, LlmConnectionMap connections,
                                                  CancellationToken ct) =>
        {
            // The picker's source of truth: every connection the proxy knows, named and with its model.
            var ids = await ask.ConnectionIdsAsync(ct);
            var tiers = ids.Count == 0 ? new List<AskTier>() : (await connections.TiersAsync(ids, ct)).ToList();

            return Results.Json(new
            {
                reachable = ids.Count > 0 || (await ask.PingAsync(ct)).Reachable,
                connections = ids.Select(id =>
                {
                    AskTier tier = tiers.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
                    return new { id, model = tier?.Model, name = tier?.Name ?? id };
                }),
            });
        });

        app.MapPost("/api/ask-settings", async (HttpContext http, AskSettingsBody body, KbAskSettings settings,
                                                LlmProxyAskClient ask, LlmConnectionMap connections,
                                                CancellationToken ct) =>
        {
            // ⚠️ Settings are a configuration change, not a document write, so they get their own guard
            // rather than the corpus's. A cross-site form cannot set a custom header, which is the whole
            // point of asking for one.
            if (http.Request.Headers["X-KB-Settings"].ToString() != "1")
                return Results.Json(new { error = "a settings change must carry X-KB-Settings: 1" },
                                    statusCode: 403);

            (bool ok, string? error, KbAskSettings.Snapshot saved) =
                settings.Update(body?.Host ?? "", body?.Port ?? 0, body?.Connections ?? new List<string>());

            if (!ok) return Results.Json(new { error }, statusCode: 400);

            LlmProxyAskClient.Probe probe = await ask.PingAsync(ct);

            bool reachable = probe.Reachable;
            var tiers = reachable && saved.Connections.Count > 0
                ? await connections.TiersAsync(saved.Connections, ct)
                : Array.Empty<AskTier>();

            return Results.Json(new
            {
                ok = true,
                host = saved.Host,
                port = saved.Port,
                connections = saved.Connections,
                // The save wrote the file, so it is authoritative from now on. Saying so here keeps the two
                // UIs honest about which source is driving ask.
                fromFile = true,
                reachable,
                name = probe.Name,
                version = probe.Version,
                tiers = tiers.Select(t => new { rank = t.Rank, id = t.Id, name = t.Name, model = t.Model }),
            });
        });

        app.MapGet("/ask", async (string? q, int? k,
                                  SqliteKbIndex index, EmbedClient embed, LlmProxyAskClient ask,
                                  LlmConnectionMap connections,
                                  CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(q))
                return Results.Json(new { error = "missing q" }, statusCode: 400);
            if (ask.Tiers().Count == 0)
                return Results.Json(new { error = "no ask connection configured" }, statusCode: 503);

            var take = k ?? options.AskK;
            var (hits, searchNote) = await SearchAsync(index, embed, q!, take, "hybrid", options, ct);

            if (hits.Count == 0)
                return Results.Json(new
                {
                    answer = "I don't have that in the knowledge base.",
                    sources = Array.Empty<object>(),
                    note = searchNote ?? "no passages retrieved",
                });

            var context = BuildContext(index, hits, options);
            // the tier walk lives in the client: EVO first, then the remote fallbacks
            var result = await ask.AskAsync(AskSystem, $"CONTEXT:\n{context}\n\nQUESTION: {q}", ct);

            // Name the rung that answered, from the proxy's own record, so a caller does
            // not have to know what a connection id means.
            var answered = await connections.FindAsync(ask.Tiers(), result.ConnectionId, ct);

            return Results.Json(new
            {
                answer = result.Ok ? result.Answer : "",
                sources = hits.Select(h => new { path = h.Path, heading = h.Heading, score = h.Score }),
                note = result.Ok ? null : result.Error,
                // which tier answered, and what the model reported the prompt cost —
                // neither was available on the Ollama-shaped path
                tier = result.ConnectionId,
                tier_name = answered?.Name,
                tier_model = answered?.Model,
                prompt_tokens = result.PromptTokens,
            });
        });
    }

    private static async Task<(IReadOnlyList<SearchHit> Hits, string? Note)> SearchAsync(
        SqliteKbIndex index, EmbedClient embed, string q, int k, string mode,
        KbOptions options, CancellationToken ct)
    {
        // the query vector is resolved first (embedding is async and networked), then
        // handed to the ranking, so the fusion order stays identical to the Python
        index.MinSimilarity = options.MinSimilarity;

        float[]? vector = null;
        string? note = null;
        if (mode != "keyword" && index.HasVectors())
        {
            try { vector = await embed.EmbedAsync(q, ct); }
            catch (Exception e) { note = $"embedding failed: {e.Message}"; }
        }
        return index.HybridSearch(q, k, mode, vector, note);
    }

    private static string BuildContext(SqliteKbIndex index, IReadOnlyList<SearchHit> hits, KbOptions options)
    {
        var texts = index.ChunkTexts(hits.Take(options.AskFullHits).Select(h => h.RowId));
        var parts = new List<string>();
        var used = 0;
        foreach (var h in hits)
        {
            var body = texts.TryGetValue(h.RowId, out var t) ? t : h.Snippet;
            if (parts.Count > 0 && used + body.Length > options.AskContextChars)
                break;                                    // keep the whole passage, never clip it
            parts.Add($"[{h.Path}#{h.Heading}]\n{body}");
            used += body.Length;
        }
        return string.Join("\n\n", parts);
    }

    /// <summary>Resolve a relative path under the root; null if it escapes.</summary>
    internal static string? SafeJoin(string root, string? rel)
    {
        if (string.IsNullOrWhiteSpace(rel) || Path.IsPathRooted(rel)) return null;
        var full = Path.GetFullPath(Path.Combine(root, rel));
        var rootFull = Path.GetFullPath(root);
        // relative comparison, not a prefix test — see KbWriteScope.Resolve for the bug a
        // prefix test hides when the root is "/"
        var outside = Path.GetRelativePath(rootFull, full);
        return outside.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(outside)
            ? null : full;
    }
}
