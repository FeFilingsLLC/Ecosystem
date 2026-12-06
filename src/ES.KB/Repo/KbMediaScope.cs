using System.Text;
using System.Text.RegularExpressions;

namespace ES.KB.Repo;

/// <summary>
/// What may be stored as an image, and the counterpart of KbWriteScope.
///
/// The corpus keeps images under ONE directory — <c>media/</c> — rather than beside each
/// document, so there is exactly one containment rule to get right and one place to look. A
/// document references an image as <c>![](/media/&lt;path&gt;)</c> and the service serves that path.
///
/// Deny-by-default, and every rule here has a reason:
///   * only <c>media/</c>, and only image types a browser renders inline;
///   * the NAME and the BYTES must agree. Resolve() checks the extension, Sniff() checks the
///     content's signature, and a caller must pass both — so a file called .png that is
///     really HTML is refused rather than stored and served back from this origin;
///   * any segment starting with "." is refused, which keeps .git/ and .index/ out without
///     naming them;
///   * symlinks anywhere in the chain are refused, and containment is re-checked after
///     resolution — the same two rules as the markdown scope.
///
/// Pure functions of (root, rel, bytes), so they can be tested without a filesystem beyond
/// the symlink check.
/// </summary>
public static class KbMediaScope
{
    /// <summary>The single directory images live in, relative to the corpus root.</summary>
    public const string MediaDir = "media";

    /// <summary>Types a browser renders inline.
    /// SVG is here on purpose rather than by accident: it is a legitimate format for a
    /// diagram, and the two ways it can bite are both closed — the endpoint serves it with
    /// a sandboxing CSP (an SVG opened directly is a DOCUMENT in this origin, and a document
    /// can run script), and the write path refuses bytes that do not look like SVG.</summary>
    public static readonly string[] AllowedExtensions =
        { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg" };

    private static readonly Regex FileNameRe = new(
        @"^[A-Za-z0-9][A-Za-z0-9._-]{0,80}\.(png|jpg|jpeg|gif|webp|svg)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>How many leading bytes Sniff needs. Enough for any signature here, and for an
    /// SVG whose &lt;svg&gt; sits behind a doctype, a licence comment or an XML declaration.</summary>
    public const int SniffBytes = 4096;

    /// <summary>Split a clean relative path, or null when it is not one. Same rules as
    /// KbWriteScope, so the two scopes cannot drift apart on what a clean path is.</summary>
    public static string[]? Parts(string? rel)
    {
        if (string.IsNullOrEmpty(rel) || rel.StartsWith('/') || rel.Contains('\\'))
            return null;

        var parts = rel.Split('/');
        foreach (var p in parts)
            if (p.Length == 0 || p == "." || p == ".." || p.StartsWith('.'))
                return null;
        return parts;
    }

    /// <summary>
    /// The full path this image would be written to, or the reason it may not be.
    /// Mirrors KbWriteScope's (path, reason) contract.
    /// </summary>
    public static (string? Full, string? Reason) Resolve(string root, string? rel)
    {
        var parts = Parts(rel);
        if (parts is null)
            return (null, "invalid path (use a clean relative path, no dot segments)");

        if (!string.Equals(parts[0], MediaDir, StringComparison.Ordinal))
            return (null, $"images live under {MediaDir}/ only, and a document refers to them as "
                          + $"/{MediaDir}/<path>");

        if (parts.Length < 2)
            return (null, $"give a filename inside {MediaDir}/, e.g. {MediaDir}/diagram.png");

        if (!FileNameRe.IsMatch(parts[^1]))
            return (null, "only image files are allowed (" + string.Join(" ", AllowedExtensions) + ")");

        // reject symlinks anywhere in the chain, then re-check containment
        var rootFull = Path.GetFullPath(root);
        var cur = rootFull;
        foreach (var p in parts)
        {
            cur = Path.Combine(cur, p);
            FileSystemInfo info = Directory.Exists(cur) ? new DirectoryInfo(cur) : new FileInfo(cur);
            if (info.LinkTarget is not null)
                return (null, "symlinks are not allowed");
        }

        var full = Path.GetFullPath(Path.Combine(rootFull, Path.Combine(parts)));
        // Relative comparison, not a prefix test — see KbWriteScope.Resolve for the bug a
        // prefix test hides when the root is "/" (which IsEligible passes on purpose).
        var outside = Path.GetRelativePath(rootFull, full);
        if (outside.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(outside))
            return (null, "path escapes the knowledge base");

        return (full, null);
    }

    /// <summary>Path-eligibility only, for a listing that must not touch the filesystem.</summary>
    public static bool IsEligible(string? rel) => Resolve("/", rel).Reason is null;

    /// <summary>
    /// What these bytes actually are, checked against the extension they were given. Returns
    /// the content type, or the reason to refuse. Passing here is a statement about the
    /// signature, not a scan of the content — the SVG case is handled by the CSP on the way
    /// out, not by pretending this can sanitise a document.
    /// </summary>
    public static (string? Mime, string? Reason) Sniff(ReadOnlySpan<byte> head, string extension)
    {
        var ext = extension.ToLowerInvariant();

        static bool StartsWith(ReadOnlySpan<byte> h, params byte[] sig)
            => h.Length >= sig.Length && h[..sig.Length].SequenceEqual(sig);

        static string Ascii(ReadOnlySpan<byte> h, int count)
            => Encoding.ASCII.GetString(h.Length > count ? h[..count].ToArray() : h.ToArray());

        switch (ext)
        {
            case ".png":
                return StartsWith(head, 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)
                    ? ("image/png", null)
                    : (null, "that file does not begin with a PNG signature");

            case ".jpg" or ".jpeg":
                return StartsWith(head, 0xFF, 0xD8, 0xFF)
                    ? ("image/jpeg", null)
                    : (null, "that file does not begin with a JPEG signature");

            case ".gif":
                var gif = Ascii(head, 6);
                return gif is "GIF87a" or "GIF89a"
                    ? ("image/gif", null)
                    : (null, "that file does not begin with a GIF signature");

            case ".webp":
                // RIFF....WEBP
                return StartsWith(head, 0x52, 0x49, 0x46, 0x46) && Ascii(head[8..], 4) == "WEBP"
                    ? ("image/webp", null)
                    : (null, "that file is not a RIFF/WEBP container");

            case ".svg":
                // SVG is text, so there is no signature — look for the root element, allowing
                // a BOM, an XML declaration, a doctype or a comment ahead of it.
                var text = Encoding.UTF8.GetString(head.ToArray()).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
                return text.Contains("<svg", StringComparison.OrdinalIgnoreCase)
                    ? ("image/svg+xml", null)
                    : (null, "that file does not look like SVG (no <svg> element found at the start)");

            default:
                return (null, "unsupported image type (" + extension + ")");
        }
    }

    /// <summary>A content tag for caching. Cheap on purpose: hashing a 4 MiB image on every
    /// request to serve a header would be the expensive part of the request.</summary>
    public static string ETag(long length, DateTime lastWriteUtc)
        => $"\"{length:x}-{lastWriteUtc.Ticks:x}\"";

    /// <summary>The content type for an extension, for LISTINGS — where nothing has been read,
    /// so nothing can be sniffed. Serving always re-sniffs the bytes instead of trusting this.</summary>
    public static string MimeFor(string extension) => extension.ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        _ => "application/octet-stream",
    };
}
