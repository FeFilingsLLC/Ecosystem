using ES.KB.Media;
using ES.KB.Options;
using ES.KB.Repo;

namespace ES.KB.Api;

/// <summary>
/// Images: the read path a document's <c>![](/media/...)</c> turns into, and the write path
/// that puts one there.
///
/// The write guard is the markdown path's, with ONE deliberate difference — the CSRF check
/// here requires only the <c>X-KB-Write: 1</c> header, not
/// <c>Content-Type: application/json</c>. A binary upload is not JSON, so reusing that check
/// verbatim would refuse every image while looking like a working guard. The header is the
/// part a cross-site form cannot produce, and that is the property actually being relied on.
/// </summary>
public static class KbMediaEndpoints
{
    public static void MapKbMediaApi(this WebApplication app, KbOptions options,
                                     KbMediaService media, KbWriteService writes,
                                     KbVisionDescriber vision)
    {
        // ------------------------------------------- read: what an <img src> asks for

        app.MapGet("/media/{**path}", (string path, HttpContext http) =>
        {
            var rel = $"{options.MediaDir}/{path}";
            var (bytes, mime, etag, error, code) = media.Read(rel);
            if (bytes is null || mime is null)
                return Results.Json(new { error }, statusCode: code);

            http.Response.Headers.CacheControl = "private, must-revalidate";
            http.Response.Headers.ETag = etag;
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";

            // Honour a conditional request. Setting an ETag without ever reading one back
            // buys nothing: the browser re-sends the whole image on every view, which is the
            // cost the header was supposed to remove.
            var asked = http.Request.Headers.IfNoneMatch.ToString();
            if (!string.IsNullOrEmpty(asked)
                && asked.Split(',').Any(t => t.Trim() == etag))
                return Results.StatusCode(StatusCodes.Status304NotModified);

            if (mime == "image/svg+xml")
            {
                // Used the intended way — inside <img> — none of this matters. Opened
                // DIRECTLY, an SVG is a document in this origin and a document can run
                // script. Sandboxing it costs the intended use nothing.
                http.Response.Headers["Content-Security-Policy"] =
                    "default-src 'none'; style-src 'unsafe-inline'; sandbox";
            }

            return Results.Bytes(bytes, mime);
        });

        // ------------------------------------------- what images exist

        app.MapGet("/api/media", async () => Results.Json(new
        {
            images = media.List().Select(i => new
            {
                path = i.Path,
                bytes = i.Bytes,
                mime = i.Mime,
                // null means the description sweep still owes this one — it retries until it
                // succeeds, so an image is never quietly left unsearchable.
                description = i.Description,
            }),
            max_bytes = options.MaxMediaBytes,
            max_dimension = options.MaxMediaDimension,
            vision_connection = (await vision.ChooseAsync()).Id,
            note = $"reference one from a document as ![](\"/{options.MediaDir}/<path>\")",
        }));

        // ------------------------------------------- writes: RAW bytes, not JSON

        app.MapPost("/api/media", async (HttpContext http, string? path, CancellationToken ct) =>
        {
            var refusal = Guard(http, options, writes);
            if (refusal is not null) return refusal;

            var limit = options.MaxMediaBytes;
            using var buffer = new MemoryStream();
            var chunk = new byte[80 * 1024];
            long total = 0;
            int read;

            while ((read = await http.Request.Body.ReadAsync(chunk, ct)) > 0)
            {
                total += read;
                // Refuse the moment it is too big, rather than after buffering all of it.
                if (total > limit)
                    return Results.Json(new
                    {
                        ok = false,
                        error = $"the upload exceeds the {limit:N0}-byte cap "
                                + "(raise KB_MEDIA_MAX_BYTES, and the edge's body limit with it)",
                    }, statusCode: 413);
                buffer.Write(chunk, 0, read);
            }

            var actor = writes.Actor(http.Request.Headers[options.UserHeader]);
            var note = http.Request.Headers["X-KB-Note"].ToString();
            var outcome = await media.SaveAsync(
                path ?? "", buffer.ToArray(),
                string.IsNullOrWhiteSpace(note) ? null : note, actor, ct);

            return Outcome(outcome);
        });

        app.MapDelete("/api/media", async (HttpContext http, string? path, CancellationToken ct) =>
        {
            var refusal = Guard(http, options, writes);
            if (refusal is not null) return refusal;

            var actor = writes.Actor(http.Request.Headers[options.UserHeader]);
            return Outcome(await media.DeleteAsync(path ?? "", actor, ct));
        });
    }

    private static IResult? Guard(HttpContext http, KbOptions options, KbWriteService writes)
    {
        var (allowed, reason, code) = writes.WriteAllowed(IsPublicEdge(http, options));
        if (!allowed) return Results.Json(new { ok = false, error = reason }, statusCode: code);

        if (http.Request.Headers["X-KB-Write"].ToString().Trim() != "1")
            return Results.Json(new
            {
                ok = false,
                error = "uploads require the X-KB-Write: 1 header",
            }, statusCode: 403);

        return null;
    }

    private static bool IsPublicEdge(HttpContext http, KbOptions options)
        => string.Equals(http.Request.Headers["X-KB-Edge"].ToString().Trim(),
                         "public", StringComparison.OrdinalIgnoreCase);

    private static IResult Outcome(MediaOutcome o) => o.Ok
        ? Results.Json(new
        {
            ok = true,
            action = o.Action,
            path = o.Path,
            mime = o.Mime,
            bytes = o.Bytes,
            sha = o.Sha,
            commit = o.Commit,
            // handed back ready to paste, so a caller does not have to know the URL shape
            markdown = $"![](\"/{o.Path}\")",
        })
        : Results.Json(new
        {
            ok = false,
            error = o.Error,
            path = o.Path,
            warning = o.Warning,
        }, statusCode: o.Code);
}
