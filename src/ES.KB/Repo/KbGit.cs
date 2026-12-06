using System.Diagnostics;
using System.Text;

namespace ES.KB.Repo;

public sealed record GitCommitInfo(
    string Sha, string Short, string Author, string Date, string Subject);

public sealed record GitFileChange(string Status, string Path);

public sealed record GitCommitWithFiles(
    string Sha, string Short, string Author, string Date, string Subject,
    IReadOnlyList<GitFileChange> Files);

/// <summary>
/// Git, spoken the way the existing service speaks it: one commit per write, the
/// acting user named in the message, and the repository's own configured identity as
/// the author (the repo on the KB host is configured for the business, so the author is
/// the estate and the MESSAGE says who acted — which is the honest split).
///
/// Output is parsed on the \x1f unit separator, exactly like the Python, so a subject
/// containing a comma or a tab cannot split a field.
/// </summary>
public sealed class KbGit(string root, int timeoutSeconds = 30)
{
    private const char Unit = '\x1f';

    private ProcessResult Run(params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(root);
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        if (!p.WaitForExit(timeoutSeconds * 1000))
        {
            try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
            return new ProcessResult(-1, stdout, "git timed out");
        }
        return new ProcessResult(p.ExitCode, stdout, stderr);
    }

    private sealed record ProcessResult(int Code, string Stdout, string Stderr);

    /// <summary>Stage the given paths and commit. Returns (short sha, error).</summary>
    public (string? Short, string? Error) Commit(IReadOnlyList<string> relPaths, string message)
    {
        // ⚠️ A corpus that is not a git repository is a NORMAL corpus — a fresh stack ships one — and
        // not a broken one. Treating "not a repo" as a commit failure turned every successful write
        // into a 500 saying "file written but not committed", which reads to an agent as "the write
        // failed" and sends it looking for a permissions problem that does not exist.
        if (Run("rev-parse", "--show-toplevel").Code != 0)
            return (null, null);

        var add = new List<string> { "add", "-A", "--" };
        add.AddRange(relPaths);
        var r = Run(add.ToArray());
        if (r.Code != 0) return (null, $"git add: {r.Stderr.Trim()}");

        r = Run("commit", "-q", "-m", message);
        if (r.Code != 0)
        {
            var output = (r.Stderr + r.Stdout).Trim();
            // nothing staged is not an error: the document is already exactly this
            if (output.Contains("nothing to commit") || output.Contains("no changes added"))
                return (null, null);
            return (null, $"git commit: {output}");
        }

        r = Run("rev-parse", "--short", "HEAD");
        return (r.Code == 0 ? r.Stdout.Trim() : null, null);
    }

    /// <summary>Commits that touched one document, newest first.</summary>
    public IReadOnlyList<GitCommitInfo> History(string rel, int limit = 50)
    {
        var r = Run("log", $"-n{limit}", "--follow",
                    $"--format=%H{Unit}%h{Unit}%an{Unit}%aI{Unit}%s", "--", rel);
        if (r.Code != 0) return Array.Empty<GitCommitInfo>();

        var outList = new List<GitCommitInfo>();
        foreach (var line in r.Stdout.Split('\n'))
        {
            var parts = line.TrimEnd('\r').Split(Unit);
            if (parts.Length == 5)
                outList.Add(new GitCommitInfo(parts[0], parts[1], parts[2], parts[3], parts[4]));
        }
        return outList;
    }

    /// <summary>File content at a revision, or null when there is no such blob.</summary>
    public string? ShowFile(string commit, string rel)
    {
        foreach (var spec in new[] { $"{commit}:{rel}", $"{commit}:./{rel}" })
        {
            var r = Run("show", spec);
            if (r.Code == 0) return r.Stdout;
        }
        return null;
    }

    /// <summary>Recent commits across the whole knowledge base, with the files each
    /// one touched.</summary>
    public IReadOnlyList<GitCommitWithFiles> Recent(int limit = 30)
    {
        var r = Run("log", $"-n{limit}", "--name-status",
                    $"--format=%x00%H{Unit}%h{Unit}%an{Unit}%aI{Unit}%s");
        if (r.Code != 0) return Array.Empty<GitCommitWithFiles>();

        var commits = new List<GitCommitWithFiles>();
        foreach (var chunk in r.Stdout.Split('\0'))
        {
            var lines = chunk.Trim('\n').Split('\n');
            if (lines.Length == 0 || lines[0].Length == 0) continue;

            var head = lines[0].Split(Unit);
            if (head.Length != 5) continue;

            var files = new List<GitFileChange>();
            foreach (var ln in lines.Skip(1))
            {
                var bits = ln.Split('\t');
                if (bits.Length >= 2 && bits[0].Trim().Length > 0)
                    files.Add(new GitFileChange(bits[0][..1], bits[^1]));
            }

            commits.Add(new GitCommitWithFiles(
                head[0], head[1], head[2], head[3], head[4], files));
        }
        return commits;
    }

    public static Encoding Utf8NoBom { get; } = new UTF8Encoding(false);
}
