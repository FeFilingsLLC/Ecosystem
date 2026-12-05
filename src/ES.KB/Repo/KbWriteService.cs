using ES.KB.Markdown;
using ES.KB.Options;

namespace ES.KB.Repo;

public sealed record WriteOutcome(
    bool Ok, int Code, string? Error, string? Action = null, string? Path = null,
    string? Sha = null, string? Commit = null, bool? Reindexed = null, string? Reindex = null,
    string? Warning = null, string? CurrentSha = null, string? Message = null);

/// <summary>
/// The write path: create, update, move, mkdir, revert and delete, each one
/// serialized, committed to git and reindexed before it is reported as done.
///
/// Ported from kb_web.py's _write_file/_delete/_move/_mkdir/_revert, including the
/// part that matters most: an optimistic-concurrency check against the sha the client
/// last read. A write that arrives with a stale base_sha is REFUSED, not merged —
/// this repository is edited by agents over SSH as well as by people in a browser,
/// and silently clobbering the other writer is the failure mode that matters.
/// </summary>
public sealed class KbWriteService(KbOptions options, KbGit git, KbIndexer indexer)
{
    public KbGit Git => git;

    // ------------------------------------------------------------ the gate

    /// <summary>The write gate: the operator kill switch, then the edge policy.</summary>
    public (bool Allowed, string Reason, int Code) WriteAllowed(bool edgeIsPublic)
    {
        if (!options.WriteEnabled)
            return (false, "writes are disabled (KB_WRITE_ENABLED is not set)", 503);
        if (options.RefusePublicEdge && edgeIsPublic)
            return (false, "public edge is read-only; writes are LAN-only", 403);
        return (true, "enabled", 200);
    }

    /// <summary>
    /// CSRF: a custom header AND a JSON content type. A cross-site HTML form can
    /// produce neither, and asking for a custom header forces a preflight we never
    /// grant — which matters because browsers re-send Basic credentials by themselves.
    /// </summary>
    public static bool CsrfOk(string? kbWriteHeader, string? contentType)
    {
        if ((kbWriteHeader ?? "").Trim() != "1") return false;
        var ctype = (contentType ?? "").Split(';')[0].Trim().ToLowerInvariant();
        return ctype == "application/json";
    }

    /// <summary>Who this request is acting as. Nginx sets the header from the name
    /// that passed auth_basic; the fallback exists for direct/local callers.</summary>
    public string Actor(string? headerValue)
        => string.IsNullOrWhiteSpace(headerValue) ? options.DefaultActor : headerValue.Trim();

    // ------------------------------------------------------------ write

    public async Task<WriteOutcome> WriteFileAsync(
        string rel, string? content, string? baseSha, string? note, string actor,
        CancellationToken ct = default)
    {
        if (content is null)
            return new WriteOutcome(false, 422, "content must be a string");
        if (content.Contains('\0'))
            return new WriteOutcome(false, 422, "binary content refused");
        if (System.Text.Encoding.UTF8.GetByteCount(content) > options.MaxBodyBytes)
            return new WriteOutcome(false, 413, "content too large");

        var (full, reason) = KbWriteScope.Resolve(options.Root, rel);
        if (reason is not null || full is null)
            return new WriteOutcome(false, 422, reason);

        var stored = await Task.Run(async () =>
        {
            using var _ = WriteLock.Acquire(options.Root, options.LockTimeoutSeconds);

            var exists = File.Exists(full);
            var currentSha = exists ? MarkdownChunker.ShaOfFile(full) : null;

            // optimistic concurrency: never clobber a version we did not read
            if (exists)
            {
                if (baseSha is null)
                    return new WriteOutcome(false, 409, ConflictMessage(rel), Path: rel,
                                            CurrentSha: currentSha);
                if (baseSha != currentSha)
                    return new WriteOutcome(false, 409, ConflictMessage(rel), Path: rel,
                                            CurrentSha: currentSha);
            }
            else if (!string.IsNullOrEmpty(baseSha))
            {
                return new WriteOutcome(false, 409, "file does not exist", Path: rel);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            // write-then-rename, so a reader never sees a half-written document
            var tmp = full + ".tmp-write";
            await File.WriteAllTextAsync(tmp, content, KbGit.Utf8NoBom, ct);
            File.Move(tmp, full, overwrite: true);

            var action = exists ? "update" : "create";
            var message = $"web: {action} {rel}";
            if (!string.IsNullOrWhiteSpace(note)) message += $"\n\n{note.Trim()}";
            message += $"\n\n(committed by ES.KB for {actor})";

            var (commit, gitError) = git.Commit(new[] { rel }, message);
            if (gitError is not null)
                return new WriteOutcome(false, 500, gitError, Action: action, Path: rel,
                                        Warning: "file written but not committed");

            var re = await indexer.ReindexPathAsync(rel, ct);
            return new WriteOutcome(true, 200, null, Action: action, Path: rel,
                                    Sha: MarkdownChunker.ShaOfFile(full), Commit: commit,
                                    Reindexed: re.Ok, Reindex: re.Detail);
        }, ct).ContinueWith(t => t.IsFaulted && t.Exception?.InnerException is TimeoutException
            ? new WriteOutcome(false, 409, "another write is in progress")
            : t.GetAwaiter().GetResult(), ct);

        return stored;
    }

    // ------------------------------------------------------------ delete

    public async Task<WriteOutcome> DeleteAsync(
        string rel, string? baseSha, string actor, CancellationToken ct = default)
    {
        var (full, reason) = KbWriteScope.Resolve(options.Root, rel);
        if (reason is not null || full is null)
            return new WriteOutcome(false, 422, reason);
        if (!File.Exists(full))
            return new WriteOutcome(false, 404, "no such document");

        return await Task.Run(async () =>
        {
            using var _ = WriteLock.Acquire(options.Root, options.LockTimeoutSeconds);

            if (baseSha is not null && baseSha != MarkdownChunker.ShaOfFile(full))
                return new WriteOutcome(false, 409, ConflictMessage(rel), Path: rel,
                                        CurrentSha: MarkdownChunker.ShaOfFile(full));

            File.Delete(full);
            var (commit, gitError) = git.Commit(
                new[] { rel },
                $"web: delete {rel}\n\n(committed by ES.KB for {actor})");
            if (gitError is not null)
                return new WriteOutcome(false, 500, gitError, Action: "delete", Path: rel,
                                        Warning: "file deleted but not committed");

            var re = await indexer.ReindexPathAsync(rel, ct);
            return new WriteOutcome(true, 200, null, Action: "delete", Path: rel,
                                    Commit: commit, Reindexed: re.Ok, Reindex: re.Detail);
        }, ct);
    }

    // ------------------------------------------------------------ move / mkdir / revert

    public async Task<WriteOutcome> MoveAsync(
        string from, string to, string actor, CancellationToken ct = default)
    {
        var (src, r1) = KbWriteScope.Resolve(options.Root, from);
        var (dst, r2) = KbWriteScope.Resolve(options.Root, to);
        if (r1 is not null || src is null) return new WriteOutcome(false, 422, r1);
        if (r2 is not null || dst is null) return new WriteOutcome(false, 422, r2);
        if (!File.Exists(src)) return new WriteOutcome(false, 404, "no such document");
        if (File.Exists(dst)) return new WriteOutcome(false, 409, "destination exists");

        return await Task.Run(async () =>
        {
            using var _ = WriteLock.Acquire(options.Root, options.LockTimeoutSeconds);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Move(src, dst);

            var (commit, gitError) = git.Commit(
                new[] { from, to },
                $"web: move {from} -> {to}\n\n(committed by ES.KB for {actor})");
            if (gitError is not null)
                return new WriteOutcome(false, 500, gitError, Action: "move",
                                        Warning: "file moved but not committed");

            await indexer.ReindexPathAsync(from, ct);   // drop the old path's rows
            var re = await indexer.ReindexPathAsync(to, ct);
            return new WriteOutcome(true, 200, null, Action: "move", Path: to,
                                    Commit: commit, Reindexed: re.Ok, Reindex: re.Detail);
        }, ct);
    }

    public Task<WriteOutcome> MakeDirectoryAsync(string rel, CancellationToken ct = default)
    {
        var parts = KbWriteScope.Parts(rel);
        if (parts is null || parts.Length == 0)
            return Task.FromResult(new WriteOutcome(false, 422, "invalid path"));
        if (!KbWriteScope.WritableDirs.Contains(parts[0]))
            return Task.FromResult(new WriteOutcome(false, 422,
                "directories may only be created under " + string.Join(", ", KbWriteScope.WritableDirs)));

        var target = Path.Combine(options.Root, Path.Combine(parts));
        Directory.CreateDirectory(target);
        // git does not track an empty directory, so there is nothing to commit
        return Task.FromResult(new WriteOutcome(true, 200, null, Action: "mkdir", Path: rel,
            Message: "created (git does not track empty directories)"));
    }

    public async Task<WriteOutcome> RevertAsync(
        string rel, string rev, string actor, CancellationToken ct = default)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(rev, "^[0-9a-fA-F]{4,40}$"))
            return new WriteOutcome(false, 422, "rev must be a commit sha");

        var (full, reason) = KbWriteScope.Resolve(options.Root, rel);
        if (reason is not null || full is null) return new WriteOutcome(false, 422, reason);

        var content = git.ShowFile(rev, rel);
        if (content is null) return new WriteOutcome(false, 404, "no such revision for that path");

        var shortRev = rev[..Math.Min(7, rev.Length)];
        return await Task.Run(async () =>
        {
            using var _ = WriteLock.Acquire(options.Root, options.LockTimeoutSeconds);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content, KbGit.Utf8NoBom, ct);

            var (commit, gitError) = git.Commit(
                new[] { rel },
                $"web: revert {rel} to {shortRev}\n\n(committed by ES.KB for {actor})");
            if (gitError is not null)
                return new WriteOutcome(false, 500, gitError, Action: "revert",
                                        Warning: "file written but not committed");

            var re = await indexer.ReindexPathAsync(rel, ct);
            return new WriteOutcome(true, 200, null, Action: "revert", Path: rel,
                                    Sha: MarkdownChunker.ShaOfFile(full), Commit: commit,
                                    Reindexed: re.Ok, Reindex: re.Detail);
        }, ct);
    }

    private static string ConflictMessage(string rel) =>
        $"{rel} changed since you read it — reload and re-apply";

    /// <summary>
    /// Serializes write -> commit -> reindex across PROCESSES (the Python tooling still
    /// writes to this repository). An exclusively-opened lock file is the portable
    /// equivalent of the Python's flock: bounded wait, then a clean "busy" rather than
    /// a hang.
    /// </summary>
    private sealed class WriteLock(FileStream stream) : IDisposable
    {
        public static WriteLock Acquire(string root, int timeoutSeconds)
        {
            var dir = Path.Combine(root, ".index");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, ".write.lock");

            var deadline = DateTime.UtcNow.AddSeconds(Math.Max(1, timeoutSeconds));
            while (true)
            {
                try
                {
                    return new WriteLock(new FileStream(
                        path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
                }
                catch (IOException)
                {
                    if (DateTime.UtcNow > deadline)
                        throw new TimeoutException("another write is in progress");
                    Thread.Sleep(100);
                }
            }
        }

        public void Dispose() => stream.Dispose();
    }
}
