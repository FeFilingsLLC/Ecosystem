using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace ES.KB.Index;

/// <summary>A ranked retrieval hit, in the shape the HTTP API already returns.</summary>
public sealed record SearchHit(
    long RowId,
    string Path,
    string Heading,
    string Snippet,
    int StartLine,
    double Score,
    string Mode);

public sealed record DocRow(string Path, string Title, long Bytes);

public sealed record IndexHealth(long Docs, long Chunks, long Vectors);

/// <summary>
/// Reads the existing SQLite index. A connection per call, as the Python service
/// does — the index is small (a few thousand chunks) and a full rebuild replaces the
/// file atomically, so a long-lived reader handle is the wrong shape.
///
/// Vectors are brute-forced on purpose: cosine over every stored vector is
/// milliseconds at this size, and an ANN index would be a second structure to keep
/// consistent with a file that a Python process still writes.
/// </summary>
public sealed class SqliteKbIndex(string databasePath)
{
    private readonly string _db = databasePath;

    public double MinSimilarity { get; set; } = 0.45;

    private SqliteConnection Open()
    {
        var con = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _db,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        con.Open();
        return con;
    }

    public IndexHealth Health()
    {
        using var con = Open();
        return new IndexHealth(
            Scalar(con, "SELECT COUNT(*) FROM docs"),
            Scalar(con, "SELECT COUNT(*) FROM chunks"),
            HasVectors(con) ? Scalar(con, "SELECT COUNT(*) FROM vecs") : 0);
    }

    public bool HasVectors()
    {
        using var con = Open();
        return HasVectors(con);
    }

    private static bool HasVectors(SqliteConnection con)
    {
        try { return Scalar(con, "SELECT COUNT(*) FROM vecs") > 0; }
        catch (SqliteException) { return false; }
    }

    public string? ReadMeta(string key)
    {
        using var con = Open();
        try
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT value FROM meta WHERE key=$k";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as string;
        }
        catch (SqliteException) { return null; }
    }

    public IReadOnlyList<DocRow> Manifest()
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT path,title,nbytes FROM docs ORDER BY path";
        var rows = new List<DocRow>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add(new DocRow(r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1), r.GetInt64(2)));
        return rows;
    }

    // ------------------------------------------------------------ keyword

    /// <summary>
    /// BM25 over the FTS5 chunk table. User input becomes an OR of bare terms so no
    /// FTS5 query syntax can be injected from the query string. Column weights match
    /// the Python: heading 4, text 1, path and start_line 0.
    /// </summary>
    public IReadOnlyList<SearchHit> KeywordSearch(string q, int k)
    {
        var terms = Terms(q);
        if (terms.Count == 0) return Array.Empty<SearchHit>();

        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT rowid, path, heading, text, start_line,
                   bm25(chunks, 0.0, 4.0, 1.0, 0.0) AS score
            FROM chunks
            WHERE chunks MATCH $match
            ORDER BY score
            LIMIT $k
            """;
        cmd.Parameters.AddWithValue("$match", string.Join(" OR ", terms));
        cmd.Parameters.AddWithValue("$k", k);

        var hits = new List<SearchHit>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            hits.Add(new SearchHit(
                r.GetInt64(0), r.GetString(1), r.GetString(2),
                Snippet(r.GetString(3), terms), (int)r.GetInt64(4),
                Math.Round(-r.GetDouble(5), 4), "keyword"));
        }
        return hits;
    }

    // ------------------------------------------------------------ semantic

    /// <summary>
    /// Cosine similarity over the stored float32 vectors. The floor matters: without
    /// it cosine always returns a top-k, so /ask could never legitimately refuse.
    /// </summary>
    public IReadOnlyList<SearchHit> VectorSearch(string q, int k, float[] queryVector)
    {
        if (queryVector.Length == 0) return Array.Empty<SearchHit>();

        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT v.rowid, v.dim, v.vec, c.path, c.heading, c.text, c.start_line
            FROM vecs v JOIN chunks c ON c.rowid = v.rowid
            """;

        var terms = Terms(q);
        var scored = new List<(double Sim, SearchHit Hit)>();
        var qn = Math.Sqrt(queryVector.Sum(x => (double)x * x));
        if (qn <= 0) qn = 1.0;

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var v = ToFloats((byte[])r.GetValue(2));
            if (v.Length == 0) continue;

            double dot = 0, vv = 0;
            var len = Math.Min(v.Length, queryVector.Length);
            for (var i = 0; i < len; i++) { dot += (double)queryVector[i] * v[i]; vv += (double)v[i] * v[i]; }

            var vn = Math.Sqrt(vv);
            var sim = dot / (qn * (vn > 0 ? vn : 1.0));
            if (sim < MinSimilarity) continue;

            scored.Add((sim, new SearchHit(
                r.GetInt64(0), r.GetString(3), r.GetString(4),
                Snippet(r.GetString(5), terms), (int)r.GetInt64(6),
                Math.Round(sim, 4), "semantic")));
        }

        return scored.OrderByDescending(x => x.Sim).Take(k).Select(x => x.Hit).ToList();
    }

    // ------------------------------------------------------------ hybrid

    /// <summary>
    /// Reciprocal-rank fusion of the keyword and semantic lists (RRF, k=60) — the same
    /// fusion the Python uses, so rank ordering does not shift under the rewrite.
    ///
    /// The query vector is resolved by the caller (embedding is async and networked);
    /// a null vector means semantic ranking is unavailable, and the note says why.
    /// </summary>
    public (IReadOnlyList<SearchHit> Hits, string? Note) HybridSearch(
        string q, int k, string mode, float[]? queryVector, string? embedNote = null)
    {
        if (mode == "keyword" || !HasVectors())
            return (KeywordSearch(q, k), null);

        if (mode == "semantic")
        {
            if (queryVector is null)
                return (Array.Empty<SearchHit>(), embedNote ?? "no query vector");
            return (VectorSearch(q, k, queryVector), embedNote);
        }

        var kw = KeywordSearch(q, k * 2);
        var sem = queryVector is null
            ? Array.Empty<SearchHit>()
            : VectorSearch(q, k * 2, queryVector);

        var fused = new Dictionary<long, (SearchHit Hit, double Score)>();
        foreach (var list in new[] { kw, sem })
        {
            for (var rank = 0; rank < list.Count; rank++)
            {
                var hit = list[rank];
                var add = 1.0 / (60 + rank);
                fused[hit.RowId] = fused.TryGetValue(hit.RowId, out var cur)
                    ? (cur.Hit, cur.Score + add)
                    : (hit with { Mode = "hybrid" }, add);
            }
        }

        var ranked = fused.Values
            .OrderByDescending(x => x.Score)
            .Take(k)
            .Select(x => x.Hit with { Score = Math.Round(x.Score, 4) })
            .ToList();
        return (ranked, embedNote);
    }

    // ------------------------------------------------------------ ask context

    /// <summary>
    /// Full text of the given chunks. /ask must send whole passages: the 320-char
    /// snippet is centred on a matched term and clips the very sentence that answers
    /// the question, which makes the model refuse (or guess) on a passage that does
    /// contain the answer.
    /// </summary>
    public Dictionary<long, string> ChunkTexts(IEnumerable<long> rowIds, int limit = 4000)
    {
        var outMap = new Dictionary<long, string>();
        using var con = Open();
        foreach (var rid in rowIds)
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT text FROM chunks WHERE rowid=$r";
            cmd.Parameters.AddWithValue("$r", rid);
            if (cmd.ExecuteScalar() is string s)
                outMap[rid] = s.Length > limit ? s[..limit] : s;
        }
        return outMap;
    }

    // ------------------------------------------------------------ helpers

    private static long Scalar(SqliteConnection con, string sql)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    internal static List<string> Terms(string q) =>
        Regex.Matches(q, @"[A-Za-z0-9_]+")
             .Select(m => m.Value)
             .Where(t => t.Length > 1)
             .Distinct()
             .ToList();

    /// <summary>Port of the Python snippet(): centre a 320-char window on the first
    /// matched term, and only then mark it as clipped.</summary>
    internal static string Snippet(string text, IReadOnlyList<string> terms, int width = 320)
    {
        var low = text.ToLowerInvariant();
        var pos = -1;
        foreach (var t in terms)
        {
            pos = low.IndexOf(t.ToLowerInvariant(), StringComparison.Ordinal);
            if (pos >= 0) break;
        }
        if (pos < 0)
            return text.Length <= width ? text.Trim() : text[..width].Trim();

        var start = Math.Max(0, pos - width / 3);
        var slice = text.Substring(start, Math.Min(width, text.Length - start)).Trim();
        return (start > 0 ? "..." : "") + slice + "...";
    }

    /// <summary>float32 little-endian — the format array('f').tobytes() produced.</summary>
    internal static float[] ToFloats(byte[] blob)
    {
        var v = new float[blob.Length / 4];
        for (var i = 0; i < v.Length; i++)
            v[i] = BitConverter.ToSingle(blob, i * 4);
        return v;
    }

    internal static byte[] ToBlob(float[] v)
    {
        var b = new byte[v.Length * 4];
        Buffer.BlockCopy(v, 0, b, 0, b.Length);
        return b;
    }
}
