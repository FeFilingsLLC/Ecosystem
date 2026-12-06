using ES.KB.Index;
using ES.KB.Markdown;
using ES.KB.Options;
using ES.KB.Repo;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ES.KB.Api;

public sealed record WriteBody(
    string? Path, string? Content, string? BaseSha, string? Message,
    string? From, string? To, string? Rev);

/// <summary>
/// The write surface and the history reads, ported from kb_web.py's handler so an
/// existing client keeps working: same paths, same JSON, same status codes.
///
/// A request must pass FOUR things in order, which is exactly the order the Python
/// does them in: the write gate (kill switch, then edge policy), the CSRF check, the
/// path guard, then the optimistic-concurrency check inside the lock.
/// </summary>
public static class KbWriteEndpoints
{
    public static void MapKbWriteApi(this WebApplication app, KbOptions options, KbWriteService writes)
    {
        // ---------------------------------------------------- what a caller may do

        app.MapGet("/api/capabilities", (HttpContext http) =>
        {
            var (allowed, reason, _) = writes.WriteAllowed(IsPublicEdge(http, options));
            return Results.Json(new { write = allowed, reason, read = true });
        });

        app.MapGet("/api/stat", (HttpContext http, string? path) =>
        {
            var (full, reason) = KbWriteScope.Resolve(options.Root, path);
            var eligible = reason is null && full is not null;
            var exists = eligible && File.Exists(full);

            // this shape is from the live service, so the UI's own checks keep working
            return Results.Json(new
            {
                exists,
                path = path ?? "",
                sha = exists ? MarkdownChunker.ShaOfFile(full!) : null,
                bytes = exists ? new FileInfo(full!).Length : 0,
                mtime = exists
                    ? new DateTimeOffset(File.GetLastWriteTimeUtc(full!)).ToUnixTimeSeconds()
                    : 0,
                writable = eligible,
                path_eligible = eligible,
            });
        });

        // ---------------------------------------------------- history reads

        app.MapGet("/api/history", (string? path) =>
            path is null
                ? Results.Json(new { error = "path required" }, statusCode: 400)
                : Results.Json(new { path, commits = writes.Git.History(path) }));

        app.MapGet("/api/revision", (string? path, string? rev) =>
        {
            if (path is null || rev is null)
                return Results.Json(new { error = "path and rev required" }, statusCode: 400);
            var content = writes.Git.ShowFile(rev, path);
            return content is null
                ? Results.Json(new { error = "no such revision" }, statusCode: 404)
                : Results.Text(content, "text/markdown; charset=utf-8");
        });

        app.MapGet("/api/recent", (int? limit) =>
            Results.Json(new { commits = writes.Git.Recent(limit ?? 30) }));

        // ---------------------------------------------------- writes

        app.MapPost("/api/file", (HttpContext http, WriteBody body) =>
            Guarded(http, options, writes, async actor =>
                await writes.WriteFileAsync(body.Path ?? "", body.Content, body.BaseSha,
                                            body.Message, actor)));

        app.MapPost("/api/move", (HttpContext http, WriteBody body) =>
            Guarded(http, options, writes, async actor =>
                await writes.MoveAsync(body.From ?? "", body.To ?? "", actor)));

        app.MapPost("/api/mkdir", (HttpContext http, WriteBody body) =>
            Guarded(http, options, writes, async actor =>
                await writes.MakeDirectoryAsync(body.Path ?? "")));

        app.MapPost("/api/revert", (HttpContext http, WriteBody body) =>
            Guarded(http, options, writes, async actor =>
                await writes.RevertAsync(body.Path ?? "", body.Rev ?? "", actor)));

        // DELETE carries a JSON body (path + base_sha) to stay compatible with the
        // Python service — and minimal APIs only infer a body for POST/PUT/PATCH, so
        // without [FromBody] this route fails at STARTUP, not just when called.
        app.MapDelete("/api/file",
            (HttpContext http, [Microsoft.AspNetCore.Mvc.FromBody] WriteBody body) =>
                Guarded(http, options, writes, async actor =>
                    await writes.DeleteAsync(body.Path ?? "", body.BaseSha, actor)));
    }

    private static bool IsPublicEdge(HttpContext http, KbOptions options)
        => string.Equals(http.Request.Headers["X-KB-Edge"].ToString().Trim(),
                         "public", StringComparison.OrdinalIgnoreCase);

    private static async Task<IResult> Guarded(
        HttpContext http, KbOptions options, KbWriteService writes,
        Func<string, Task<WriteOutcome>> action)
    {
        var (allowed, reason, code) = writes.WriteAllowed(IsPublicEdge(http, options));
        if (!allowed)
            return Results.Json(new { ok = false, error = reason }, statusCode: code);

        if (!KbWriteService.CsrfOk(http.Request.Headers["X-KB-Write"],
                                   http.Request.ContentType))
            return Results.Json(new
            {
                ok = false,
                error = "write requests require Content-Type: application/json "
                        + "and the X-KB-Write: 1 header",
            }, statusCode: 403);

        var actor = writes.Actor(http.Request.Headers[options.UserHeader]);
        var outcome = await action(actor);

        if (outcome.Ok)
            return Results.Json(new
            {
                ok = true,
                action = outcome.Action,
                path = outcome.Path,
                sha = outcome.Sha,
                commit = outcome.Commit,
                reindexed = outcome.Reindexed,
                reindex = outcome.Reindex,
                message = outcome.Message,
            });

        return Results.Json(new
        {
            ok = false,
            error = outcome.Error,
            path = outcome.Path,
            current_sha = outcome.CurrentSha,
            warning = outcome.Warning,
        }, statusCode: outcome.Code);
    }
}
