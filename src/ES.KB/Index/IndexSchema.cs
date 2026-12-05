namespace ES.KB.Index;

/// <summary>
/// The existing index's shape, restated in one place.
///
/// Deliberately unchanged from kb_index.py — the index file is REUSED in place, so
/// this is a contract with the Python tooling that still runs (kb-reindex.timer,
/// kb_index.py over SSH) until the C# service takes the whole job over.
/// </summary>
public static class IndexSchema
{
    /// <summary>Must match kb_index.py's SCHEMA_VERSION.</summary>
    public const string Version = "2";

    // docs      - one row per document
    // chunks    - FTS5 (porter unicode61); rowid is the vector key
    // vecs      - float32 little-endian blobs, keyed by chunks.rowid
    // meta      - schema_version, embed_model, dim, built_at, docs, chunks
    public const string Meta = """
        CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT);
        CREATE TABLE IF NOT EXISTS docs(
            path TEXT PRIMARY KEY, title TEXT, mtime REAL, sha TEXT, nbytes INT
        );
        CREATE VIRTUAL TABLE IF NOT EXISTS chunks USING fts5(
            path UNINDEXED, heading, text, start_line UNINDEXED,
            tokenize='porter unicode61'
        );
        """;

    public const string Vecs = """
        CREATE TABLE IF NOT EXISTS vecs(rowid INTEGER PRIMARY KEY, dim INT, vec BLOB)
        """;

    public const string VecsIndex =
        "CREATE INDEX IF NOT EXISTS ix_vecs_dim ON vecs(dim)";
}

/// <summary>Directories the index walks, and the ones it must never walk.</summary>
public static class IndexScope
{
    public static readonly HashSet<string> SkipDirs =
        new(StringComparer.Ordinal) { ".git", ".index", "node_modules", "__pycache__" };

    public static readonly string[] Extensions = { ".md", ".markdown", ".txt" };

    public static bool IsIndexable(string fileName)
    {
        var lower = fileName.ToLowerInvariant();
        return Extensions.Any(lower.EndsWith);
    }
}
