using ES.Vault;
using Fe.Core;
using Fe.Core.Interfaces.Logging;
using Fe.Core.Interfaces.S3;
using Fe.Linux;
using Fe.S3Client;
using Microsoft.AspNetCore.Http.Features;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// ⚠️ FeCore's components must be registered before ANYTHING logs, and every exercising service does
// this first. Without it the first Logging.Error throws `Failed to load logger` and takes the process
// with it — and the S3 client logs on every failure, so the service would die at start-up instead of
// staying up and reporting that the store refused. Found exactly that way: it core-dumped on first
// start with the store sitting there perfectly healthy.
ClassRegistration.RegisterLinuxComponents();

#if DEBUG
Logging.Level = LoggingLevel.Debug;
#else
Logging.Level = LoggingLevel.Error;
#endif

// ---------------------------------------------------------------------------------------------
// The document vault: file a document, open it, remove it to the trash, and prove the store still
// holds what was filed.
//
// ⚠️ It has NO login of its own. The estate's Nginx gate authenticates (`.htpasswd-vault`, one line
// per user) and sets the identity header; this service refuses anything without one. The bind and
// the firewall are therefore load-bearing rather than defence in depth, because a header costs
// nothing to forge over a raw connection.
//
// ⚠️ The three things that make this a RECORDS store rather than a file drop, and each of them is
// deliberately the conservative choice: a name already in use becomes a new VERSION instead of
// overwriting the old document; removal MOVES the object to `_trash/` instead of deleting it; and
// every document is hashed at intake, so `/verify` can prove the bytes are still the bytes filed.
// ---------------------------------------------------------------------------------------------

VaultOptions vault = VaultOptions.Load();

Page.Brand = vault.Brand;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss ";
});

// ⚠️ Kestrel refuses a body over ~28.6 MB BEFORE a handler runs, so raising the limit only in the
// handler would refuse a large document with a framework error that names no limit of ours. The
// gate's own body limit sits above both.
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = vault.MaxUploadBytes);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = vault.MaxUploadBytes);

var app = builder.Build();

IS3Client store = S3ClientFactory.GetClient(vault.Store);

if (store is null)
{
    // ⚠️ The factory answers null when it cannot build a client — an empty credential throws inside
    // the AWS SDK, and it swallows that into a log line. Left unchecked, a null store becomes a
    // null-reference on the first request, which names nothing. Say the reason here, where it is
    // still known, and let systemd's Restart handle a store that is merely down.
    Console.Error.WriteLine(
        $"ES.Vault cannot start: no S3 client for {vault.Store.ServiceURL}. The usual cause is an "
        + "unreadable or incomplete ~/.secrets/objectstore.env (S3_ACCESS_KEY, S3_SECRET_KEY).");

    return 1;
}

CatalogStore catalog = new CatalogStore(store, vault.Bucket, vault.CatalogKey);

// The folders that exist. Data, not code: this bucket's filing scheme belongs to whoever runs it.
FolderStore folders = new FolderStore(store, vault.Bucket, vault.FoldersKey, vault.DefaultFolders);

// One token per PROCESS, minted at start-up and rendered into every form.
//
// ⚠️ It is the CSRF defence a form needs and a JSON API gets from a custom header: a cross-site HTML
// form cannot read this page, so it cannot know the token. The cost is that a restart invalidates a
// form already open in a browser — which answers 403 and says to reload, rather than acting on it.
string csrf = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));

// ------------------------------------------------ who is asking

app.Use(async (ctx, next) =>
{
    string actor = ctx.Request.Headers[vault.UserHeader].ToString().Trim();

    if (actor.Length == 0)
    {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        ctx.Response.ContentType = "text/html; charset=utf-8";

        await ctx.Response.WriteAsync(Page.Refusal(
            "Not signed in",
            "This vault is served through the estate's gate, which is what supplies your identity. "
            + "Open it from the homelab portal or its https:// address rather than by the service's "
            + "own port."));

        return;
    }

    ctx.Items["actor"] = actor;

    await next();
});

// ------------------------------------------------ is this a form we rendered

app.Use(async (ctx, next) =>
{
    if (HttpMethods.IsPost(ctx.Request.Method))
    {
        // ⚠️ A JSON client cannot carry the CSRF token the browser got with the page, and does not
        // need one: the token defends against a cross-site FORM, and a form cannot set a custom
        // header. So `X-Vault-Api: 1` takes the JSON path, and everything else must arrive as a form
        // with the token. The identity header is still required for both.
        if (string.Equals(ctx.Request.Headers["X-Vault-Api"].ToString(), "1", StringComparison.Ordinal))
        {
            await next();
            return;
        }

        if (!ctx.Request.HasFormContentType)
        {
            await Refuse(ctx, "Unsupported request", "That request did not arrive as a form.");
            return;
        }

        IFormCollection form = await ctx.Request.ReadFormAsync();

        string sent = form["_token"].ToString();

        bool tokenOk = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(sent), Encoding.UTF8.GetBytes(csrf));

        // A browser sends Origin on a cross-site POST and cannot be made to omit it; a command-line
        // client sends none, and needs no protection from a browser it is not.
        string origin = ctx.Request.Headers.Origin.ToString();

        bool originOk = origin.Length == 0 || origin.Contains(ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase);

        if (!tokenOk || !originOk)
        {
            await Refuse(ctx, "That page had expired",
                "This form was not the one this service rendered — reload the vault and try again.");
            return;
        }
    }

    await next();
});

// ------------------------------------------------ the page

app.MapGet("/", (HttpContext ctx) =>
{
    IList<S3ObjectInfo> objects = store.ListObjects(vault.Bucket)
        .Where(o => vault.Showable(o.Key))
        .ToList();

    return Results.Content(
        Page.List(vault, Actor(ctx), objects, catalog.Load(), folders.Load(),
                  ctx.Request.Query["notice"].ToString(), ctx.Request.Query["bad"] == "1",
                  csrf, vault.Bucket),
        "text/html; charset=utf-8");
});

// ------------------------------------------------ file a document

app.MapPost("/upload", async (HttpContext ctx) =>
{
    IFormCollection form = await ctx.Request.ReadFormAsync();
    IFormFile file = form.Files["file"];

    if (file is null || file.Length == 0)
        return Back("No file was chosen.", bad: true);

    if (file.Length > vault.MaxUploadBytes)
        return Back($"That file is {Page.Human(file.Length)} and the cap is {Page.Human(vault.MaxUploadBytes)}. Nothing was stored.", bad: true);

    string category = form["category"].ToString().Trim();

    if (!folders.Load().Has(category))
        return Back("Pick one of the folders listed — the vault files into a folder, not free text.", bad: true);

    string title = form["title"].ToString().Trim();

    if (title.Length == 0)
        title = Path.GetFileNameWithoutExtension(file.FileName);

    DateOnly docDate = DocumentKey.Date(form["docdate"].ToString(), out bool dateOk);

    // ⚠️ Copied to a temporary file first, hashing as it goes. The hash must describe the bytes that
    // are actually stored, and the catalog entry must not be written until the put has succeeded —
    // a catalog that claims a document the bucket never received is worse than no catalog.
    string temp = Path.Combine(Path.GetTempPath(), "vault-up-" + Guid.NewGuid().ToString("N"));
    string sha256;
    long bytes;

    try
    {
        using (FileStream sink = File.Create(temp))
        using (IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        using (Stream source = file.OpenReadStream())
        {
            byte[] buffer = new byte[81920];
            int read;

            while ((read = await source.ReadAsync(buffer)) > 0)
            {
                sink.Write(buffer, 0, read);
                hash.AppendData(buffer, 0, read);
            }

            sink.Flush();

            bytes = sink.Length;
            sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }

        // A name in use is never overwritten: the new file becomes __v2, __v3, … beside the original.
        HashSet<string> existing = new HashSet<string>(
            store.ListObjects(vault.Bucket).Select(o => o.Key), StringComparer.Ordinal);

        string key = "";
        int version = 0;

        for (int attempt = 1; attempt <= 99 && key.Length == 0; attempt++)
        {
            string candidate = DocumentKey.Build(category, docDate, title, DocumentKey.Extension(file.FileName), attempt);

            if (!existing.Contains(candidate))
            {
                key = candidate;
                version = attempt;
            }
        }

        if (key.Length == 0)
            return Back($"There are already 99 versions filed under “{DocumentKey.Slug(title)}”. Rename it.", bad: true);

        using (FileStream source = File.OpenRead(temp))
        {
            S3Result put = store.Put(key, vault.Bucket, source, file.ContentType);

            if (!put.Ok)
                return Back($"Could not store {key}: {put.Message}", bad: true);
        }

        bool recorded = catalog.Change(c =>
        {
            c.Entries.RemoveAll(e => string.Equals(e.Key, key, StringComparison.Ordinal));
            c.Entries.Add(new CatalogEntry
            {
                Key = key,
                Sha256 = sha256,
                Bytes = bytes,
                ContentType = file.ContentType ?? "",
                SourceName = Path.GetFileName(file.FileName),
                Category = category,
                DocDate = docDate.ToString("yyyy-MM-dd"),
                UploadedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                UploadedBy = Actor(ctx),
            });
        }, out string catalogFailure);

        string versionNote = version > 1 ? $" as version {version} — the earlier file is untouched" : "", dateNote = dateOk ? "" : " (no date given, so today was used)";

        return recorded
            ? Back($"Filed {key} ({Page.Human(bytes)}, sha256 {sha256.Substring(0, 12)}…){versionNote}{dateNote}.")
            : Back($"Stored {key}, but the catalog could not be updated ({catalogFailure}) — run Verify.", bad: true);
    }
    finally
    {
        try { File.Delete(temp); } catch (Exception) { /* a stale temp file is not worth an exception */ }
    }
});

// ------------------------------------------------ take something out

app.MapGet("/download", (HttpContext ctx) =>
{
    string key = ctx.Request.Query["key"].ToString();

    if (string.IsNullOrWhiteSpace(key) || !vault.Showable(key))
        return Results.Content(Page.Refusal("Nothing to fetch", "That is not a document in this bucket."),
                               "text/html; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);

    // ⚠️ Fetched to a TEMP FILE before a single byte of response is written. A store that refuses
    // halfway through a streamed body cannot become an error page — the status line is already gone
    // — so the operator would get a truncated download that looks like a corrupt document.
    string temp = Path.Combine(Path.GetTempPath(), "vault-" + Guid.NewGuid().ToString("N"));

    try
    {
        using (FileStream sink = File.Create(temp))
        {
            S3Result fetched = store.Get(key, vault.Bucket, sink);

            if (!fetched.Ok)
                return Results.Content(Page.Refusal("Could not fetch that document", fetched.Message),
                                       "text/html; charset=utf-8", statusCode: StatusCodes.Status502BadGateway);
        }

        return Results.File(temp,
            contentType: "application/octet-stream",
            fileDownloadName: SafeFileName(key),
            enableRangeProcessing: false);
    }
    finally
    {
        // The response streams the file after this returns, so it is cleaned up by the next start
        // rather than here; a leaked temp file is better than a truncated document.
        _ = Cleanup(temp);
    }
});

// ------------------------------------------------ remove something (to the trash)

app.MapPost("/delete", async (HttpContext ctx) =>
{
    IFormCollection form = await ctx.Request.ReadFormAsync();
    string key = form["key"].ToString();

    if (string.IsNullOrWhiteSpace(key) || !vault.Showable(key))
        return Back("That is not a document in this bucket.", bad: true);

    HashSet<string> existing = new HashSet<string>(
        store.ListObjects(vault.Bucket).Select(o => o.Key), StringComparer.Ordinal);

    if (!existing.Contains(key))
        return Back($"{key} is not in the vault any more.", bad: true);

    string trashKey = vault.TrashKey(key);

    if (existing.Contains(trashKey))
        return Back($"There is already a removed copy at {trashKey}; nothing was moved.", bad: true);

    // ⚠️ Copy, THEN delete — never the other way round. A delete that succeeds before the copy is a
    // document destroyed by a button that promised a move; this ordering can only ever leave a
    // duplicate, which the trash list shows and a person can clean up.
    string temp = Path.Combine(Path.GetTempPath(), "vault-del-" + Guid.NewGuid().ToString("N"));

    try
    {
        using (FileStream sink = File.Create(temp))
        {
            S3Result fetched = store.Get(key, vault.Bucket, sink);

            if (!fetched.Ok)
                return Back($"Could not read {key} to remove it: {fetched.Message}", bad: true);
        }

        using (FileStream source = File.OpenRead(temp))
        {
            S3Result moved = store.Put(trashKey, vault.Bucket, source, "application/octet-stream");

            if (!moved.Ok)
                return Back($"Could not move {key} to the trash: {moved.Message}", bad: true);
        }

        S3Result removed = store.Delete(key, vault.Bucket);

        if (!removed.Ok)
            return Back($"Copied {key} to the trash but could not remove the original: {removed.Message}", bad: true);

        bool recorded = catalog.Change(c => c.Entries.RemoveAll(e => string.Equals(e.Key, key, StringComparison.Ordinal)),
                                       out string catalogFailure);

        return recorded
            ? Back($"Moved {key} to the trash. It can be restored from there.")
            : Back($"Moved {key} to the trash, but the catalog could not be updated ({catalogFailure}) — run Verify.", bad: true);
    }
    finally
    {
        try { File.Delete(temp); } catch (Exception) { /* a stale temp file is not worth an exception */ }
    }
});

// ------------------------------------------------ the bucket as the store sees it

// NOTE: NOT filtered by Showable -- this page's whole job is to show the _-prefixed bookkeeping, the
// trash and the catalog beside the documents, so "am I seeing everything?" has an answer in the UI.
app.MapGet("/store", (HttpContext ctx) =>
{
    IList<S3ObjectInfo> everything = store.ListObjects(vault.Bucket);

    return Results.Content(
        Page.Store(Actor(ctx), everything, catalog.Load(), vault.Bucket),
        "text/html; charset=utf-8");
});

// ------------------------------------------------ the trash, and putting something back

app.MapGet("/trash", (HttpContext ctx) =>
{
    IList<S3ObjectInfo> trash = store.ListObjects(vault.Bucket)
        .Where(o => o.Key.StartsWith(VaultOptions.TrashPrefix, StringComparison.Ordinal))
        .ToList();

    return Results.Content(
        Page.Trash(Actor(ctx), trash, ctx.Request.Query["notice"].ToString(),
                   ctx.Request.Query["bad"] == "1", csrf, vault.Bucket),
        "text/html; charset=utf-8");
});

app.MapPost("/restore", async (HttpContext ctx) =>
{
    IFormCollection form = await ctx.Request.ReadFormAsync();
    string key = form["key"].ToString();

    if (string.IsNullOrWhiteSpace(key) || !vault.IsTrash(key))
        return TrashBack("That is not a document in the trash.", bad: true);

    string liveKey = vault.LiveKey(key);

    // A restore never overwrites: if the name has been re-used since, the file stays in the trash
    // and the reason is shown, rather than quietly replacing a document that was filed after it.
    HashSet<string> existing = new HashSet<string>(
        store.ListObjects(vault.Bucket).Select(o => o.Key), StringComparer.Ordinal);

    if (!existing.Contains(key))
        return TrashBack($"{key} is not in the trash any more.", bad: true);

    if (existing.Contains(liveKey))
        return TrashBack($"{liveKey} already exists in the vault, so {key} was left in the trash. Rename or remove the live one first.", bad: true);

    string temp = Path.Combine(Path.GetTempPath(), "vault-res-" + Guid.NewGuid().ToString("N"));
    string sha256;
    long bytes;

    try
    {
        using (FileStream sink = File.Create(temp))
        {
            S3Result fetched = store.Get(key, vault.Bucket, sink);

            if (!fetched.Ok)
                return TrashBack($"Could not read {key}: {fetched.Message}", bad: true);
        }

        using (IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        using (FileStream source = File.OpenRead(temp))
        {
            byte[] buffer = new byte[81920];
            int read;

            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                hash.AppendData(buffer, 0, read);

            bytes = source.Length;
            sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }

        using (FileStream source = File.OpenRead(temp))
        {
            S3Result moved = store.Put(liveKey, vault.Bucket, source, ContentTypeOf(liveKey));

            if (!moved.Ok)
                return TrashBack($"Could not restore {liveKey}: {moved.Message}", bad: true);
        }

        S3Result removed = store.Delete(key, vault.Bucket);

        if (!removed.Ok)
            return TrashBack($"Restored {liveKey} but could not clear the trash copy: {removed.Message}", bad: true);

        bool recorded = catalog.Change(c =>
        {
            c.Entries.RemoveAll(e => string.Equals(e.Key, liveKey, StringComparison.Ordinal));
            c.Entries.Add(new CatalogEntry
            {
                Key = liveKey,
                Sha256 = sha256,
                Bytes = bytes,
                ContentType = ContentTypeOf(liveKey),
                SourceName = DocumentKey.NameOf(liveKey),
                Category = DocumentKey.CategoryOf(liveKey),
                DocDate = DatePartOf(liveKey),
                UploadedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                UploadedBy = Actor(ctx),
            });
        }, out string catalogFailure);

        return recorded
            ? Back($"Restored {liveKey}.")
            : Back($"Restored {liveKey}, but the catalog could not be updated ({catalogFailure}) — run Verify.", bad: true);
    }
    finally
    {
        try { File.Delete(temp); } catch (Exception) { /* a stale temp file is not worth an exception */ }
    }
});

// ------------------------------------------------ is the store still holding what was filed

app.MapGet("/verify", (HttpContext ctx) =>
{
    List<VerifyRow> rows = Verify(out long bytesRead);
    Catalog recorded = catalog.Load();

    return Results.Content(
        Page.Verification(Actor(ctx), rows, recorded.Entries.Count, vault.Bucket, bytesRead),
        "text/html; charset=utf-8");
});

// ------------------------------------------------ the same check, for a machine

// ⚠️ A scheduled checker reads THIS, not the HTML page. Scraping a rendered
// page for a status is how a cosmetic change to a sentence silently turns an alert off.
app.MapGet("/verify.json", (HttpContext ctx) =>
{
    List<VerifyRow> rows = Verify(out long bytesRead);
    Catalog recorded = catalog.Load();

    return Results.Json(new
    {
        status = rows.All(r => r.Ok) ? "ok" : "attention",
        bucket = vault.Bucket,
        checked_at_utc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
        documents = rows.Count,
        matching = rows.Count(r => r.Ok),
        catalog_entries = recorded.Entries.Count,
        bytes_read = bytesRead,
        failures = rows.Where(r => !r.Ok)
                       .Select(r => new { key = r.Key, outcome = r.Outcome, detail = r.Detail }),
    });
});

// ------------------------------------------------ is it working

app.MapGet("/health", (HttpContext ctx) =>
{
    IList<S3ObjectInfo> objects = store.ListObjects(vault.Bucket);
    Catalog recorded = catalog.Load();

    return Results.Json(new
    {
        status = "ok",
        bucket = vault.Bucket,
        store = vault.Store.ServiceURL,
        documents = objects.Count(o => vault.Showable(o.Key)),
        bytes = objects.Where(o => vault.Showable(o.Key)).Sum(o => o.Size),
        trash = objects.Count(o => vault.IsTrash(o.Key)),
        catalog_entries = recorded.Entries.Count,
        max_upload_bytes = vault.MaxUploadBytes,
        signed_in = Actor(ctx),
    });
});

app.Logger.LogInformation(
    "ES.Vault starting: bucket={Bucket} store={Store} bind={Bind} max-upload={Max}",
    vault.Bucket, vault.Store.ServiceURL,
    string.Join(" ", app.Urls), Page.Human(vault.MaxUploadBytes));

// ------------------------------------------------ folders: the filing scheme, as data

IResult FolderBack(string notice, bool bad = false)
    => Results.Redirect($"/folders?notice={Uri.EscapeDataString(notice)}{(bad ? "&bad=1" : "")}");

/// <summary>
/// The fields of a request that may arrive as a form (the page) or as JSON (a client sending
/// `X-Vault-Api: 1`, which the CSRF gate lets through because a cross-site form cannot set a header).
/// </summary>
async Task<Dictionary<string, string>> Fields(HttpContext ctx)
{
    Dictionary<string, string> fields = new(StringComparer.Ordinal);

    if (ctx.Request.HasFormContentType)
    {
        IFormCollection form = await ctx.Request.ReadFormAsync();

        foreach (string key in form.Keys)
            fields[key] = form[key].ToString();

        return fields;
    }

    try
    {
        using JsonDocument document = await JsonDocument.ParseAsync(ctx.Request.Body);

        if (document.RootElement.ValueKind == JsonValueKind.Object)
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
                fields[property.Name] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString() ?? ""
                    : property.Value.ToString();
    }
    catch (JsonException)
    {
        // Left empty: the endpoint reports what it needs, which is more useful than a parser error.
    }

    return fields;
}

app.MapGet("/folders", (HttpContext ctx) =>
    Results.Content(
        Page.FolderAdmin(vault, Actor(ctx), folders.Load(),
                         ctx.Request.Query["notice"].ToString(), ctx.Request.Query["bad"] == "1",
                         csrf, vault.Bucket),
        "text/html; charset=utf-8"));

app.MapPost("/folders/create", async (HttpContext ctx) =>
{
    Dictionary<string, string> fields = await Fields(ctx);

    string path = (fields.GetValueOrDefault("path") ?? "").Trim().Trim('/').ToLowerInvariant();
    string label = (fields.GetValueOrDefault("label") ?? "").Trim();

    if (!Folders.IsValidPath(path, out string why))
        return FolderBack(why, bad: true);

    FolderSet current = folders.Load();

    if (current.Has(path))
        return FolderBack($"'{path}' already exists.", bad: true);

    if (!folders.Change(set => set.Folders.Add(new FolderEntry
        {
            Path = path,
            Label = label.Length == 0 ? Folders.LabelFrom(path) : label,
        }), out string failure))
    {
        return FolderBack($"The folder could not be saved: {failure}", bad: true);
    }

    return FolderBack($"Created {path}.");
});

app.MapPost("/folders/remove", async (HttpContext ctx) =>
{
    Dictionary<string, string> fields = await Fields(ctx);

    string path = (fields.GetValueOrDefault("path") ?? "").Trim().Trim('/').ToLowerInvariant();
    string confirm = (fields.GetValueOrDefault("confirm") ?? "").Trim();

    // Destructive actions ask for the name to be typed, never a yes/no: a click must not be able to
    // remove a folder somebody wandered onto.
    if (!string.Equals(confirm, path, StringComparison.Ordinal))
        return FolderBack("Type the folder path exactly to confirm removing it.", bad: true);

    FolderSet current = folders.Load();

    if (!current.Has(path))
        return FolderBack("There is no such folder.", bad: true);

    if (current.HasChildren(path))
        return FolderBack($"{path} contains other folders — remove those first.", bad: true);

    // ⚠️ Two independent refusals, because a folder is a promise about where records live. The
    // catalog is what the vault believes; the bucket is what it actually holds. Either one having a
    // document under this path means the folder stays, whatever the click said.
    int catalogued = catalog.Load().Entries.Count(
        e => e.Key.StartsWith(path + "/", StringComparison.Ordinal));

    if (catalogued > 0)
        return FolderBack($"{path} still holds {catalogued} document(s). Remove or move them first.", bad: true);

    bool stored = store.ListObjects(vault.Bucket)
        .Any(o => o.Key.StartsWith(path + "/", StringComparison.Ordinal));

    if (stored)
        return FolderBack($"{path} still holds objects in the store, even though the catalog does not list them — run /verify before removing it.", bad: true);

    if (!folders.Change(set => set.Folders.RemoveAll(f => string.Equals(f.Path, path, StringComparison.Ordinal)),
                        out string failure))
    {
        return FolderBack($"The folder could not be removed: {failure}", bad: true);
    }

    return FolderBack($"Removed {path}. The documents that were never there are still there.");
});

app.Run();
return 0;

// ------------------------------------------------ helpers

string Actor(HttpContext ctx) => ctx.Items["actor"]?.ToString() ?? "";

/// <summary>
/// Re-read every live object and compare it with the catalog. ONE implementation, because the page
/// and the JSON the checker reads must never disagree about whether the vault is intact.
/// </summary>
List<VerifyRow> Verify(out long bytesRead)
{
    Catalog recorded = catalog.Load();

    // ⚠️ Keys starting with an underscore are the store's bookkeeping and this vault's own catalog;
    // verifying them would report the catalog as a document with no entry, every time.
    IList<S3ObjectInfo> objects = store.ListObjects(vault.Bucket)
        .Where(o => vault.Showable(o.Key))
        .ToList();

    List<VerifyRow> rows = new List<VerifyRow>();
    bytesRead = 0;

    foreach (S3ObjectInfo o in objects)
    {
        CatalogEntry entry = recorded.Find(o.Key);

        using HashSink sink = new HashSink();

        S3Result fetched = store.Get(o.Key, vault.Bucket, sink);

        if (!fetched.Ok)
        {
            rows.Add(new VerifyRow(o.Key, "unreadable", false, fetched.Message));
            continue;
        }

        bytesRead += sink.Bytes;

        string digest = sink.Digest();

        if (entry is null)
            rows.Add(new VerifyRow(o.Key, "not in the catalog", false,
                "stored, but the catalog has no hash for it — file it again or rebuild the entry"));
        else if (!string.Equals(entry.Sha256, digest, StringComparison.OrdinalIgnoreCase))
            rows.Add(new VerifyRow(o.Key, "HASH MISMATCH", false,
                $"catalog {Short(entry.Sha256)} · store {Short(digest)}"));
        else if (entry.Bytes != sink.Bytes)
            rows.Add(new VerifyRow(o.Key, "size mismatch", false,
                $"catalog {entry.Bytes:N0} bytes · store {sink.Bytes:N0} bytes"));
        else
            rows.Add(new VerifyRow(o.Key, "match", true, Short(digest)));
    }

    foreach (CatalogEntry entry in recorded.Entries)
        if (!objects.Any(o => string.Equals(o.Key, entry.Key, StringComparison.Ordinal)))
            rows.Add(new VerifyRow(entry.Key, "MISSING FROM THE BUCKET", false,
                $"catalogued ({Short(entry.Sha256)}) on {entry.UploadedUtc} but not in the store"));

    return rows;
}

/// <summary>Back to the list with a sentence, so the result of an action is on the page it acted on.</summary>
IResult Back(string notice, bool bad = false)
    => Results.Redirect($"/?notice={Uri.EscapeDataString(notice)}{(bad ? "&bad=1" : "")}");

/// <summary>The same, for an action taken on the trash page.</summary>
IResult TrashBack(string notice, bool bad = false)
    => Results.Redirect($"/trash?notice={Uri.EscapeDataString(notice)}{(bad ? "&bad=1" : "")}");

async Task Refuse(HttpContext ctx, string title, string detail)
{
    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
    ctx.Response.ContentType = "text/html; charset=utf-8";

    await ctx.Response.WriteAsync(Page.Refusal(title, detail));
}

static string Short(string digest)
    => string.IsNullOrEmpty(digest) ? "—" : (digest.Length > 16 ? digest.Substring(0, 16) + "…" : digest);

/// <summary>The `yyyy-MM-dd` the key was filed under, or empty for a key that predates the scheme.</summary>
static string DatePartOf(string key)
{
    string name = DocumentKey.NameOf(key);
    int split = name.IndexOf("__", StringComparison.Ordinal);

    return split == 10 ? name.Substring(0, 10) : "";
}

/// <summary>A content type by extension. The store already knows these; a restore does not.</summary>
static string ContentTypeOf(string key)
{
    switch (Path.GetExtension(key ?? string.Empty).ToLowerInvariant())
    {
        case ".pdf": return "application/pdf";
        case ".txt": return "text/plain";
        case ".md": return "text/markdown";
        case ".csv": return "text/csv";
        case ".json": return "application/json";
        case ".png": return "image/png";
        case ".jpg":
        case ".jpeg": return "image/jpeg";
        case ".docx": return "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
        case ".xlsx": return "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
        default: return "application/octet-stream";
    }
}

/// <summary>⚠️ A header value: a quote or a newline in a filename would let it inject the header.</summary>
static string SafeFileName(string key)
{
    string name = Path.GetFileName(key);

    StringBuilder safe = new StringBuilder(name.Length);

    foreach (char c in name)
        safe.Append(char.IsControl(c) || c == '"' || c == '\\' ? '_' : c);

    return safe.Length == 0 ? "document" : safe.ToString();
}

/// <summary>Delete the temp file once the response has finished with it.</summary>
static async Task Cleanup(string path)
{
    await Task.Delay(TimeSpan.FromMinutes(10));

    try { File.Delete(path); } catch (Exception) { /* a stale temp file is not worth an exception */ }
}
