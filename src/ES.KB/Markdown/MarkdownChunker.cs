using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ES.KB.Markdown;

/// <summary>One heading-delimited passage of a document.</summary>
public sealed record MarkdownChunk(string Heading, string Text, int StartLine);

/// <summary>
/// Splits markdown the way the existing index does. This is a faithful port of
/// kb_index.py's chunk_markdown/doc_rows: the derived index is reused in place, so
/// the chunking has to match or the index would silently diverge from the documents.
///
/// Rules, all of them load-bearing:
///   * a chunk begins at a heading and carries the whole ancestor trail as a
///     breadcrumb ("H1 &gt; H2 &gt; H3"), because that breadcrumb is what /ask cites;
///   * text before the first heading is "(preamble)" starting at line 1;
///   * a chunk whose body strips to fewer than 3 characters is dropped;
///   * the document title is its first heading, or the filename.
/// </summary>
public static class MarkdownChunker
{
    private static readonly Regex HeadingRe =
        new(@"^(#{1,6})\s+(.*?)\s*$", RegexOptions.Compiled | RegexOptions.Multiline);

    public static string? FirstHeading(string text)
    {
        foreach (var line in Lines(text))
        {
            var m = HeadingRe.Match(line);
            if (m.Success) return m.Groups[2].Value;
        }
        return null;
    }

    /// <summary>The same 16-hex-character digest the index records, so a file on
    /// disk can be compared against the index without re-reading it twice.</summary>
    public static string ContentSha(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))
                  .ToLowerInvariant()[..16];

    public static string ShaOfFile(string full)
        => ContentSha(File.ReadAllText(full));

    public static IReadOnlyList<MarkdownChunk> Chunk(string text)
    {
        var chunks = new List<MarkdownChunk>();
        var stack = new List<(int Level, string Title)>();
        string? heading = null;
        var body = new StringBuilder();
        var startLine = 1;

        var lineNo = 0;
        foreach (var line in Lines(text))
        {
            lineNo++;
            var m = HeadingRe.Match(line);
            if (m.Success)
            {
                if (heading is not null)
                    chunks.Add(Build(heading, body.ToString(), startLine));

                var level = m.Groups[1].Value.Length;
                var title = m.Groups[2].Value;
                while (stack.Count > 0 && stack[^1].Level >= level) stack.RemoveAt(stack.Count - 1);
                stack.Add((level, title));

                heading = string.Join(" > ", stack.Select(s => s.Title));
                body.Clear();
                body.Append(title).Append('\n');
                startLine = lineNo;
            }
            else
            {
                if (heading is null)
                {
                    heading = "(preamble)";
                    startLine = 1;
                }
                body.Append(line).Append('\n');
            }
        }

        if (heading is not null)
            chunks.Add(Build(heading, body.ToString(), startLine));

        return chunks.Where(c => c.Text.Length >= 3).ToList();
    }

    private static MarkdownChunk Build(string heading, string body, int startLine)
        => new(heading, body.Trim(), startLine);

    /// <summary>Split on \n and drop a trailing \r, matching Python's splitlines()
    /// closely enough for markdown that came over git from Windows or Linux.</summary>
    private static IEnumerable<string> Lines(string text)
    {
        foreach (var raw in text.Split('\n'))
            yield return raw.EndsWith('\r') ? raw[..^1] : raw;
    }
}
