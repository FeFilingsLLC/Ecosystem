using System.Text.RegularExpressions;

namespace ES.KB.Repo;

/// <summary>
/// What may be written, ported from kb_web.py's resolve_writable().
///
/// Deny-by-default, and every rule here has a reason:
///   * markdown under the content directories, plus START_HERE.md — nothing else;
///   * tools/, web/ and deploy/ are refused with a message that says why, because
///     editing the service or its UI through the browser is how you lock yourself
///     out of it;
///   * the filename must be a SIMPLE .md filename (no leading dot, no path tricks);
///   * any segment starting with "." is refused, which is what keeps .git/ and
///     .index/ out without naming them;
///   * symlinks anywhere in the chain are refused, and containment is re-checked
///     after resolution.
///
/// This is a pure function of (root, rel) so it can be tested without a filesystem
/// beyond the symlink check.
/// </summary>
public static class KbWriteScope
{
    public static readonly string[] WritableDirs =
        { "company", "infrastructure", "operations", "products" };

    public static readonly string[] WritableRootFiles = { "START_HERE.md" };

    public static readonly string[] CodeDirs = { "tools", "web", "deploy" };

    private static readonly Regex FileNameRe =
        new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,80}\.md$", RegexOptions.Compiled);

    /// <summary>Split a clean relative path, or null when it is not one.</summary>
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
    /// The full path this relative path would write to, or the reason it may not.
    /// Mirrors the Python's (path, reason) contract so the API can return the same
    /// messages a caller already expects.
    /// </summary>
    public static (string? Full, string? Reason) Resolve(string root, string? rel)
    {
        var parts = Parts(rel);
        if (parts is null)
            return (null, "invalid path (use a clean relative path, no dot segments)");

        var first = parts[0];
        if (WritableDirs.Contains(first))
        {
            // fine
        }
        else if (parts.Length == 1 && WritableRootFiles.Contains(first))
        {
            // fine
        }
        else if (CodeDirs.Contains(first))
        {
            return (null, $"'{first}/' holds code and service units; edit it over SSH");
        }
        else
        {
            return (null, "only .md files under "
                          + string.Join(", ", WritableDirs.OrderBy(d => d, StringComparer.Ordinal))
                          + " (or START_HERE.md)");
        }

        if (!FileNameRe.IsMatch(parts[^1]))
            return (null, "only simple .md filenames are allowed");

        // reject symlinks anywhere in the chain, then re-check containment
        var rootFull = Path.GetFullPath(root);
        var cur = rootFull;
        foreach (var p in parts)
        {
            cur = Path.Combine(cur, p);
            FileSystemInfo info = Directory.Exists(cur)
                ? new DirectoryInfo(cur)
                : new FileInfo(cur);
            if (info.LinkTarget is not null)
                return (null, "symlinks are not allowed");
        }

        var full = Path.GetFullPath(Path.Combine(rootFull, Path.Combine(parts)));
        // Compared RELATIVELY, not by string prefix. A prefix test against
        // rootFull + separator looks for "//" when the root is "/", which made
        // IsEligible() — the one caller that passes "/" so it need not touch the filesystem —
        // answer FALSE for every path. It goes unnoticed because the other callers pass a real
        // root, where the prefix test happens to work.
        var outside = Path.GetRelativePath(rootFull, full);
        if (outside.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(outside))
            return (null, "path escapes the knowledge base");

        return (full, null);
    }

    /// <summary>Path-eligibility only, for /api/stat — which reports that a path
    /// cannot be written without saying whether the file exists.</summary>
    public static bool IsEligible(string? rel) => Resolve("/", rel).Reason is null;
}
