using ES.KB.Api;
using ES.KB.Index;
using ES.KB.Llm;
using ES.KB.Media;
using ES.KB.Options;
using ES.KB.Repo;

static bool Truthy(string? s) =>
    s is not null && s.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";

var builder = WebApplication.CreateBuilder(args);

// Configuration: appsettings.json on the box, environment overrides in the unit.
var kbOptions = new KbOptions();
builder.Configuration.GetSection("Kb").Bind(kbOptions);
// The estate's services carry their settings as flat environment variables, so accept
// those too — the unit can then set the tiers without a JSON file on the box.
kbOptions.Root = builder.Configuration["KB_ROOT"] ?? kbOptions.Root;
kbOptions.EmbedUrl = builder.Configuration["KB_EMBED_URL"] ?? kbOptions.EmbedUrl;
kbOptions.EmbedModel = builder.Configuration["KB_EMBED_MODEL"] ?? kbOptions.EmbedModel;
kbOptions.LlmProxyHost = builder.Configuration["KB_LLM_PROXY_HOST"] ?? kbOptions.LlmProxyHost;
if (int.TryParse(builder.Configuration["KB_LLM_PROXY_PORT"], out var proxyPort))
    kbOptions.LlmProxyPort = proxyPort;

// Tiers, in preference order: KB_ASK_CONNECTIONS is a comma-separated list (the free
// EVO first, then the OpenRouter models). KB_ASK_CONNECTION stays supported for a box
// configured the old way.
var tierList = builder.Configuration["KB_ASK_CONNECTIONS"];
if (!string.IsNullOrWhiteSpace(tierList))
    kbOptions.AskConnectionIds = tierList
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToList();
kbOptions.AskConnectionId = builder.Configuration["KB_ASK_CONNECTION"] ?? kbOptions.AskConnectionId;

if (int.TryParse(builder.Configuration["KB_ASK_TIMEOUT"], out var askTimeout))
    kbOptions.AskTimeoutSeconds = askTimeout;
if (int.TryParse(builder.Configuration["KB_ASK_BREAKER_SECONDS"], out var breaker))
    kbOptions.BreakerSeconds = breaker;

// The per-leg budgets. These were code defaults only, which put the ladder's arithmetic in
// two places — and the two places disagreed: the whole walk was capped BELOW the sum of its
// own legs (three legs of 260+120+120 s under a 240 s total), so a slow primary consumed the
// entire budget and the later rungs were never reached. The whole point of ordering free
// before paid is that the later rungs GET a turn, so the walk must outlast their sum, and
// setting that up needs these knobs next to the order in the unit.
if (int.TryParse(builder.Configuration["KB_ASK_PRIMARY_TIMEOUT"], out var primaryBudget))
    kbOptions.AskPrimaryTimeoutSeconds = primaryBudget;
if (int.TryParse(builder.Configuration["KB_ASK_FALLBACK_TIMEOUT"], out var fallbackBudget))
    kbOptions.AskFallbackTimeoutSeconds = fallbackBudget;

// The image cap. Bound from the unit like everything else, because the edge's body limit has
// to be kept larger than it and the two only stay in step if they are set in one place.
if (int.TryParse(builder.Configuration["KB_MEDIA_MAX_BYTES"], out var mediaCap))
    kbOptions.MaxMediaBytes = mediaCap;

// Images are RESIZED on the way in, and described by a vision model afterwards. Both numbers
// live here so the deployment shows them together; see the Images section of the KB page.
if (int.TryParse(builder.Configuration["KB_MEDIA_MAX_DIMENSION"], out var mediaDim))
    kbOptions.MaxMediaDimension = mediaDim;
kbOptions.VisionConnectionId =
    builder.Configuration["KB_VISION_CONNECTION"] ?? kbOptions.VisionConnectionId;
if (int.TryParse(builder.Configuration["KB_VISION_TIMEOUT"], out var visionTimeout))
    kbOptions.VisionTimeoutSeconds = visionTimeout;

kbOptions.WriteEnabled = Truthy(builder.Configuration["KB_WRITE_ENABLED"]) || kbOptions.WriteEnabled;
kbOptions.RefusePublicEdge =
    Truthy(builder.Configuration["KB_WRITE_REFUSE_PUBLIC_EDGE"]) || kbOptions.RefusePublicEdge;

builder.Services.AddSingleton(kbOptions);
// Where /ask points — the proxy address and the connection ladder, editable at runtime from either UI.
builder.Services.AddSingleton(new ES.KB.Options.KbAskSettings(kbOptions));
builder.Services.AddSingleton(new SqliteKbIndex(kbOptions.DatabasePath));
builder.Services.AddHttpClient();
builder.Services.AddSingleton(sp => new EmbedClient(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(), kbOptions));
builder.Services.AddSingleton(new KbGit(kbOptions.Root));
builder.Services.AddSingleton<KbIndexer>();
builder.Services.AddSingleton<KbWriteService>();
// Images: bytes on disk under media/, committed to the same git the documents are.
builder.Services.AddSingleton<KbMediaService>();
// The vision model that writes an image's description, and the sweep that retries until it has.
builder.Services.AddSingleton<KbVisionDescriber>();
builder.Services.AddSingleton<KbDescriptionSweep>();
builder.Services.AddSingleton<LlmProxyAskClient>();
// Resolves connection ids to the models the proxy records for them. Registered as a
// singleton because it caches that mapping; see LlmConnectionMap for why it is read from
// the proxy instead of written down here.
builder.Services.AddSingleton<LlmConnectionMap>();

// Blazor Server: the UI is interactive-server, so the browser talks to the process over
// a SignalR circuit. That means whatever fronts this app must forward WebSocket
// upgrades (the nginx vhost on the front-door host does; see the deployment notes).
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();

// `dotnet ES.KB.dll index ...` — the indexer as a command rather than a web request.
// It runs BEFORE the missing-index guard below, because a full rebuild is exactly how
// you create the index that guard is complaining about.
if (args.Length > 0 && string.Equals(args[0], "index", StringComparison.OrdinalIgnoreCase))
    return await ES.KB.Cli.IndexCommand.RunAsync(args, app.Services);

// `dotnet ES.KB.dll describe ...` — write descriptions for images that are owed one. Also before
// the guard: describing needs the corpus and the model, not the index.
if (args.Length > 0 && string.Equals(args[0], "describe", StringComparison.OrdinalIgnoreCase))
    return await ES.KB.Cli.DescribeCommand.RunAsync(args, app.Services);

// Refuse to start against a missing index rather than serving an empty knowledge base
// that looks healthy. The Python service has the same guard and it has saved a silent
// outage more than once.
if (!File.Exists(kbOptions.DatabasePath))
    throw new InvalidOperationException(
        $"no index at {kbOptions.DatabasePath} - run the indexer first");

// the retrieval API, kept compatible with the Python service
app.MapKbApi(kbOptions);
// the write path and the history reads
app.MapKbWriteApi(kbOptions, app.Services.GetRequiredService<KbWriteService>());
// images: /media/... on the way out, /api/media on the way in
app.MapKbMediaApi(kbOptions, app.Services.GetRequiredService<KbMediaService>(),
                  app.Services.GetRequiredService<KbWriteService>(),
                  app.Services.GetRequiredService<KbVisionDescriber>());
// The UI
app.UseStaticFiles();       // wwwroot: app.css
app.UseAntiforgery();        // Blazor's interactive endpoints carry antiforgery metadata
app.MapRazorComponents<ES.KB.Components.App>().AddInteractiveServerRenderMode();

// ask-connections below are proxy connection IDS, not model names — they are resolved to
// models on demand by LlmConnectionMap, which logs the mapping whenever it changes.
app.Logger.LogInformation(
    "ES.KB starting: root={Root} index={Db} proxy={Host}:{Port} ask-connections={Tiers} writes={Writes}",
    kbOptions.Root, kbOptions.DatabasePath, kbOptions.LlmProxyHost, kbOptions.LlmProxyPort,
    string.Join(" -> ", kbOptions.AskConnectionIds.Count > 0
        ? kbOptions.AskConnectionIds
        : new List<string> { kbOptions.AskConnectionId }),
    kbOptions.WriteEnabled ? "ON" : "off");

// The estate's standing rule — all free options before a paid one — reported at startup from what
// the proxy's connections actually DECLARE.
//
// It is a CHECK, not a reorder. The ladder is the operator's order, and silently reshuffling calls
// that cost money would be a surprise; what this does is make a wrong order impossible to miss and
// say how much of the ladder it could not judge. The rule was broken before (paid ahead of free)
// and nothing anywhere said so.
try
{
    var connectionMap = app.Services.GetRequiredService<ES.KB.Llm.LlmConnectionMap>();

    var ladder = connectionMap.TiersAsync(kbOptions.AskConnectionIds.Count > 0
        ? kbOptions.AskConnectionIds
        : new List<string> { kbOptions.AskConnectionId }).GetAwaiter().GetResult();

    foreach (var problem in ES.KB.Llm.LlmConnectionMap.FreeAfterPaid(ladder))
        app.Logger.LogError("Ask ladder breaks the free-before-paid rule: {Problem}", problem);

    var unpriced = ES.KB.Llm.LlmConnectionMap.Unpriced(ladder);

    if (unpriced.Count > 0)
    {
        app.Logger.LogWarning(
            "{Count} of {Total} rung(s) have no DECLARED price, so free-before-paid could not be checked for them: {Rungs}",
            unpriced.Count, ladder.Count, string.Join(", ", unpriced.Select(t => t.Name)));
    }
}
catch (Exception exc)
{
    // A check that cannot run must not stop the service: the ladder still works, it is only
    // unverified.
    app.Logger.LogWarning("Could not check the ask ladder at startup: {Reason}", exc.Message);
}

app.Run();
return 0;   // the web host runs until it is stopped; the index command above returns its own code
