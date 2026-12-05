using ES.KB.Options;
using ES.KB.Repo;

namespace ES.KB.Media;

/// <summary>One stored image, as a listing reports it. `Description` is the sidecar that holds
/// its description — null means the sweep still owes one.</summary>
public sealed record MediaEntry(string Path, long Bytes, string Mime, string? Description);

public sealed record MediaOutcome(
    bool Ok, string Action, string Path, string? Mime = null, long Bytes = 0,
    string? Sha = null, string? Commit = null, string? Error = null, int Code = 200,
    string? Warning = null, long UploadedBytes = 0)
{
    public static MediaOutcome Fail(string error, int code, string path, string? warning = null)
        => new(false, "none", path, Error: error, Code: code, Warning: warning);
}

/// <summary>
/// Images in the corpus: bytes on disk under media/, committed to the same git the documents
/// are, and served back through the same gate.
///
/// ⚠️ The bytes ARE committed here, which is a deliberate difference from the Project Board's
/// attachments — those keep bytes outside their store and only a reference inside it. That
/// works for a board because a board's store is a database, and its backup story is the
/// database. This corpus's audit log, rollback AND off-box backup are all git (kb-backup
/// commits, pushes, and writes a bundle to a second host). An image kept outside the tree
/// would be the one file with no history and no backup — precisely the file a knowledge base
/// must not have. So it goes in the tree, and the cost is binary growth in the repo, which is
/// why there is a size cap and a single media/ directory to look at.
/// </summary>
public sealed class KbMediaService(KbOptions options, KbGit git)
{
    /// <summary>Where images live, as a clean relative path prefix ("media").</summary>
    public string Prefix => options.MediaDir;

    /// <summary>Every stored image, in path order. A listing only — nothing is content-checked
    /// here, so a file dropped in over SSH still shows up.</summary>
    public IReadOnlyList<MediaEntry> List()
    {
        var rootFull = Path.GetFullPath(options.Root);
        var dir = Path.Combine(rootFull, options.MediaDir);
        if (!Directory.Exists(dir)) return Array.Empty<MediaEntry>();

        var found = new List<MediaEntry>();
        foreach (var full in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(rootFull, full).Replace('\\', '/');
            if (!KbMediaScope.IsEligible(rel)) continue;   // skips dot-dirs, backups, symlinks

            // The description that goes with this image, if one has been written yet.
            var sidecar = KbDescriptionSweep.SidecarFor(rel);
            var sidecarFull = Path.Combine(rootFull, sidecar.Replace('/', Path.DirectorySeparatorChar));

            found.Add(new MediaEntry(rel, new FileInfo(full).Length,
                                     KbMediaScope.MimeFor(Path.GetExtension(full)),
                                     File.Exists(sidecarFull) ? sidecar : null));
        }
        found.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return found;
    }

    /// <summary>Read one image on its way to a browser.</summary>
    public (byte[]? Bytes, string? Mime, string? ETag, string? Error, int Code) Read(string rel)
    {
        var (full, reason) = KbMediaScope.Resolve(options.Root, rel);
        if (full is null) return (null, null, null, reason, 400);
        if (!File.Exists(full)) return (null, null, null, "no such image", 404);

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(full);
        }
        catch (IOException e)
        {
            return (null, null, null, e.Message, 500);
        }

        // Checked on the way OUT as well as the way in: trusting the extension here would
        // undo the check the write path made, for any file that arrived another way (over
        // SSH, or before this endpoint existed).
        var head = bytes.AsSpan(0, Math.Min(bytes.Length, KbMediaScope.SniffBytes));
        var (mime, why) = KbMediaScope.Sniff(head, Path.GetExtension(full));
        if (mime is null)
            return (null, null, null, "refused, the bytes do not match the name: " + why, 415);

        var stamp = KbMediaScope.ETag(bytes.Length, File.GetLastWriteTimeUtc(full));
        return (bytes, mime, stamp, null, 200);
    }

    /// <summary>Store an image and commit it, one commit, naming the actor.</summary>
    public async Task<MediaOutcome> SaveAsync(
        string rel, byte[] bytes, string? note, string actor, CancellationToken ct)
    {
        var (full, reason) = KbMediaScope.Resolve(options.Root, rel);
        if (full is null) return MediaOutcome.Fail(reason!, 400, rel);
        if (bytes.Length == 0) return MediaOutcome.Fail("the upload was empty", 400, rel);
        if (bytes.Length > options.MaxMediaBytes)
            return MediaOutcome.Fail(
                $"the image is {bytes.Length:N0} bytes and the cap is {options.MaxMediaBytes:N0} "
                + "(raise KB_MEDIA_MAX_BYTES, and the edge's body limit with it)", 413, rel);

        // A COPY, not a Span: an async method cannot hold a ref struct under C# 12, and the
        // signature check only ever needs the leading bytes.
        var head = bytes[..Math.Min(bytes.Length, KbMediaScope.SniffBytes)];
        var (mime, why) = KbMediaScope.Sniff(head, Path.GetExtension(full));
        if (mime is null) return MediaOutcome.Fail(why!, 415, rel);

        // RESIZE ON THE WAY IN. A 16 MiB upload is allowed; what gets STORED is bounded by its
        // long edge. An image that already fits is left byte-for-byte alone, so re-uploading an
        // unchanged image still commits nothing.
        var stored = bytes;
        string? resizeNote = null;
        try
        {
            var render = KbImage.Fit(bytes, mime, options.MaxMediaDimension);
            if (render.Changed)
            {
                stored = render.Bytes;
                resizeNote = $"{render.Size} of {bytes.Length:N0} uploaded bytes";
            }
        }
        catch (Exception e)
        {
            // NOT fatal. A format this build cannot decode may still be one the vision model can
            // read, and refusing the upload would lose the file rather than just the resize.
            resizeNote = $"not resized ({e.GetType().Name})";
        }

        var existed = File.Exists(full);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);

        // Atomic, and the same convention the document writer uses: a temp file that
        // .gitignore already excludes, moved into place, so a reader never sees half an image.
        var tmp = full + ".tmp-write";
        await File.WriteAllBytesAsync(tmp, stored, ct);
        File.Move(tmp, full, overwrite: true);

        var sha = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(stored))[..16].ToLowerInvariant();
        var action = existed ? "replace" : "create";

        var message = $"media: {action} {rel} ({mime}, {stored.Length:N0} bytes, sha256 {sha})";
        if (resizeNote is not null)
            message += $"\n\nresized: {resizeNote}";
        if (!string.IsNullOrWhiteSpace(note)) message += $"\n\n{note.Trim()}";
        message += $"\n\n(committed by ES.KB for {actor})";

        var (commit, gitError) = git.Commit(new[] { rel }, message);
        if (gitError is not null)
            return MediaOutcome.Fail(gitError, 500, rel, warning: "image stored but NOT committed");

        return new MediaOutcome(true, action, rel, mime, stored.Length, sha, commit,
                                UploadedBytes: bytes.LongLength);
    }

    /// <summary>Remove an image and commit the removal. A delete is a commit, like every
    /// other write, so it is itself revertable.</summary>
    public async Task<MediaOutcome> DeleteAsync(string rel, string actor, CancellationToken ct)
    {
        var (full, reason) = KbMediaScope.Resolve(options.Root, rel);
        if (full is null) return MediaOutcome.Fail(reason!, 400, rel);
        if (!File.Exists(full)) return MediaOutcome.Fail("no such image", 404, rel);

        await Task.Yield();
        File.Delete(full);

        var (commit, gitError) = git.Commit(
            new[] { rel }, $"media: delete {rel}\n\n(committed by ES.KB for {actor})");
        if (gitError is not null)
            return MediaOutcome.Fail(gitError, 500, rel, warning: "image deleted but NOT committed");

        return new MediaOutcome(true, "delete", rel, Commit: commit);
    }
}
