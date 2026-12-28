using ES.Proto.Engine;
using ES.Proto.Skills;
using Fe.Proto.Clients;
using ES.Web.Central.Harness;
using Microsoft.AspNetCore.SignalR;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorPages();

// The file browser's upload travels through the Blazor circuit, and the circuit's default ceiling for one
// message is 32 KB — so a real file would fail at the transport with a message nobody can act on. Raised
// to the same ceiling the harness channel below uses, and no further. (Set on HubOptions rather than on
// the circuit's own hub type, which is internal in this version; these options flow into it.)
builder.Services.AddServerSideBlazor();
builder.Services.Configure<HubOptions>(options => options.MaximumReceiveMessageSize = 32 * 1024 * 1024);

// The harness services are addressed from the "Harness" config section, which now only SEEDS the list:
// the console can be pointed at several harnesses, and the list lives in /rt/appData/harness_servers.json
// so a second box can be added from the UI without a rebuild.
builder.Services.Configure<HarnessOptions>(builder.Configuration.GetSection("Harness"));
builder.Services.AddSingleton<ServiceDirectory>();
builder.Services.AddSingleton<ServiceClientFactory>();
builder.Services.AddScoped<HarnessClients>();

// The pages talk to this, never to a channel. Scoped because HarnessClients is.
builder.Services.AddScoped<ES.Central.Ui.ICentralHost, ES.Web.Central.Harness.ServerCentralHost>();
builder.Services.AddScoped<ES.Central.Ui.IKbHost, ES.Web.Central.Harness.ServerKbHost>();
builder.Services.AddScoped<ES.Central.Ui.IRoutineHost, ES.Web.Central.Harness.ServerRoutineHost>();
builder.Services.AddScoped<ES.Central.Ui.IProxyHost, ES.Web.Central.Harness.ServerProxyHost>();
builder.Services.AddScoped<ES.Central.Ui.IAgentRoutingHost, ES.Web.Central.Harness.ServerAgentRoutingHost>();
builder.Services.AddScoped<ES.Central.Ui.IEngineSettingsHost, ES.Web.Central.Harness.ServerEngineSettingsHost>();
builder.Services.AddScoped<ES.Central.Ui.IProxyConnectionHost, ES.Web.Central.Harness.ServerProxyConnectionHost>();
builder.Services.AddScoped<ES.Central.Ui.ICredentialsHost, ES.Web.Central.Harness.ServerCredentialsHost>();
builder.Services.AddScoped<ES.Central.Ui.IEngineTlsHost, ES.Web.Central.Harness.ServerEngineTlsHost>();
builder.Services.AddScoped<ES.Central.Ui.IEngineAgentHost, ES.Web.Central.Harness.ServerEngineAgentHost>();
// The global system prompt (#44): three engine RPCs the behaviour page reads, writes and reverts.
builder.Services.AddScoped<ES.Central.Ui.IEngineGlobalPromptHost, ES.Web.Central.Harness.ServerEngineGlobalPromptHost>();

// The console's look: one stored choice, read while the shell page renders (see Services/ThemeState).
builder.Services.AddSingleton<ES.Web.Central.Services.ThemeState>();

// Fingerprints of the credentials this console wrote. The engine's API is write-only, so this is the
// only way the page can say "the token on that box is the one I set" (see ES.Central.Ui/CredentialNotes).
builder.Services.AddSingleton<ES.Central.Ui.CredentialNotes>();

// Whether the navigation column is showing. One value on the box, read by the layout, so hiding it
// sticks across pages and reloads (see Services/ConsoleNav).
builder.Services.AddSingleton<ES.Web.Central.Services.ConsoleNav>();

// The board's bearer token, written from the Board page (write-only: ~/.secrets/harness/<name>.token).
builder.Services.AddSingleton<ES.Web.Central.Services.BoardTokenStore>();

var app = builder.Build();

// Resolve the service directory now, not on the first page render: it reads — and, in a container stack,
// MIGRATES — state/console_services.json, and a migration that only happens because somebody happened to
// open /board is a migration that has not happened. It also takes the file read off the first request.
_ = app.Services.GetRequiredService<ES.Web.Central.Harness.ServiceDirectory>();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
}

// No UseHttpsRedirection: TLS terminates at the reverse proxy (Nginx) in front of
// this app, so redirecting to HTTPS here would fight the proxy.
app.UseStaticFiles();
app.UseRouting();

// Downloading is a plain HTTP route rather than a circuit round-trip: a file download is a stream with a
// filename, and the browser already knows how to do that. The bytes still come from the engine, so the
// rule about which paths exist stays in one place — the engine — and this route only carries them.
app.MapGet("/files/download", async (string path, HarnessClients clients) =>
{
    FileDownloadReply reply = await clients.Engine.DownloadFileAsync(new FileRequest() { Path = path ?? string.Empty });

    if (!reply.Status.Success)
        return Results.Text(string.Join(" ", reply.Status.Messages), "text/plain", Encoding.UTF8, 400);

    return Results.File(reply.Content.ToByteArray(), "application/octet-stream", reply.Name);
});

// Viewing a generated image, and deliberately NOT /files/download with a different mood: that route exists so
// a browser can SAVE a file and serves everything as octet-stream, which an <img> will not render. This one
// carries the bytes the Images tab's tiles fetch — one request per tile, straight from the browser — and stamps
// them with the SNIFFED type from the estate's one rule (ES.Proto.ContentTypeSniffer, reached through
// ES.Central.Ui.GeneratedImages.ImageViewType so the unit tests can call the same decision without referencing
// this assembly).
//
// ⚠️ Two refusals, both in words rather than a broken tile: the engine refusing the path (it only serves files
// inside its roots), and bytes that are not really an image. There is no octet-stream fallback — labelling a
// PDF as an image, or hiding a non-image behind a content type that renders as nothing, is worse than saying so.
app.MapGet("/images/raw", async (string path, HarnessClients clients) =>
{
    if (string.IsNullOrWhiteSpace(path))
        return Results.Text("which image?", "text/plain", Encoding.UTF8, 400);

    FileDownloadReply reply;

    try
    {
        reply = await clients.Engine.DownloadFileAsync(new FileRequest() { Path = path });
    }
    catch (Exception exc)
    {
        return Results.Text(exc.Message, "text/plain", Encoding.UTF8, 502);
    }

    if (!reply.Status.Success)
        return Results.Text(string.Join(" ", reply.Status.Messages), "text/plain", Encoding.UTF8, 400);

    byte[] bytes = reply.Content.ToByteArray();
    string mime = ES.Central.Ui.GeneratedImages.ImageViewType(bytes);

    if (mime == null)
        return Results.Text($"that file is not an image, so it is not served as one (no image type could be "
                            + $"sniffed from its bytes)", "text/plain", Encoding.UTF8, 415);

    return Results.Bytes(bytes, mime);
});

// A skill package is a download for the same reason /files/download is: the browser already knows how to
// save a file. The zip is assembled by the engine, so the rule about what a package may contain stays in
// one place; this route only carries the bytes.
app.MapGet("/skills/{id}/package", async (string id, HarnessClients clients) =>
{
    SkillPackageReply reply = await clients.Engine.ExportSkillAsync(
        new SkillPackageRequest { Clientid = new ClientId() { Id = "ecosystem-central" }, Skillid = id });

    if (!reply.Status.Success)
        return Results.Text(string.Join(" ", reply.Status.Messages), "text/plain", Encoding.UTF8, 400);

    return Results.File(reply.Package.ToByteArray(), "application/zip", id + ".zip");
});

// An agent package is a download for the same reason a skill package is: the browser knows how to save a
// file, and the package is built from the agent definition the engine currently holds. No provider keys or
// engine secrets are in it — proxy connections are named by id.
app.MapGet("/agents/{id}/package", async (string id, ES.Central.Ui.IEngineAgentHost agents) =>
{
    if (!ES.Central.Ui.AgentPackage.IsValidAgentId(id))
        return Results.Text("invalid agent id", "text/plain", Encoding.UTF8, 400);

    try
    {
        ES.Central.Ui.AgentDefinition agent = await agents.GetAsync(id);
        string json = ES.Central.Ui.AgentPackage.ToJson(agent);

        return Results.File(Encoding.UTF8.GetBytes(json), "application/json", id + ".agent.json");
    }
    catch (Exception exc)
    {
        return Results.Text(exc.Message, "text/plain", Encoding.UTF8, 400);
    }
});

// A .pem download is a plain HTTP route for the same reason /files/download is: the browser knows how to
// save a file, and the certificate's bytes come from the engine. `kind=ca` gives the estate TLS CA — the
// anchor a client imports once — `kind=server` gives this engine's own leaf, for pinning one box, and
// `kind=peer&fingerprint=…` gives one certificate already in the trust list, so an anchor a client needs
// can be saved from the row that lists it instead of being copy-pasted out of the page.
app.MapGet("/certificates/engine.pem", async (HttpRequest http, HarnessClients clients) =>
{
    // Read the query by hand: the console builds these links, and a missing `kind` must answer with a
    // message rather than a binder error nobody can read.
    string kind = http.Query["kind"].ToString();
    string fingerprint = http.Query["fingerprint"].ToString();

    TlsCertificate chosen;

    if (string.Equals(kind, "peer", StringComparison.OrdinalIgnoreCase))
    {
        // A peer's PEM comes from the trust list, not from the existence of a file: the same verb that
        // lists the rows answers the download, so a row can never name a certificate the engine does not hold.
        if (string.IsNullOrWhiteSpace(fingerprint))
            return Results.Text("a fingerprint is needed to download a trusted certificate", "text/plain", Encoding.UTF8, 400);

        TlsTrustListReply peers = await clients.Engine.ListTrustedClientsAsync(new TlsCertRequest { Clientid = new ClientId { Id = "es-web-central" } });

        if (!peers.Status.Success)
            return Results.Text(string.Join(" ", peers.Status.Messages), "text/plain", Encoding.UTF8, 400);

        chosen = peers.Peers.FirstOrDefault(p => string.Equals(p.Fingerprint, fingerprint, StringComparison.Ordinal));
    }
    else
    {
        TlsCertReply reply = await clients.Engine.GetTlsCertificateAsync(new TlsCertRequest { Clientid = new ClientId { Id = "es-web-central" } });

        if (!reply.Status.Success)
            return Results.Text(string.Join(" ", reply.Status.Messages), "text/plain", Encoding.UTF8, 400);

        if (string.Equals(kind, "ca", StringComparison.OrdinalIgnoreCase))
            chosen = reply.Authority;
        else if (string.Equals(kind, "server", StringComparison.OrdinalIgnoreCase))
            chosen = reply.Server;
        else
            return Results.Text("kind is server, ca or peer", "text/plain", Encoding.UTF8, 400);
    }

    if (chosen == null || string.IsNullOrWhiteSpace(chosen.Pem))
        return Results.Text(kind == "ca" ? "this engine has no TLS CA" : "this engine has no server certificate", "text/plain", Encoding.UTF8, 404);

    string name = string.IsNullOrWhiteSpace(chosen.Commonname) ? "engine" : chosen.Commonname;
    return Results.File(Encoding.UTF8.GetBytes(chosen.Pem), "application/x-pem-file", name + ".pem");
});

// An attachment's bytes come from the board, so the route carries them rather than handing the browser
// an address on :59796 — the same reason /files/download exists for the engine. The token stays on this
// side; the board's Content-Disposition is passed through so the filename survives.
app.MapGet("/board/attachments/{id:long}", async (long id, ServiceDirectory directory) =>
{
    using BoardApi board = BoardApi.Open(directory, out string error);

    if (board == null)
        return Results.Text(error ?? "no board service is selected", "text/plain", Encoding.UTF8, 400);

    try
    {
        (byte[] bytes, string mime, string name) = await board.DownloadAttachmentAsync(id);
        return Results.File(bytes, mime, name);
    }
    catch (ServiceRefusal refusal)
    {
        return Results.Text(refusal.Message, "text/plain", Encoding.UTF8, refusal.Status);
    }
});

// A document's images live on the KB box under /media/, which the browser cannot reach — the page
// rewrites them to this route, and the bytes are fetched server-side with the same reasoning as the
// board's attachments. Range requests are not offered: the KB serves whole images.
app.MapGet("/kb/media/{**path}", async (string path, ServiceDirectory directory) =>
{
    using KbApi kb = KbApi.Open(directory, out string error);

    if (kb == null)
        return Results.Text(error ?? "no knowledge base is selected", "text/plain", Encoding.UTF8, 400);

    try
    {
        (byte[] bytes, string mime, string name) = await kb.ImageAsync(path);
        return Results.Bytes(bytes, mime);
    }
    catch (ServiceRefusal refusal)
    {
        return Results.Text(refusal.Message, "text/plain", Encoding.UTF8, refusal.Status);
    }
});

app.MapBlazorHub();
app.MapFallbackToPage("/_Host");

app.Run();