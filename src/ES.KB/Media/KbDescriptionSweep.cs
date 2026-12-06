using System.Security.Cryptography;
using System.Text;
using ES.KB.Options;
using ES.KB.Repo;

namespace ES.KB.Media;

public sealed record SweepOutcome(
    int Images, int Owed, int Attempted, int Described, int Failed,
    IReadOnlyList<string> Notes);

/// <summary>
/// Keeps every image described, by RETRYING until it is.
///
/// The rule this exists for: an image nobody described is invisible to every text query, and a
/// description attempt can fail for reasons that have nothing to do with the image — the vision
/// model may be reloading, the proxy unreachable, the box busy with a ComfyUI render. A single
/// best-effort attempt at upload time would therefore leave silent holes. So the work is a SWEEP:
/// it finds images whose description is missing or stale and tries them, every run, until each one
/// succeeds. Nothing is ever marked "given up".
///
/// ⚠️ "Stale" is decided by the IMAGE's sha, recorded in the description. Re-uploading different
/// bytes under the same path therefore re-describes automatically, rather than leaving a
/// description of an image that is no longer there — which would be worse than no description,
/// because it would be confidently wrong.
/// </summary>
public sealed class KbDescriptionSweep(
    KbOptions options, KbMediaService media, KbVisionDescriber vision,
    Repo.KbGit git, ILogger<KbDescriptionSweep> log)
{
    /// <summary>The description of `media/x.png` is kept beside it as `media/x.png.md`, so it is
    /// indexed by the same walk that indexes every other page, and it disappears with its image.</summary>
    public static string SidecarFor(string imageRel) => imageRel + ".md";

    /// <summary>What a freshly written description looks like. Public so it can be tested without
    /// a model, a filesystem or a git repository.</summary>
    public static string Render(
        string imageRel, string description, string mime, int width, int height,
        long bytes, string sha, string? model, string connectionId, DateTimeOffset when)
    {
        var label = string.IsNullOrWhiteSpace(model) ? connectionId[..Math.Min(8, connectionId.Length)]
                                                      : model!;

        var sb = new StringBuilder();
        sb.Append("# Image: ").Append(imageRel).Append('\n').Append('\n');
        sb.Append(description.Trim()).Append('\n').Append('\n');
        sb.Append("| | |\n|---|---|\n");
        sb.Append("| file | `").Append(imageRel).Append("` |\n");
        sb.Append("| type | ").Append(mime);
        if (width > 0 && height > 0) sb.Append(", ").Append(width).Append('x').Append(height);
        sb.Append(" |\n");
        sb.Append("| bytes | ").Append(bytes.ToString("N0")).Append(" |\n");
        sb.Append("| sha256 | `").Append(sha).Append("` |\n");
        sb.Append("| described by | `").Append(label).Append("` via the LLMProxy, ")
          .Append(when.UtcDateTime.ToString("yyyy-MM-dd HH:mm")).Append(" UTC |\n");
        sb.Append('\n');
        sb.Append("![").Append(System.IO.Path.GetFileName(imageRel)).Append("](/").
           Append(imageRel).Append(")\n");
        return sb.ToString();
    }

    /// <summary>The sha recorded in a description, or null when there is none to read.</summary>
    public static string? RecordedSha(string? sidecarText)
    {
        if (string.IsNullOrEmpty(sidecarText)) return null;
        foreach (var line in sidecarText.Split('\n'))
        {
            var marker = line.IndexOf("| sha256 | `", StringComparison.Ordinal);
            if (marker < 0) continue;
            var rest = line[(marker + "| sha256 | `".Length)..];
            var end = rest.IndexOf('`');
            return end > 0 ? rest[..end] : null;
        }
        return null;
    }

    public static string ShaOf(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes))[..16].ToLowerInvariant();

    /// <summary>Describe what is owed. `limit` bounds how much one run attempts, so a backlog
    /// drains steadily instead of firing twenty vision calls at a model that serves the whole
    /// estate.</summary>
    public async Task<SweepOutcome> RunAsync(int limit, CancellationToken ct = default)
    {
        var images = media.List();
        var notes = new List<string>();
        int owed = 0, attempted = 0, described = 0, failed = 0;

        foreach (var entry in images)
        {
            ct.ThrowIfCancellationRequested();

            // Not owed, and never will be: an SVG is XML with no pixels in it, and this estate has
            // no rasteriser. Counting it as owed would leave the sweep reporting a failure forever
            // over something it cannot do — a permanent "in progress" that never finishes, which is
            // worse than a stated gap.
            if (!KbImage.CanDescribe(entry.Mime))
            {
                notes.Add($"{entry.Path}: not describable ({entry.Mime}) — no pixels for a model to read");
                continue;
            }

            var (full, reason) = KbMediaScope.Resolve(options.Root, entry.Path);
            if (full is null)
                continue;

            byte[] bytes;
            try
            {
                bytes = await File.ReadAllBytesAsync(full, ct);
            }
            catch (Exception e)
            {
                notes.Add($"{entry.Path}: unreadable ({e.GetType().Name})");
                failed++;
                continue;
            }

            var sha = ShaOf(bytes);
            var sidecarRel = SidecarFor(entry.Path);
            var sidecarFull = Path.Combine(options.Root, sidecarRel.Replace('/', Path.DirectorySeparatorChar));

            var recorded = File.Exists(sidecarFull)
                ? RecordedSha(await File.ReadAllTextAsync(sidecarFull, ct))
                : null;

            if (recorded == sha)
                continue;   // already described, and the bytes have not changed

            owed++;
            if (attempted >= limit)
            {
                notes.Add($"{entry.Path}: owed, past this run's limit of {limit}");
                continue;
            }

            attempted++;
            var result = await vision.DescribeAsync(bytes, entry.Mime, entry.Path, ct);
            if (!result.Ok)
            {
                failed++;
                // NOT marked as attempted-and-done: the next sweep tries again. The reason is
                // logged in full because "the model said no" and "the model was not there" need
                // different answers from whoever reads it.
                log.LogWarning("could not describe {Path}: {Reason}", entry.Path, result.Error);
                notes.Add($"{entry.Path}: FAILED — {result.Error}");
                continue;
            }

            var choice = await vision.ChooseAsync(ct);

            var render = KbImage.Fit(bytes, entry.Mime, options.MaxMediaDimension);
            var text = Render(entry.Path, result.Text, entry.Mime, render.Width, render.Height,
                              bytes.LongLength, sha, result.Model, choice.Id,
                              DateTimeOffset.UtcNow);

            var sidecarPath = Path.Combine(options.Root, sidecarRel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(sidecarPath)!);
            var tmp = sidecarPath + ".tmp-write";
            await File.WriteAllBytesAsync(tmp, Encoding.UTF8.GetBytes(text), ct);
            File.Move(tmp, sidecarPath, overwrite: true);

            var (commit, gitError) = git.Commit(
                new[] { sidecarRel },
                $"media: describe {entry.Path} ({result.Model ?? "vision model"}, "
                + $"{result.PromptTokens} prompt tokens)\n\n(committed by ES.KB)");

            if (gitError is not null)
            {
                failed++;
                notes.Add($"{entry.Path}: described but NOT committed — {gitError}");
                continue;
            }

            described++;
            notes.Add($"{entry.Path}: described ({result.PromptTokens} prompt tokens, commit {commit})");
        }

        return new SweepOutcome(images.Count, owed, attempted, described, failed, notes);
    }
}
