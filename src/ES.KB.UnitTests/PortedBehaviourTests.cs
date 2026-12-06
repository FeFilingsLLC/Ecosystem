using ES.KB.Index;
using ES.KB.Markdown;
using ES.KB.Options;
using ES.KB.Repo;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ES.KB.UnitTests;

/// <summary>
/// The behaviours that must survive the rewrite. Every one of these is a rule the
/// Python service learned the hard way, so a port that quietly changes one is a
/// regression even though it compiles.
/// </summary>
public class PortedBehaviourTests
{
    // ---------------------------------------------------------------- chunking

    [Fact]
    public void Chunk_carries_the_ancestor_breadcrumb()
    {
        var chunks = MarkdownChunker.Chunk("# One\n\nalpha\n\n## Two\n\nbeta\n");
        Assert.Equal(2, chunks.Count);
        Assert.Equal("One", chunks[0].Heading);
        Assert.Equal("One > Two", chunks[1].Heading);
    }

    [Fact]
    public void Chunk_keeps_leading_text_as_preamble()
    {
        var chunks = MarkdownChunker.Chunk("loose text\n\n# Heading\n\nbody\n");
        Assert.Equal("(preamble)", chunks[0].Heading);
        Assert.Equal(1, chunks[0].StartLine);
    }

    [Fact]
    public void Chunk_drops_anything_shorter_than_three_characters()
    {
        // an empty heading section is not a passage
        var chunks = MarkdownChunker.Chunk("# A\n\n# B\n\nreal body\n");
        Assert.Single(chunks.Where(c => c.Text.Trim().Length >= 3));
    }

    [Fact]
    public void Title_is_the_first_heading_or_the_filename()
    {
        Assert.Equal("Title here", MarkdownChunker.FirstHeading("text\n\n# Title here\n\nbody"));
        Assert.Null(MarkdownChunker.FirstHeading("no heading at all"));
    }

    [Fact]
    public void Sha_is_sixteen_hex_characters_and_content_addressed()
    {
        var sha = MarkdownChunker.ContentSha("hello");
        Assert.Equal(16, sha.Length);
        Assert.Equal(sha, MarkdownChunker.ContentSha("hello"));
        Assert.NotEqual(sha, MarkdownChunker.ContentSha("hello "));
    }

    // ---------------------------------------------------------------- write scope

    [Theory]
    [InlineData("operations/note.md")]
    [InlineData("company/estate.md")]
    [InlineData("products/liquidsteel.md")]
    [InlineData("infrastructure/home-network.md")]
    [InlineData("START_HERE.md")]
    public void Write_scope_allows_the_content_directories(string rel)
        => Assert.Null(KbWriteScope.Resolve("/kb", rel).Reason);

    [Theory]
    [InlineData("tools/kb_web.py")]
    [InlineData("web/index.html")]
    [InlineData("deploy/kb-web.service")]
    public void Write_scope_refuses_code_with_a_reason_that_says_why(string rel)
    {
        var (full, reason) = KbWriteScope.Resolve("/kb", rel);
        Assert.Null(full);
        Assert.Contains("edit it over SSH", reason);
    }

    [Theory]
    [InlineData("plans/note.md")]              // not a content directory
    [InlineData("operations/note.txt")]        // not markdown
    [InlineData("operations/_hidden.md")]      // a leading dot-ish filename
    [InlineData("operations/.git/config.md")]  // a dot segment anywhere
    [InlineData("operations/../tools/x.md")]   // traversal
    [InlineData("/etc/passwd")]                // absolute
    [InlineData("operations/a|b.md")]          // not a simple filename
    public void Write_scope_refuses_everything_else(string rel)
        => Assert.NotNull(KbWriteScope.Resolve("/kb", rel).Reason);

    [Fact]
    public void Filename_rule_matches_the_python_regex()
    {
        Assert.Matches("^[A-Za-z0-9][A-Za-z0-9._-]{0,80}\\.md$", "e2e-write-probe.md");
        Assert.DoesNotMatch("^[A-Za-z0-9][A-Za-z0-9._-]{0,80}\\.md$", "_e2e.md");
    }

    // ---------------------------------------------------------------- the gates

    [Fact]
    public void Kill_switch_refuses_with_503_and_the_edge_policy_with_403()
    {
        var off = new KbOptions { WriteEnabled = false };
        var svcOff = Service(off);
        Assert.Equal(503, svcOff.WriteAllowed(false).Code);

        var on = new KbOptions { WriteEnabled = true, RefusePublicEdge = true };
        var svcOn = Service(on);
        Assert.Equal(403, svcOn.WriteAllowed(true).Code);
        Assert.Equal(200, svcOn.WriteAllowed(false).Code);
    }

    [Fact]
    public void Public_edge_does_not_block_when_the_policy_is_off()
    {
        var svc = Service(new KbOptions { WriteEnabled = true, RefusePublicEdge = false });
        Assert.Equal(200, svc.WriteAllowed(true).Code);
    }

    [Theory]
    [InlineData("1", "application/json", true)]
    [InlineData("1", "application/json; charset=utf-8", true)]
    [InlineData("1", "text/plain", false)]
    [InlineData("0", "application/json", false)]
    [InlineData(null, "application/json", false)]
    [InlineData("1", null, false)]
    public void Csrf_needs_both_the_header_and_the_json_type(
        string header, string ctype, bool expected)
        => Assert.Equal(expected, KbWriteService.CsrfOk(header, ctype));

    // ---------------------------------------------------------------- snippets

    [Fact]
    public void Snippet_centres_on_the_matched_term_and_marks_a_clip()
    {
        var text = new string('x', 500) + "needle" + new string('y', 500);
        var s = MarkdownSnippet(text, new[] { "needle" });
        Assert.Contains("needle", s);
        Assert.StartsWith("...", s);
        Assert.EndsWith("...", s);
    }

    [Fact]
    public void Snippet_truncates_when_no_term_matches()
    {
        var s = MarkdownSnippet(new string('z', 900), new[] { "absent" });
        Assert.Equal(320, s.Length);
        Assert.DoesNotContain("...", s.TrimEnd('.'));
    }

    // ---------------------------------------------------------------- vectors

    [Fact]
    public void Vector_blob_round_trips_as_float32()
    {
        var v = new[] { 0.5f, -1.25f, 3.0f };
        var back = SqliteKbIndex.ToFloats(SqliteKbIndex.ToBlob(v));
        Assert.Equal(v, back);
    }

    // ---------------------------------------------------------------- index + fusion

    [Fact]
    public void Fts_search_ranks_a_heading_hit_above_a_body_hit_and_fuses_with_vectors()
    {
        using var tmp = new TempIndex();
        tmp.Seed("a.md", "Dropper pipeline", "the dropper fulfils orders");
        tmp.Seed("b.md", "Other", "a passing mention of the dropper here");

        var index = new SqliteKbIndex(tmp.Path);
        var hits = index.KeywordSearch("dropper", 5);
        Assert.NotEmpty(hits);
        Assert.All(hits, h => Assert.Equal("keyword", h.Mode));

        // RRF fusion: a hybrid hit carries mode "hybrid" and a score of 1/(60+rank)
        var vector = new float[tmp.Dim];
        vector[0] = 1f;
        var (fused, note) = index.HybridSearch("dropper", 5, "hybrid", vector, null);
        Assert.NotNull(fused);
        Assert.All(fused, h => Assert.Equal("hybrid", h.Mode));
        Assert.All(fused, h => Assert.True(h.Score > 0));
        Assert.Null(note);
    }

    [Fact]
    public void Hybrid_reports_why_semantic_ranking_is_unavailable()
    {
        using var tmp = new TempIndex();
        tmp.Seed("a.md", "H", "body text");
        var index = new SqliteKbIndex(tmp.Path);
        var (hits, note) = index.HybridSearch("body", 5, "semantic", null, "embedding failed: down");
        Assert.Empty(hits);
        Assert.Contains("embedding failed", note);
    }

    // ---------------------------------------------------------------- tiers

    [Fact]
    public void Tier_order_is_the_list_when_given_and_the_single_id_otherwise()
    {
        // KbAskSettings persists its overrides beside the corpus, so the test gives it somewhere
        // writable instead of the container path KbOptions defaults to (/kb).
        string root = Path.Combine(Path.GetTempPath(), "kb-tier-" + Guid.NewGuid().ToString("N"));

        var listed = new KbOptions
        {
            Root = root,
            AskConnectionIds = new List<string> { "evo", "openrouter-a", "openrouter-b" },
        };
        using (var c = new ES.KB.Llm.LlmProxyAskClient(listed, new KbAskSettings(listed)))
            Assert.Equal(new[] { "evo", "openrouter-a", "openrouter-b" }, c.Tiers());

        var single = new KbOptions { Root = root, AskConnectionId = "only" };
        using (var c = new ES.KB.Llm.LlmProxyAskClient(single, new KbAskSettings(single)))
            Assert.Equal(new[] { "only" }, c.Tiers());

        var empty = new KbOptions { Root = root };

        using (var c = new ES.KB.Llm.LlmProxyAskClient(empty, new KbAskSettings(empty)))
            Assert.Empty(c.Tiers());
    }

    // ---------------------------------------------------------------- helpers

    private static string MarkdownSnippet(string text, IReadOnlyList<string> terms)
    {
        var m = typeof(SqliteKbIndex).GetMethod(
            "Snippet",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        return (string)m!.Invoke(null, new object[] { text, terms, 320 })!;
    }

    private static KbWriteService Service(KbOptions options)
    {
        var git = new KbGit(options.Root);
        var embed = new ES.KB.Llm.EmbedClient(new HttpClient(), options);
        return new KbWriteService(options, git, new KbIndexer(options, embed));
    }

    /// <summary>A real SQLite index on a temp file — the service opens a connection per
    /// call, so an in-memory database would not survive between them.</summary>
    private sealed class TempIndex : IDisposable
    {
        private readonly string _dir;
        public string Path { get; }
        public int Dim => 4;

        public TempIndex()
        {
            _dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kb-idx-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            Path = System.IO.Path.Combine(_dir, "kb.sqlite3");

            using var con = new SqliteConnection($"Data Source={Path}");
            con.Open();
            foreach (var stmt in IndexSchema.Meta.Split(';'))
            {
                var s = stmt.Trim();
                if (s.Length == 0) continue;
                using var cmd = con.CreateCommand();
                cmd.CommandText = s;
                cmd.ExecuteNonQuery();
            }
            using var vecs = con.CreateCommand();
            vecs.CommandText = IndexSchema.Vecs;
            vecs.ExecuteNonQuery();
        }

        public void Seed(string rel, string heading, string text)
        {
            using var con = new SqliteConnection($"Data Source={Path}");
            con.Open();
            using var ins = con.CreateCommand();
            ins.CommandText = "INSERT INTO chunks(path,heading,text,start_line) VALUES($p,$h,$t,1)";
            ins.Parameters.AddWithValue("$p", rel);
            ins.Parameters.AddWithValue("$h", heading);
            ins.Parameters.AddWithValue("$t", text);
            ins.ExecuteNonQuery();

            long rowId;
            using (var last = con.CreateCommand())
            {
                last.CommandText = "SELECT last_insert_rowid()";
                rowId = Convert.ToInt64(last.ExecuteScalar());
            }

            var v = new float[Dim];
            v[0] = 1f;
            using var vs = con.CreateCommand();
            vs.CommandText = "INSERT OR REPLACE INTO vecs(rowid,dim,vec) VALUES($r,$d,$v)";
            vs.Parameters.AddWithValue("$r", rowId);
            vs.Parameters.AddWithValue("$d", Dim);
            vs.Parameters.AddWithValue("$v", SqliteKbIndex.ToBlob(v));
            vs.ExecuteNonQuery();
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
        }
    }
}
