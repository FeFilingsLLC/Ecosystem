using System.Diagnostics;
using System.Text.Json;

namespace ES.KB.Media;

/// <summary>The result of a transform, and what it did. `Changed` is "the bytes differ", which is
/// what tells a caller whether to keep its own copy.</summary>
public sealed record ImageRender(byte[] Bytes, string Mime, int Width, int Height, bool Changed)
{
    public string Size => $"{Width}x{Height}";
}

/// <summary>
/// The two image transforms this service performs — the resize on the way in, and the smaller
/// render a vision model is given — and nothing else.
///
/// ⚠️ IT SHELLS OUT TO PILLOW, AND THAT WAS NOT THE FIRST CHOICE. Both managed options were tried
/// and both fail, which is worth recording so nobody re-tries them:
///   * SixLabors.ImageSharp 3.x — Apache-2.0 only under a revenue condition, and it REFUSES TO
///     PUBLISH without a licence file ("No Six Labors license found… obtain a license"). Six Labors
///     say the build-time key starts with v4; it is already enforced in 3.2.0. The same package
///     carries four advisories, one of them HIGH — in the only line that could be used without
///     paying. So the free line is both gated and vulnerable.
///   * SkiaSharp — genuinely MIT, but a native bundle to load on a Jetson, for a forty-line
///     transform.
/// So the resize is a helper script that ships WITH this service (not in the corpus, so it cannot
/// drift from its caller) and calls Pillow.
///
/// ⚠️ Pillow is still a third-party package, and it is ONE THIS FEATURE CHOSE. It was already
/// installed on the KB host as an Ubuntu package (python3-pil, permissively licensed), so there is no
/// install step and nothing added to this repository — but NOTHING ELSE ON THE ESTATE USES IT, so
/// the reliance is ours and not an existing fact of the box. It is OPTIONAL by construction: without
/// it the image is stored unresized and the caller is told, because losing the file would be worse
/// than storing it large.
///
/// Dropping it entirely is possible but partial: PNG needs nothing beyond the standard library
/// (zlib is enough to inflate, unfilter and re-encode), while JPEG has no stdlib decoder and no
/// system tool on that box — so a zero-dependency version can resize screenshots and diagrams and
/// cannot resize photographs. See the Images section of operations/knowledge-base-service.md.
///
/// ⚠️ A missing or failing helper is NOT fatal. The image is stored unresized and the caller is
/// told. Refusing the upload would lose the file to protect a transform, which is the wrong trade.
/// </summary>
public static class KbImage
{
    public const int DefaultMaxDimension = 2048;
    public const int ModelMaxDimension = 1024;
    public const int ModelJpegQuality = 80;

    /// <summary>Types the helper will RESIZE on the way in.
    /// GIF and SVG are absent on purpose: resizing an animation keeps only its first frame, and a
    /// dimension cap on a vector is meaningless. Both are still stored and served untouched.</summary>
    public static bool CanResize(string mime) => mime is "image/png" or "image/jpeg" or "image/webp";

    /// <summary>Types a vision model can be GIVEN — everything raster, including an animated GIF's
    /// first frame. SVG is absent because it is XML: there are no pixels to look at, and this estate
    /// has no rasteriser. The sweep uses this so an SVG is never counted as a description the system
    /// owes and can never produce — a permanent failure dressed as work in progress.</summary>
    public static bool CanDescribe(string mime)
        => mime is "image/png" or "image/jpeg" or "image/webp" or "image/gif";

    /// <summary>Fit an image to a long-edge cap, PRESERVING its format.</summary>
    public static ImageRender Fit(byte[] bytes, string mime, int maxDimension)
        => CanResize(mime) ? Run(bytes, mime, maxDimension, jpeg: false, ModelJpegQuality)
                           : new ImageRender(bytes, mime, 0, 0, false);

    /// <summary>A small JPEG for a model call. JPEG regardless of the source: the bytes only ever
    /// travel, and a vision model wants pixels, not a format.</summary>
    public static ImageRender ForModel(byte[] bytes, string mime, int maxDimension)
        => CanDescribe(mime) ? Run(bytes, mime, maxDimension, jpeg: true, ModelJpegQuality)
                             : new ImageRender(bytes, mime, 0, 0, false);

    private static string HelperPath =>
        Path.Combine(AppContext.BaseDirectory, "tools", "kb_image.py");

    private static ImageRender Run(byte[] bytes, string mime, int maxDimension,
                                   bool jpeg, int quality)
    {
        if (maxDimension <= 0 || !File.Exists(HelperPath))
            return new ImageRender(bytes, mime, 0, 0, false);

        var outPath = Path.Combine(Path.GetTempPath(),
                                   "kbimg-" + Guid.NewGuid().ToString("N") + ".out");
        try
        {
            var psi = new ProcessStartInfo("python3")
            {
                RedirectStandardInput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add(HelperPath);
            psi.ArgumentList.Add("--max");
            psi.ArgumentList.Add(maxDimension.ToString());
            psi.ArgumentList.Add("--out");
            psi.ArgumentList.Add(outPath);
            if (jpeg)
            {
                psi.ArgumentList.Add("--jpeg");
                psi.ArgumentList.Add("--quality");
                psi.ArgumentList.Add(quality.ToString());
            }

            using var process = Process.Start(psi)!;

            // The input goes in on stdin and the result comes back in a FILE, never on stdout:
            // pushing megabytes into a pipe while the child pushes megabytes back is the classic
            // way to deadlock two processes each waiting for the other to drain.
            using (var stdin = process.StandardInput.BaseStream)
                stdin.Write(bytes, 0, bytes.Length);

            var report = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(120_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return new ImageRender(bytes, mime, 0, 0, false);
            }
            if (process.ExitCode != 0 || !File.Exists(outPath))
                return new ImageRender(bytes, mime, 0, 0, false);

            var (width, height, changed, outMime) = ReadReport(report);

            // `changed: false` means the helper echoed the input, so keep OUR bytes: that is what
            // makes an image that already fits stay byte-identical, and a re-upload commit nothing.
            return changed
                ? new ImageRender(File.ReadAllBytes(outPath), outMime ?? (jpeg ? "image/jpeg" : mime),
                                  width, height, true)
                : new ImageRender(bytes, mime, width, height, false);
        }
        catch (Exception)
        {
            return new ImageRender(bytes, mime, 0, 0, false);
        }
        finally
        {
            try { File.Delete(outPath); } catch { /* nothing to remove */ }
        }
    }

    private static (int Width, int Height, bool Changed, string? Mime) ReadReport(string stderr)
    {
        foreach (var line in stderr.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] != '{') continue;

            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                return (root.TryGetProperty("width", out var w) ? w.GetInt32() : 0,
                        root.TryGetProperty("height", out var h) ? h.GetInt32() : 0,
                        root.TryGetProperty("changed", out var c) && c.GetBoolean(),
                        root.TryGetProperty("mime", out var m) ? m.GetString() : null);
            }
            catch (JsonException) { /* not the report line; keep looking */ }
        }
        return (0, 0, false, null);
    }
}
