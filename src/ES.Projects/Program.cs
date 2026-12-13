using ES.Harness.Transport;
using ES.Projects;
using Fe.Proto.Config;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

// ---------------------------------------------------------------------------------------------
// esprojects — the Project Board.
//
// One service holding long-term projects as cards on boards, with a REST API that the routine
// manager and the engine's agents drive, and (a later phase) a parchment board UI a person uses.
//
// Design of record: plans/START_HERE_project_board_plan.md in the business KB. The three rules that
// shape this file:
//
//   * the PORT comes from the estate's one port file (/data/reg/LinuxRegistry.cfg), the same way the
//     other services get theirs — one place to look, no second source of truth;
//   * the RULES live in BoardStore, so a caller cannot walk around them;
//   * a mutation needs a TOKEN and a custom header, because this service is reachable from the
//     internet through the edge (the CSRF hazard Basic auth creates).
// ---------------------------------------------------------------------------------------------

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

string dataDir = ResolveDataDir();
string dbPath = Path.Combine(dataDir, "board.db");
string token = ResolveToken(dataDir);
int port = ResolvePort();
string engineHost = Environment.GetEnvironmentVariable("BOARD_ENGINE_HOST") ?? "127.0.0.1";
int enginePort = int.TryParse(Environment.GetEnvironmentVariable("BOARD_ENGINE_PORT"), out int ep) ? ep : 9797;

// The engines this board may call. The one above is always present (id "default"); others are added on
// the Engines panel and stored beside the board's own data. One channel per engine, kept for the life of
// the process — a gRPC channel is a long-lived object, and building one per request is the leak the
// estate's service notes warn about.

// ⚠️ The edge, and ONLY the edge, may assert that a request has already been authenticated by it.
// The browser UI over the WAN is authenticated by the edge's Basic auth — it never holds the caller
// token — so the service has to know which address it is allowed to believe. A request that merely
// CARRIES an X-Edge header from anywhere else is not believed: otherwise anyone on the LAN could
// stamp a write as having come from outside.
System.Net.IPAddress edgeAddress =
    System.Net.IPAddress.TryParse(Environment.GetEnvironmentVariable("BOARD_EDGE_ADDRESS"), out System.Net.IPAddress parsedEdge)
        ? parsedEdge
        : null;

Directory.CreateDirectory(dataDir);

// Native TLS (option 2): when a certificate is configured, the board terminates its own HTTPS beside the
// plaintext port. Kestrel picks the certificate from Kestrel:Certificates:Default (fed by
// Kestrel__Certificates__Default__Path / __KeyPath), so nothing has to sit in front of the service.
string[] tlsUrls = Array.Empty<string>();
string tlsCert = Environment.GetEnvironmentVariable("HARNESS_TLS_CERT");
string tlsKey = Environment.GetEnvironmentVariable("HARNESS_TLS_KEY");
string tlsPort = Environment.GetEnvironmentVariable("HARNESS_TLS_PORT");

if (!string.IsNullOrWhiteSpace(tlsCert) && !string.IsNullOrWhiteSpace(tlsPort)
    && File.Exists(tlsCert) && File.Exists(tlsKey))
{
    tlsUrls = new[] { $"https://0.0.0.0:{tlsPort}" };
}

builder.WebHost.UseUrls(new[] { $"http://0.0.0.0:{port}" }.Concat(tlsUrls).ToArray());

// A request body larger than the attachment cap plus a margin is refused by Kestrel before it is
// buffered: the store's refusal is the one a caller reads, but it should never have to read 2 GB.
builder.WebHost.ConfigureKestrel(limits => limits.Limits.MaxRequestBodySize = BoardStore.MaxAttachmentBytes + (1024 * 1024));

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never;
});

BoardStore store = new BoardStore(dbPath);
EngineDirectory engines = new EngineDirectory(dataDir, engineHost, enginePort);
TierDirectory tiers = new TierDirectory(dataDir);
EngineClients engineClients = new EngineClients(engines);
IAgentRoster roster = new EngineRoster(engineClients);
AgentDetails agentDetails = new AgentDetails(engineClients);
IAgentLauncher launcher = new EngineLauncher(engineClients);

// Burn-down: the loop that works a board's pending cards one at a time, and the only thing that
// decides "next". Registered as a hosted service so it starts with the app and stops with it --
// see BurnRunner for why the loop is here and not inside an agent.
builder.Services.AddSingleton<IHostedService>(new BurnRunner(store, launcher, roster, tiers));

WebApplication app = builder.Build();

// The board UI lives in wwwroot and is served from here, so the UI and the API it drives ship as one
// thing on one port. The UI is static; the API under /api/ is what needs a token.
app.UseDefaultFiles();
app.UseStaticFiles();

// ---- a refusal is a sentence a caller can act on, not a bare status ---------------------------------
app.Use(async (ctx, next) =>
{
    // Belt and braces on everything served back: a browser must never decide for itself that an
    // uploaded file is HTML, even though downloads already go out as attachments with a sniffed type.
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";

    try
    {
        await next();
    }
    catch (BoardStore.Refusal refusal)
    {
        ctx.Response.StatusCode = refusal.Status;
        await ctx.Response.WriteAsJsonAsync(new { error = refusal.Message });
    }
});

// ---- auth + the mutation guard ----------------------------------------------------------------------
app.Use(async (ctx, next) =>
{
    string path = ctx.Request.Path.Value ?? string.Empty;

    // The static UI and its assets are not the API — the edge guards the WAN side of them, and the
    // caller token is entered in the page (it never ships inside it).
    if (!path.StartsWith("/api/", StringComparison.Ordinal))
    {
        await next();
        return;
    }

    // Health is unauthenticated on purpose: it is the probe, and it says nothing about the board.
    if (path == "/api/v1/health" || path == "/health")
    {
        await next();
        return;
    }

    // The edge has already authenticated this person with its own Basic auth over TLS, so the browser
    // UI carries no caller token at all — that is the design. Trusted by ADDRESS as well as header.
    bool edgeAuthenticated = IsFromEdge(ctx, edgeAddress);

    string header = ctx.Request.Headers.Authorization.ToString();

    if (!edgeAuthenticated
        && (header.Length < 8 || !header.StartsWith("Bearer ", StringComparison.Ordinal)
            || !FixedTimeEquals(header.Substring(7), token)))
    {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await ctx.Response.WriteAsJsonAsync(new { error = "a bearer token is required" });
        return;
    }

    bool mutating = ctx.Request.Method != HttpMethods.Get && ctx.Request.Method != HttpMethods.Head;

    if (mutating)
    {
        // ⚠️ The CSRF fix the estate already wrote down: Basic auth (which the edge uses) is re-attached
        // by a browser automatically, so a cross-site form post arrives authenticated. A custom header
        // cannot be set cross-site without a CORS preflight the browser will not send for us — and we
        // never emit Access-Control-Allow-Origin.
        if (ctx.Request.Headers["X-Board-Request"].ToString() != "1")
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsJsonAsync(new
            {
                error = "a mutation must carry the header X-Board-Request: 1 (and Content-Type: application/json) — "
                        + "this is the CSRF guard, not a formality"
            });
            return;
        }

        string contentType = ctx.Request.ContentType ?? string.Empty;

        if (ctx.Request.ContentLength > 0
            && !contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase)
            && !contentType.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            // The custom header above IS the CSRF defence; this is belt and braces. Multipart is allowed
            // because an upload cannot be JSON, and refusing it would refuse the feature.
            ctx.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            await ctx.Response.WriteAsJsonAsync(new
            {
                error = "a request with a body must be application/json (or multipart/form-data for an upload)"
            });
            return;
        }
    }

    await next();
});

// ---- health -----------------------------------------------------------------------------------------
app.MapGet("/api/v1/health", () => Results.Json(new
{
    ok = true,
    service = "esprojects",
    schema = 1,
    port,
    dataDir
}));

// ---- the roster, for the assignee picker ------------------------------------------------------------
// `available` is not decoration: "the engine could not be asked" and "there are no agents" look the same
// in a bare list, and only one of them means the picker should say so.
//
// ⚠️ `engine` is not optional in spirit: agent ids are per engine, and two engines can both answer
// `software-1` with different agents behind it. Omitting it means the engine this service started with.
app.MapGet("/api/v1/agents", async (HttpRequest http) =>
{
    // ⚠️ Read the query by hand: the console's burn panel (ES.Web.Central/BoardApi) still asks for the
    // default roster with no engine at all, and a required query parameter would turn that into a 400.
    string engine = http.Query["engine"].ToString();

    IReadOnlyCollection<string> known = await RosterOf(engine);

    // `?detail=1` answers WHO they are — description, model, tools, skills, live cards — because a plane of
    // bare ids is not enough to decide who should do a card. The plain list stays as it was: every existing
    // caller asks for it and gets the shape it has always had.
    bool detail = http.Query["detail"].ToString() is "1" or "true" or "yes";

    Dictionary<string, object> described = null;

    if (detail && known != null)
    {
        Dictionary<string, AgentDetails.Detail> facts = await agentDetails.ForAsync(engine, known);
        Dictionary<string, int> load = store.LiveCardsByAgent();

        described = known.ToDictionary(
            id => id,
            id =>
            {
                AgentDetails.Detail fact = facts.TryGetValue(id, out AgentDetails.Detail found) ? found : null;

                return (object)new
                {
                    id,
                    name = fact?.Name ?? id,
                    description = fact?.Description ?? string.Empty,
                    model = fact?.Model ?? string.Empty,
                    proxy = fact?.Proxy ?? string.Empty,
                    tools = fact?.Tools ?? 0,
                    skills = fact?.Skills ?? 0,
                    liveCards = load.TryGetValue(id, out int count) ? count : 0
                };
            },
            StringComparer.OrdinalIgnoreCase);
    }

    return Results.Json(new
    {
        available = known != null,
        agents = known ?? (IReadOnlyCollection<string>)new List<string>(),
        engine = EngineKey(engine),
        detail = described?.Values.ToList()
    });
});

// ---- engines this board may call ---------------------------------------------------------------------
app.MapGet("/api/v1/engines", () =>
{
    List<EngineRow> rows = engines.All();

    // Whether each one answers is NOT answered here: a list that dialled every engine would be slow and
    // would make opening a card wait on a box that is asleep. /probe is the question, asked on demand.
    return Results.Json(rows.Select(e => new
    {
        e.Id, e.Label, e.Host, e.Port, e.Enabled, e.Note, e.IsDefault, e.Endpoint
    }));
});

app.MapPost("/api/v1/engines", (HttpContext ctx, EngineCreate body) =>
{
    EngineRow created = engines.Add(new EngineRow
    {
        Id = body.Id, Label = body.Label, Host = body.Host, Port = body.Port,
        Enabled = body.Enabled ?? true, Note = body.Note
    });

    Console.WriteLine($"engine added: {created.Id} -> {created.Endpoint} by {Actor(ctx)}");

    return Results.Json(created);
});

app.MapPut("/api/v1/engines/{id}", (HttpContext ctx, string id, EngineEdit body) =>
{
    EngineRow updated = engines.Update(id, new EngineRow
    {
        Label = body.Label, Host = body.Host, Port = body.Port,
        Enabled = body.Enabled ?? true, Note = body.Note
    });

    // The address may have moved: the next call must dial the new one, not the cached channel.
    engineClients.Invalidate(updated.Id);
    agentDetails.Forget(updated.Id);

    if (roster is EngineRoster live)
        live.Forget(updated.Id);

    Console.WriteLine($"engine edited: {updated.Id} -> {updated.Endpoint} by {Actor(ctx)}");

    return Results.Json(updated);
});

app.MapDelete("/api/v1/engines/{id}", (string id) =>
{
    (int cards, int burns) = store.EngineUsage(EngineKey(id));

    // ⚠️ A tier that names this engine would be left pointing at a box the board no longer has: the map
    // would look complete and every launch on that tier would refuse, months later, with no clue why.
    List<string> namedByTiers = tiers.All()
        .Where(pair => pair.Value.Any(e => string.Equals(e.Engine, EngineKey(id), StringComparison.OrdinalIgnoreCase)))
        .Select(pair => pair.Key)
        .ToList();

    if (namedByTiers.Count > 0)
        throw BoardStore.Refusal.Conflict(
            $"engine [{EngineKey(id)}] is named by the {string.Join(", ", namedByTiers)} tier(s) — untick its "
            + "agents on the Tiers panel first");

    // ⚠️ Refuse while anything names it. Removing the row under a card would leave an assignment that
    // resolves to "no such engine" at launch time — the card would look fine and fail hours later.
    if (cards > 0 || burns > 0)
        throw BoardStore.Refusal.Conflict(
            $"engine [{EngineKey(id)}] is still named by {cards} card(s) and {burns} burn(s) — "
            + "re-point or clear them first");

    engines.Remove(id);
    engineClients.Invalidate(EngineKey(id));
    agentDetails.Forget(EngineKey(id));

    if (roster is EngineRoster live)
        live.Forget(EngineKey(id));

    return Results.Json(new { ok = true, removed = EngineKey(id) });
});

// Ask one engine for its roster — this is the "Test" button. A probe that answered "OK" without naming an
// agent would not prove the board can assign anything, so it reports the roster it got.
app.MapPost("/api/v1/engines/{id}/probe", async (string id) =>
{
    EngineRow engine = engines.Require(id);

    if (roster is EngineRoster live)
        live.Forget(engine.Id);

    try
    {
        IReadOnlyCollection<string> known = await roster.IdsAsync(engine.Id);

        return Results.Json(new { ok = true, engine = engine.Id, endpoint = engine.Endpoint, agents = known.ToList() });
    }
    catch (Exception exc)
    {
        return Results.Json(new { ok = false, engine = engine.Id, endpoint = engine.Endpoint, error = exc.Message });
    }
});

// ---- tiers: which class of work each agent may do -----------------------------------------------------
// ⚠️ Stored beside engines.json and read per call, like the engine list: launch policy, not board content.
// A tier with nobody mapped is not widened to "any agent" — a design card must never silently land on the
// smallest model on the estate.

app.MapGet("/api/v1/tiers", () =>
{
    Dictionary<string, List<TierAgent>> map = tiers.All();

    // Every tier is present even when unmapped, so the UI shows a row to fill rather than nothing to do.
    return Results.Json(new
    {
        tiers = TierRules.Names.ToDictionary(
            name => name,
            name => map.TryGetValue(name, out List<TierAgent> agents)
                ? agents.Select(a => (object)new { engine = a.Engine, agent = a.Agent }).ToList()
                : new List<object>()),
        vocabulary = TierRules.Names,
        engines = engines.All().Select(e => new { e.Id, e.Label, e.Enabled })
    });
});

app.MapPut("/api/v1/tiers", async (HttpContext ctx, TierMap body) =>
{
    // ⚠️ Validated against the LIVE rosters of the engines before anything is written: a map that names an
    // agent nobody has would sit in the file looking authoritative and refuse every launch later. An engine
    // that cannot be asked is recorded as a null roster, and TierDirectory.Save refuses (409) if a tier
    // names an agent on it — silence there would be a policy nobody checked.
    Dictionary<string, IReadOnlyCollection<string>> rosters = new(StringComparer.OrdinalIgnoreCase);
    List<string> unanswered = new List<string>();

    foreach (EngineRow engine in engines.All())
    {
        IReadOnlyCollection<string> rosterOfEngine = engine.Enabled ? await RosterOf(engine.Id) : null;

        rosters[engine.Id.Trim().ToLowerInvariant()] = rosterOfEngine;

        if (engine.Enabled && rosterOfEngine == null) unanswered.Add(engine.Id);
    }

    Dictionary<string, List<TierAgent>> saved = tiers.Save(
        body?.Tiers?.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase), rosters);

    Console.WriteLine($"[tiers] saved by {Actor(ctx)}: "
                      + string.Join("; ", saved.Select(p => $"{p.Key}=[{string.Join(",", p.Value.Select(v => v.Engine + "/" + v.Agent))}]")));

    return Results.Json(new { tiers = saved, unansweredEngines = unanswered });
});

// ---- which agents a board may assign, per engine ------------------------------------------------------
// An empty list means "any agent that engine has" — the behaviour every board had before this existed, so
// a board that has never been restricted keeps working exactly as it did.
app.MapGet("/api/v1/boards/{slug}/agents", (string slug) =>
{
    long boardId = Board(slug).Id;

    return Results.Json(engines.All().Select(e => new
    {
        engine = e.Id,
        agents = store.AssignableAgents(boardId, e.Id)
    }));
});

app.MapPut("/api/v1/boards/{slug}/agents", async (HttpContext ctx, string slug, BoardAgents body) =>
{
    long boardId = Board(slug).Id;
    string engineId = EngineKey(body.EngineId);

    IReadOnlyCollection<string> known = await RosterOf(engineId);

    List<string> saved = store.SetAssignableAgents(boardId, engineId, body.AgentIds, known,
                                                   Actor(ctx), Via(ctx));

    return Results.Json(new { engine = engineId, agents = saved });
});

// ---- boards -----------------------------------------------------------------------------------------
app.MapGet("/api/v1/boards", (bool? includeArchived) => store.ListBoards(includeArchived ?? false));

app.MapPost("/api/v1/boards", (HttpContext ctx, BoardCreate body) =>
    store.CreateBoard(body.Slug, body.Name, body.Description, Actor(ctx), Via(ctx)));

app.MapGet("/api/v1/boards/{slug}", (string slug) => Board(slug));

app.MapPatch("/api/v1/boards/{slug}", (HttpContext ctx, string slug, BoardUpdate body) =>
{
    BoardStore.Board board = Board(slug);
    return store.UpdateBoard(board.Id, body.Name, body.Description, Version(ctx), Actor(ctx), Via(ctx));
});

app.MapPost("/api/v1/boards/{slug}/archive", (HttpContext ctx, string slug) =>
    store.ArchiveBoard(Board(slug).Id, Version(ctx), Actor(ctx), Via(ctx)));

app.MapPost("/api/v1/boards/{slug}/restore", (HttpContext ctx, string slug) =>
    store.RestoreBoard(Board(slug).Id, Version(ctx), Actor(ctx), Via(ctx)));

app.MapGet("/api/v1/boards/{slug}/events", (string slug, int? limit) =>
    store.BoardEvents(Board(slug).Id, Math.Clamp(limit ?? 50, 1, 500)));

// ---- columns ----------------------------------------------------------------------------------------
app.MapGet("/api/v1/boards/{slug}/columns", (string slug, bool? includeArchived) =>
    store.ListColumns(Board(slug).Id, includeArchived ?? false));

app.MapPost("/api/v1/boards/{slug}/columns", (HttpContext ctx, string slug, ColumnCreate body) =>
    store.CreateColumn(Board(slug).Id, body.Name, Actor(ctx), Via(ctx)));

app.MapPatch("/api/v1/columns/{id:long}", (HttpContext ctx, long id, ColumnUpdate body) =>
    store.UpdateColumn(id, body.Name, Version(ctx), Actor(ctx), Via(ctx)));

app.MapPost("/api/v1/columns/{id:long}/move", (HttpContext ctx, long id, ColumnMove body) =>
    store.MoveColumn(id, body.Position, Version(ctx), Actor(ctx), Via(ctx)));

app.MapPost("/api/v1/columns/{id:long}/archive", (HttpContext ctx, long id) =>
    store.ArchiveColumn(id, Version(ctx), Actor(ctx), Via(ctx)));

app.MapPost("/api/v1/columns/{id:long}/restore", (HttpContext ctx, long id) =>
    store.RestoreColumn(id, Version(ctx), Actor(ctx), Via(ctx)));

// ---- categories -------------------------------------------------------------------------------------
app.MapGet("/api/v1/boards/{slug}/categories", (string slug, bool? includeArchived) =>
    store.ListCategories(Board(slug).Id, includeArchived ?? false));

app.MapPost("/api/v1/boards/{slug}/categories", (HttpContext ctx, string slug, CategoryCreate body) =>
    store.CreateCategory(Board(slug).Id, body.Name, body.Colour, Actor(ctx), Via(ctx)));

app.MapPatch("/api/v1/categories/{id:long}", (HttpContext ctx, long id, CategoryUpdate body) =>
    store.UpdateCategory(id, body.Name, body.Colour, Version(ctx), Actor(ctx), Via(ctx)));

app.MapPost("/api/v1/categories/{id:long}/archive", (HttpContext ctx, long id) =>
    store.ArchiveCategory(id, Version(ctx), Actor(ctx), Via(ctx)));

app.MapPost("/api/v1/categories/{id:long}/restore", (HttpContext ctx, long id) =>
    store.RestoreCategory(id, Version(ctx), Actor(ctx), Via(ctx)));

// ---- cards ------------------------------------------------------------------------------------------
app.MapGet("/api/v1/boards/{slug}/cards", (string slug, bool? includeArchived, long? columnId,
                                           string assignedAgentId, long? categoryId, bool? overdue) =>
    store.ListCards(Board(slug).Id, includeArchived ?? false, columnId, assignedAgentId, categoryId, overdue));

app.MapGet("/api/v1/boards/{slug}/card-categories", (string slug) => store.CategoryMap(Board(slug).Id));

app.MapPost("/api/v1/boards/{slug}/cards", async (HttpContext ctx, string slug, CardCreate body) =>
{
    string engineId = engines.Require(body.EngineId).Id;
    IReadOnlyCollection<string> known = await RosterOf(engineId);

    RequireTierFits(body.Tier, engineId, body.AssignedAgentId, "the card");

    return store.CreateCard(Board(slug).Id, body.ColumnId, body.Title, body.Description, body.DueDate,
                            engineId, body.AssignedAgentId, body.Tier, body.CategoryIds, IdempotencyKey(ctx), known,
                            Actor(ctx), Via(ctx));
});

app.MapGet("/api/v1/cards/{id:long}", (long id) => CardView(id));

app.MapPatch("/api/v1/cards/{id:long}", async (HttpContext ctx, long id, CardUpdate body) =>
{
    string engineId = engines.Require(body.EngineId).Id;
    IReadOnlyCollection<string> known = await RosterOf(engineId);

    // ⚠️ Tier is PRESENT-OR-ABSENT, like categoryIds: the console sends the whole card, the CLI sends only
    // what it was asked to change, and an edit that never mentioned the tier must not wipe a label.
    bool tierGiven = body.Tier != null;

    BoardStore.Card existing = store.GetCard(id);

    RequireTierFits(tierGiven ? body.Tier : existing.Tier, engineId, body.AssignedAgentId, "the card");

    return store.UpdateCard(id, body.Title, body.Description, body.DueDate, engineId, body.AssignedAgentId,
                            body.Tier, tierGiven, body.CategoryIds, body.CategoryIds != null, Version(ctx), known,
                            Actor(ctx), Via(ctx));
});

app.MapPost("/api/v1/cards/{id:long}/move", (HttpContext ctx, long id, CardMove body) =>
    store.MoveCard(id, body.ColumnId, body.Position, Version(ctx), Actor(ctx), Via(ctx)));

app.MapPost("/api/v1/cards/{id:long}/notes", (HttpContext ctx, long id, NoteCreate body) =>
    store.AddNote(id, body.Text, Actor(ctx), Via(ctx)));

// ---- launch a card on the engine ---------------------------------------------------------------
// The button starts an agent thread whose prompt points at this card. The request returns as soon
// as the engine names the thread; the stream is drained in the background so the run is not orphaned,
// and the card gets both a note and a `session` link to the thread.
app.MapPost("/api/v1/cards/{id:long}/launch", async (HttpContext ctx, long id, LaunchCard body) =>
{
    BoardStore.Card card = store.GetCard(id);
    BoardStore.Board board = store.RequireBoard(card.BoardId);

    string mode = (body.Mode ?? "work").Trim().ToLowerInvariant();
    if (mode != "work" && mode != "plan")
        throw BoardStore.Refusal.Bad("mode must be 'work' or 'plan'");

    // The card's engine — never "the default" unless the card says nothing. Launching on another engine
    // would run an agent that is not the one the card names.
    string engineId = engines.Require(card.EngineId).Id;

    IReadOnlyCollection<string> known = await RosterOf(engineId);
    if (known == null)
        throw BoardStore.Refusal.Bad($"engine [{engineId}] could not be asked for its roster, so no agent can be launched");

    string agent = string.IsNullOrWhiteSpace(body.AgentId) ? card.AssignedAgentId : body.AgentId.Trim();

    // ⚠️ A TIER DECIDES BEFORE THE FALLBACK. An unlabelled card keeps the old behaviour (its assignee, else
    // a sensible default); a labelled one is answered by the tier map, and a conflict is a refusal rather
    // than a launch of something the owner said that class of work must not go to.
    if (!string.IsNullOrWhiteSpace(card.Tier))
    {
        string chosen = TierRouter.Choose(card.Tier, agent, tiers.AgentsFor(card.Tier, engineId),
                                          store.LiveCardsByAgent(), known, out string refusal);

        if (chosen == null)
            throw BoardStore.Refusal.Conflict(refusal);

        agent = chosen;
    }

    if (string.IsNullOrWhiteSpace(agent))
        agent = mode == "plan" ? "chiefTechnicalOfficer" : "software-1";

    if (!known.Contains(agent))
        throw BoardStore.Refusal.Bad($"agent [{agent}] is not on the roster of engine [{engineId}]");

    // ⚠️ `?dryRun=1` answers WHO WOULD RUN, and starts nothing. Without it the only way to find out where a
    // tier sends a card is to spend a run finding out — which is a bad way to test a routing table.
    if (ctx.Request.Query["dryRun"].ToString() is "1" or "true")
    {
        return Results.Json(new
        {
            dryRun = true,
            card = card.Id,
            tier = card.Tier,
            mode,
            engine = engineId,
            agent,
            reason = string.IsNullOrWhiteSpace(card.Tier)
                ? "no tier — the card's assignee, else the default for this mode"
                : $"the [{card.Tier}] tier"
        });
    }

    // The board's own allow-list applies to an explicit launch too: it says which agents this board may
    // put on this engine, and the Launch button is one of the ways to do that.
    List<string> allowed = store.AssignableAgents(card.BoardId, engineId);

    if (allowed.Count > 0 && !allowed.Contains(agent, StringComparer.OrdinalIgnoreCase))
        throw BoardStore.Refusal.Bad(
            $"[{agent}] is not one of the agents this board may assign on engine [{engineId}] — see Agents");

    // ⚠️ The prompt names the BOARD's columns, never an invented one: the column this card sits in (a
    // split goes back there) and the board's own review column when it has one. A single launch has no
    // burn to take a Done choice from, so "Pending Review" is a guess — and a guess at a column name is
    // a command the board refuses.
    List<BoardStore.Column> columns = store.ListColumns(board.Id);

    string cardColumn = columns.FirstOrDefault(c => c.Id == card.ColumnId)?.Name ?? "its column";

    LaunchPrompt.CardContext context = new LaunchPrompt.CardContext(
        cardColumn, LaunchPrompt.ReviewColumn(columns));

    LaunchHandle handle;
    try
    {
        handle = await launcher.StartAsync(engineId, agent, LaunchPrompt.Build(board.Slug, card.Id, mode, agent, context),
            new[] { "board", board.Slug, "card-" + card.Id, mode });
    }
    catch (Exception exc)
    {
        throw BoardStore.Refusal.Bad($"engine [{engineId}] could not start the run: " + exc.Message);
    }

    string actor = Actor(ctx);
    string via = Via(ctx);

    store.AddNote(card.Id, $"Launched {agent} in {mode} mode — engine thread {handle.ThreadId}.", actor, via);
    store.AddLink(card.Id, "session", handle.ThreadId, actor, via);

    _ = Task.Run(async () =>
    {
        LaunchOutcome outcome = await handle.Completion;
        string state = string.IsNullOrWhiteSpace(outcome.State)
            ? (outcome.Success ? "completed" : "failed")
            : outcome.State;
        string message = string.IsNullOrWhiteSpace(outcome.Message) ? "" : " — " + outcome.Message;

        try
        {
            store.AddNote(card.Id, $"Engine thread {handle.ThreadId} finished: {state}{message}", agent, "lan");
        }
        catch
        {
            // The card was archived or the store refused; the agent's own note is the record.
        }
    });

    return Results.Json(new { ok = true, threadId = handle.ThreadId, agent, mode });
});

// ---- burn down -------------------------------------------------------------------------------------
// A burn works a board's pending cards one at a time until none are left, in the order the cards sit
// on the board. The orchestrator's job is to decide that order (by moving cards) and to split what is
// too big -- it is not expected to do the work itself.
app.MapPost("/api/v1/boards/{slug}/burn", async (HttpContext ctx, string slug, BurnStart body) =>
{
    BoardStore.Board board = store.GetBoard(slug) ?? throw BoardStore.Refusal.NotFound($"no board [{slug}]");

    if (string.IsNullOrWhiteSpace(body.OrchestratorAgentId))
        throw BoardStore.Refusal.Bad("a burn needs an orchestrator agent");

    // ⚠️ The roster is checked even though any agent may be chosen: the point is not to vet the
    // choice (the owner picks) but to refuse a burn that would sit forever because no run can start.
    string engineId = engines.Require(body.EngineId).Id;

    IReadOnlyCollection<string> known = await RosterOf(engineId);

    if (known == null)
        throw BoardStore.Refusal.Bad($"engine [{engineId}] could not be asked for its roster, so no orchestrator can be chosen");

    if (!known.Contains(body.OrchestratorAgentId))
        throw BoardStore.Refusal.Bad($"agent [{body.OrchestratorAgentId}] is not on the roster of engine [{engineId}]");

    BoardStore.Burn burn = store.CreateBurn(board.Id, body.OrchestratorAgentId, engineId,
                                            body.PendingColumnIds ?? Array.Empty<long>(),
                                            body.DoneColumnIds ?? Array.Empty<long>(),
                                            body.BlockedColumnId,
                                            Actor(ctx), Via(ctx));

    return Results.Json(new { ok = true, burnId = burn.Id, state = burn.State });
});

app.MapGet("/api/v1/boards/{slug}/burn", (string slug) =>
{
    BoardStore.Board board = store.GetBoard(slug) ?? throw BoardStore.Refusal.NotFound($"no board [{slug}]");

    BoardStore.Burn burn = store.LatestBurn(board.Id);

    if (burn == null)
        return Results.Json(new { ok = true, burn = (BoardStore.Burn)null, active = false, pending = 0 });

    // `active` is what the page keys on: a finished burn is still reported (so the outcome is
    // readable), but it no longer offers a stop button and no longer counts as "in progress".
    bool active = burn.State == BoardStore.BurnState.Running
                  || burn.State == BoardStore.BurnState.Stopping
                  || burn.State == BoardStore.BurnState.Paused;

    return Results.Json(new
    {
        ok = true,
        burn,
        active,
        pending = active ? store.PendingCards(burn).Count : 0,
        progress = new
        {
            started = burn.CardsStarted,
            completed = burn.CardsCompleted,
            failed = burn.CardsFailed,
        },
    });
});

app.MapPost("/api/v1/burns/{id:long}/stop", (HttpContext ctx, long id) =>
{
    BoardStore.Burn burn = store.RequestStop(id, Actor(ctx), Via(ctx));

    return Results.Json(new { ok = true, burn.Id, burn.State, burn.LastReason });
});

app.MapPost("/api/v1/cards/{id:long}/archive", (HttpContext ctx, long id) =>
    store.ArchiveCard(id, Version(ctx), Actor(ctx), Via(ctx)));

app.MapPost("/api/v1/cards/{id:long}/restore", (HttpContext ctx, long id) =>
    store.RestoreCard(id, Version(ctx), Actor(ctx), Via(ctx)));

app.MapGet("/api/v1/cards/{id:long}/events", (long id) => store.EventsOf(id));

// ---- delete: permanent, and the only verbs that are ------------------------------------------------
// ⚠️ Archive is the reversible verb and stays the default. These exist for things that were never real
// (a probe board, a scratch card). Each takes `?confirm=` naming the thing, so a guessed URL or a model
// improvising a call cannot lose a board; a board with a burn in flight is refused, and a column that
// still holds cards is refused rather than emptied.
app.MapDelete("/api/v1/boards/{slug}", (HttpContext ctx, string slug, string confirm) =>
    store.DeleteBoard(slug, confirm, Actor(ctx), Via(ctx)));

app.MapDelete("/api/v1/columns/{id:long}", (HttpContext ctx, long id, string confirm) =>
    store.DeleteColumn(id, confirm, Actor(ctx), Via(ctx)));

app.MapDelete("/api/v1/cards/{id:long}", (HttpContext ctx, long id, string confirm) =>
    store.DeleteCard(id, confirm, Actor(ctx), Via(ctx)));

app.MapGet("/api/v1/cards/{id:long}/links", (long id) => store.LinksOf(id));

app.MapPost("/api/v1/cards/{id:long}/links", (HttpContext ctx, long id, LinkCreate body) =>
    store.AddLink(id, body.Kind, body.Target, Actor(ctx), Via(ctx)));

app.MapPost("/api/v1/links/{id:long}/archive", (HttpContext ctx, long id) =>
    store.ArchiveLink(id, Actor(ctx), Via(ctx)));

// ---- attachments ------------------------------------------------------------------------------------
// The bytes go to disk and the row keeps a reference: nothing here ever hands a card's contents back
// as base64, which is precisely the property the whole design stores references for.
app.MapGet("/api/v1/cards/{id:long}/attachments", (long id) => store.AttachmentsOf(id));

app.MapPost("/api/v1/cards/{id:long}/attachments", async (HttpContext ctx, long id, IFormFile file) =>
{
    using MemoryStream buffer = new MemoryStream();
    await file.CopyToAsync(buffer);

    return store.AddAttachment(id, file.FileName, buffer.ToArray(), Actor(ctx), Via(ctx));
}).DisableAntiforgery();

app.MapGet("/api/v1/attachments/{id:long}", (long id) =>
{
    BoardStore.Attachment attachment = store.GetAttachment(id);

    return Results.File(store.ReadAttachment(id), attachment.Mime, attachment.Filename, enableRangeProcessing: true);
});

app.MapPost("/api/v1/attachments/{id:long}/archive", (HttpContext ctx, long id) =>
    store.ArchiveAttachment(id, Actor(ctx), Via(ctx)));

Console.WriteLine($"esprojects listening on 0.0.0.0:{port}  (data {dataDir}, engine {engineHost}:{enginePort}, token {token.Length} chars)");

app.Run();

// ---------------------------------------------------------------------------------------------
// helpers
// ---------------------------------------------------------------------------------------------

static string ResolveDataDir()
{
    string env = Environment.GetEnvironmentVariable("BOARD_DATA_DIR");

    return string.IsNullOrWhiteSpace(env) ? "/rt/appData/projects" : env.Trim();
}

/// <summary>
/// The port, from the estate's own registry file — the same source the other services read, so the port
/// is stated once. An env override exists for a dev run and for tests; it is not the deployed path.
/// </summary>
static int ResolvePort()
{
    if (int.TryParse(Environment.GetEnvironmentVariable("BOARD_PORT"), out int env) && env > 0)
        return env;

    // ⚠️ HARNESS_REGISTRY first: that is what a package sets, and what every other service reads. The
    // project board's own variable is a legacy alias, kept so an existing install does not go blind.
    string registry = Environment.GetEnvironmentVariable(HarnessIDs.ENV_REGISTRY)
                   ?? Environment.GetEnvironmentVariable(HarnessIDs.ENV_BOARD_REGISTRY)
                   ?? "/data/reg/LinuxRegistry.cfg";

    if (File.Exists(registry))
    {
        try
        {
            Configuration config = Configuration.Parser.ParseJson(File.ReadAllText(registry));

            foreach (ConfigPair pair in config.Pairs)
            {
                if (pair.Key == HarnessIDs.PROJECT_BOARD_SERVICE_PORT
                    && int.TryParse(pair.Value, out int port) && port > 0)
                {
                    return port;
                }
            }
        }
        catch (Exception exc)
        {
            Console.Error.WriteLine($"could not read the registry [{registry}]: {exc.Message}");
        }
    }

    return 59796;
}

/// <summary>
/// The bearer token. From the environment, else this service's own file, else generated once and written
/// `0600` — a first run that needs no ceremony, and never a default anyone could guess.
/// </summary>
static string ResolveToken(string dataDir)
{
    string env = Environment.GetEnvironmentVariable("BOARD_TOKEN");

    if (!string.IsNullOrWhiteSpace(env))
        return env.Trim();

    string file = Path.Combine(dataDir, "token");

    if (File.Exists(file))
    {
        string existing = File.ReadAllText(file).Trim();

        if (existing.Length > 0)
            return existing;
    }

    string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                          .Replace("+", string.Empty).Replace("/", string.Empty).TrimEnd('=');

    Directory.CreateDirectory(dataDir);
    File.WriteAllText(file, token);

    try
    {
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
    catch
    {
        // A filesystem without unix modes is not a reason to refuse to start; say nothing of the value.
    }

    return token;
}

BoardStore.Board Board(string slug) =>
    store.GetBoard(slug) ?? throw BoardStore.Refusal.NotFound($"no board [{slug}]");

/// <summary>
/// The roster for ONE engine — null when it cannot be asked.
///
/// ⚠️ Null, not empty: "unavailable" and "no agents" are different answers, and only one of them means
/// an assignment must be refused. An engine id this board does not know is a refusal, not an empty list.
/// </summary>
/// <summary>
/// ⚠️ The (tier, assignee) pair must agree WHENEVER IT IS CHANGED — a card labelled for design work cannot be
/// pinned to an agent the owner did not trust with it, and the refusal happens here so it is seen while the
/// person is still looking at the card rather than hours later when a launch fails. The launch and the burn
/// check the pair again because a MAP can change under an existing assignment.
/// </summary>
void RequireTierFits(string tier, string engineId, string agent, string what)
{
    if (string.IsNullOrWhiteSpace(tier) || string.IsNullOrWhiteSpace(agent))
        return;

    List<string> mapped = tiers.AgentsFor(tier, engineId).ToList();

    if (mapped.Count == 0)
        throw BoardStore.Refusal.Conflict(
            $"this card is labelled [{tier}], and no agent is mapped to that tier — add one on the Tiers "
            + $"panel before assigning [{agent}] ({what} was not saved).");

    if (!mapped.Any(a => string.Equals(a, agent, StringComparison.OrdinalIgnoreCase)))
        throw BoardStore.Refusal.Conflict(
            $"[{agent}] is not in the [{tier}] tier ({string.Join(", ", mapped)}), so this card cannot be "
            + $"assigned to it ({what} was not saved). Clear the assignee, move the card to another tier, or "
            + "add that agent on the Tiers panel.");
}

async Task<IReadOnlyCollection<string>> RosterOf(string engineId)
{
    string key = EngineKey(engineId);

    engines.Require(key);

    try
    {
        return await roster.IdsAsync(key);
    }
    catch (Exception exc)
    {
        Console.Error.WriteLine($"agent roster unavailable for engine [{key}]: {exc.Message}");

        return null;
    }
}

/// <summary>The engine a row names; blank means the one this service was started with.</summary>
static string EngineKey(string engineId) =>
    string.IsNullOrWhiteSpace(engineId) ? EngineDirectory.DefaultId : engineId.Trim().ToLowerInvariant();

object CardView(long id)
{
    BoardStore.Card card = store.GetCard(id);

    return new
    {
        card,
        categoryIds = store.CategoriesOf(id),
        links = store.LinksOf(id),
        attachments = store.AttachmentsOf(id),
        events = store.EventsOf(id)
    };
}

static string Actor(HttpContext ctx)
{
    string actor = ctx.Request.Headers["X-Board-Actor"].ToString();

    return string.IsNullOrWhiteSpace(actor) ? "unknown" : actor.Trim();
}

/// <summary>
/// Whether a request really came through the public edge. Trusted only from the edge's OWN address:
/// nginx sets X-Edge and never passes a client's through, but this service also answers on the LAN,
/// and a header alone would let anything on the LAN label its writes as having come from outside.
/// </summary>
static bool IsFromEdge(HttpContext ctx, System.Net.IPAddress edge) =>
    edge != null
    && ctx.Connection.RemoteIpAddress != null
    && ctx.Connection.RemoteIpAddress.Equals(edge)
    && ctx.Request.Headers.ContainsKey("X-Edge");

/// <summary>Whether a write arrived through the public edge — and only ever believed from the edge.</summary>
string Via(HttpContext ctx) => IsFromEdge(ctx, edgeAddress) ? "edge" : "lan";

static string IdempotencyKey(HttpContext ctx)
{
    string key = ctx.Request.Headers["Idempotency-Key"].ToString();

    return string.IsNullOrWhiteSpace(key) ? null : key.Trim();
}

static int Version(HttpContext ctx)
{
    string raw = ctx.Request.Headers["If-Match"].ToString().Trim().Trim('"');

    return int.TryParse(raw, out int version) ? version : 0;
}

static bool FixedTimeEquals(string a, string b) =>
    CryptographicOperations.FixedTimeEquals(
        System.Text.Encoding.UTF8.GetBytes(a ?? string.Empty),
        System.Text.Encoding.UTF8.GetBytes(b ?? string.Empty));

// ---- request bodies. PATCH carries the whole editable set on purpose: a card is small, and a partial
//      update that means "leave this alone" and one that means "clear this" are the same JSON. --------

record BoardCreate(string Slug, string Name, string Description);
record BoardUpdate(string Name, string Description);
record ColumnCreate(string Name);
record ColumnUpdate(string Name);
record ColumnMove(int Position);
record CategoryCreate(string Name, string Colour);
record CategoryUpdate(string Name, string Colour);
record CardCreate(long ColumnId, string Title, string Description, string DueDate,
                  string EngineId, string AssignedAgentId, string Tier, List<long> CategoryIds);
record CardUpdate(string Title, string Description, string DueDate, string EngineId, string AssignedAgentId,
                  string Tier, List<long> CategoryIds);
record TierMap(Dictionary<string, List<TierAgent>> Tiers);
record CardMove(long ColumnId, int? Position);
record NoteCreate(string Text);
record LaunchCard(string Mode, string AgentId);

// Burn down: the columns are chosen per burn because the boards in use do not share column names --
// a convention would silently burn the wrong set on the first board that names them differently.
record BurnStart(string OrchestratorAgentId, string EngineId, long[] PendingColumnIds, long[] DoneColumnIds, long? BlockedColumnId);

// An engine this board may call. `Enabled` is nullable so an add that says nothing means "on".
record EngineCreate(string Id, string Label, string Host, int Port, bool? Enabled, string Note);
record EngineEdit(string Label, string Host, int Port, bool? Enabled, string Note);

// Which agents a board may assign on ONE engine. An empty list clears the restriction.
record BoardAgents(string EngineId, List<string> AgentIds);
record LinkCreate(string Kind, string Target);
