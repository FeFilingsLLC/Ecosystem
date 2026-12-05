using ES.KB.Index;
using ES.KB.Llm;
using ES.KB.Markdown;
using ES.KB.Options;
using Microsoft.Data.Sqlite;

namespace ES.KB.Repo;

public sealed record ReindexResult(bool Ok, string Detail);

/// <summary>
/// Incremental reindex of one document — the C# port of kb_index.py's reindex_one,
/// and the piece that lets the write path stay honest: a document is not written
/// until it is committed and searchable.
///
/// It writes the SAME tables the Python tooling writes, which is why the index can
/// stay in place. The embedding model is read from meta.embed_model and preserved:
/// re-embedding with a different model would leave the index half in one vector
/// space, and a plain rebuild must never silently drop every vector.
/// </summary>
public sealed class KbIndexer(KbOptions options, EmbedClient embed)
{
    private const int EmbedBatch = 16;

    /// <summary>Refresh one document in place, or drop it when the file is gone.</summary>
    public async Task<ReindexResult> ReindexPathAsync(string rel, CancellationToken ct = default)
    {
        try
        {
            using var con = new SqliteConnection($"Data Source={options.DatabasePath}");
            con.Open();
            ApplySchema(con);   // the same idempotent schema the Python applies on every call

            var embedModel = ReadMeta(con, "embed_model") ?? "";
            var full = Path.Combine(options.Root, rel);

            using var tx = con.BeginTransaction();

            // drop the old rows for this document first
            var oldRowIds = new List<long>();
            using (var q = con.CreateCommand())
            {
                q.CommandText = "SELECT rowid FROM chunks WHERE path=$p";
                q.Parameters.AddWithValue("$p", rel);
                using var r = q.ExecuteReader();
                while (r.Read()) oldRowIds.Add(r.GetInt64(0));
            }
            if (oldRowIds.Count > 0)
            {
                using var mk = con.CreateCommand();
                mk.CommandText = IndexSchema.Vecs;
                mk.ExecuteNonQuery();
                foreach (var rid in oldRowIds)
                {
                    using var del = con.CreateCommand();
                    del.CommandText = "DELETE FROM vecs WHERE rowid=$r";
                    del.Parameters.AddWithValue("$r", rid);
                    del.ExecuteNonQuery();
                }
            }
            Exec(con, "DELETE FROM chunks WHERE path=$p", ("$p", rel));
            Exec(con, "DELETE FROM docs WHERE path=$p", ("$p", rel));

            var action = "removed";
            // Same list we just dropped: for a deletion this IS how many chunks went, and
            // reporting 0 here made the write API answer "removed 0 chunks" about a
            // deletion that had plainly removed one. Overwritten below when the file is
            // still there and the call is an (re)index.
            var newChunks = oldRowIds.Count;
            var digest = MarkdownChunker.ContentSha("");

            if (File.Exists(full))
            {
                var text = File.ReadAllText(full);
                var title = MarkdownChunker.FirstHeading(text) ?? Path.GetFileName(rel);
                digest = MarkdownChunker.ContentSha(text);
                var chunks = MarkdownChunker.Chunk(text);

                Exec(con, """
                    INSERT OR REPLACE INTO docs(path,title,mtime,sha,nbytes)
                    VALUES($p,$t,$m,$s,$n)
                    """,
                    ("$p", rel), ("$t", (object?)title ?? DBNull.Value),
                    ("$m", new DateTimeOffset(File.GetLastWriteTimeUtc(full))
                              .ToUnixTimeSeconds()),
                    ("$s", digest), ("$n", text.Length));

                var pending = new List<(long RowId, string Text)>();
                foreach (var c in chunks)
                {
                    using var ins = con.CreateCommand();
                    ins.CommandText =
                        "INSERT INTO chunks(path,heading,text,start_line) VALUES($p,$h,$t,$l)";
                    ins.Parameters.AddWithValue("$p", rel);
                    ins.Parameters.AddWithValue("$h", c.Heading);
                    ins.Parameters.AddWithValue("$t", c.Text);
                    ins.Parameters.AddWithValue("$l", c.StartLine);
                    ins.ExecuteNonQuery();
                    pending.Add((LastRowId(con), c.Heading + "\n" + c.Text));
                }

                newChunks = chunks.Count;
                action = "indexed";

                if (embedModel.Length > 0 && pending.Count > 0)
                    await EmbedAndStoreAsync(con, embedModel, pending, ct);
            }

            var nd = Scalar(con, "SELECT COUNT(*) FROM docs");
            var nc = Scalar(con, "SELECT COUNT(*) FROM chunks");
            Meta(con, "built_at", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
            Meta(con, "docs", nd.ToString());
            Meta(con, "chunks", nc.ToString());

            tx.Commit();
            return new ReindexResult(true, $"{action} {newChunks} chunks ({nd} docs/{nc} chunks)");
        }
        catch (Exception e)
        {
            return new ReindexResult(false, e.Message);
        }
    }

    private async Task<int> EmbedAndStoreAsync(
        SqliteConnection con, string embedModel,
        IReadOnlyList<(long RowId, string Text)> pending, CancellationToken ct)
    {
        using var mk = con.CreateCommand();
        mk.CommandText = IndexSchema.Vecs;
        mk.ExecuteNonQuery();

        var dim = 0;
        for (var i = 0; i < pending.Count; i += EmbedBatch)
        {
            var batch = pending.Skip(i).Take(EmbedBatch).ToList();
            var vectors = await embed.EmbedManyAsync(batch.Select(b => b.Text).ToList(), ct);
            for (var j = 0; j < batch.Count && j < vectors.Count; j++)
            {
                dim = vectors[j].Length;
                using var ins = con.CreateCommand();
                ins.CommandText = "INSERT OR REPLACE INTO vecs(rowid,dim,vec) VALUES($r,$d,$v)";
                ins.Parameters.AddWithValue("$r", batch[j].RowId);
                ins.Parameters.AddWithValue("$d", dim);
                ins.Parameters.AddWithValue("$v", SqliteKbIndex.ToBlob(vectors[j]));
                ins.ExecuteNonQuery();
            }
        }

        if (dim > 0)
        {
            using var ix = con.CreateCommand();
            ix.CommandText = IndexSchema.VecsIndex;
            ix.ExecuteNonQuery();
        }

        return dim;
    }

    // ---------------------------------------------------------------- full rebuild

    public sealed record RebuildResult(
        bool Ok, bool Embedded, string EmbedModel, int Dim, int Docs, int Chunks, string Detail);

    /// <summary>
    /// Full rebuild into a temp file and then an atomic rename, so a reader sees the
    /// old index or the new one and never a half-built one — a mid-build crash cannot
    /// leave the service with no index at all.
    ///
    /// The embedding mode is preserved from meta unless explicitly overridden. That
    /// guard is the whole reason meta.embed_model exists: a plain rebuild that quietly
    /// dropped every vector would leave semantic search dead while every count still
    /// looked healthy.
    /// </summary>
    public async Task<RebuildResult> RebuildAsync(
        bool? embedOverride = null, CancellationToken ct = default)
    {
        var prevModel = ReadMetaFromFile(options.DatabasePath, "embed_model") ?? "";
        var doEmbed = embedOverride ?? prevModel.Length > 0;
        // Preserve the RECORDED model even when the caller overrides the on/off switch:
        // re-embedding the corpus with a different model would leave the index half in
        // one vector space and half in another.
        var model = doEmbed ? (prevModel.Length > 0 ? prevModel : options.EmbedModel) : "";

        var dir = Path.GetDirectoryName(Path.GetFullPath(options.DatabasePath)) ?? ".";
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".kb-index-{Guid.NewGuid():N}.tmp");

        var docs = 0;
        var chunks = 0;
        var dim = 0;
        try
        {
            using (var con = new SqliteConnection($"Data Source={tmp}"))
            {
                con.Open();
                ApplySchema(con);

                var pending = new List<(long RowId, string Text)>();
                foreach (var (full, rel) in EnumerateDocuments())
                {
                    string text;
                    try { text = File.ReadAllText(full); }
                    catch (IOException) { continue; }   // vanished mid-walk: skip it

                    var title = MarkdownChunker.FirstHeading(text) ?? Path.GetFileName(rel);
                    Exec(con, """
                        INSERT OR REPLACE INTO docs(path,title,mtime,sha,nbytes)
                        VALUES($p,$t,$m,$s,$n)
                        """,
                        ("$p", rel), ("$t", title),
                        ("$m", new DateTimeOffset(File.GetLastWriteTimeUtc(full)).ToUnixTimeSeconds()),
                        ("$s", MarkdownChunker.ContentSha(text)), ("$n", text.Length));

                    foreach (var c in MarkdownChunker.Chunk(text))
                    {
                        Exec(con, "INSERT INTO chunks(path,heading,text,start_line) VALUES($p,$h,$t,$l)",
                            ("$p", rel), ("$h", c.Heading), ("$t", c.Text), ("$l", c.StartLine));
                        pending.Add((LastRowId(con), c.Heading + "\n" + c.Text));
                        chunks++;
                    }
                    docs++;
                }

                if (doEmbed && pending.Count > 0)
                    dim = await EmbedAndStoreAsync(con, model, pending, ct);

                Meta(con, "schema_version", IndexSchema.Version);
                Meta(con, "embed_model", model);
                Meta(con, "dim", dim.ToString());
                Meta(con, "built_at", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
                Meta(con, "docs", docs.ToString());
                Meta(con, "chunks", chunks.ToString());
                Exec(con, "PRAGMA optimize");
            }

            File.Move(tmp, options.DatabasePath, overwrite: true);   // atomic on Linux
            return new RebuildResult(true, doEmbed, model, dim, docs, chunks,
                $"indexed {docs} docs / {chunks} chunks"
                + (doEmbed ? $" @ {dim}d" : " (keyword only)"));
        }
        catch (Exception e)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
            return new RebuildResult(false, doEmbed, model, dim, docs, chunks, e.Message);
        }
    }

    // ---------------------------------------------------------------- changed-only

    /// <summary>
    /// Refresh only the documents whose content differs from the index.
    ///
    /// This is what makes an edit made outside the web client — over SSH, or by a git
    /// pull — become searchable without paying for a full rebuild, and it is a cheap
    /// near-no-op when nothing has changed, which is what makes it safe to run from a
    /// timer.
    /// </summary>
    public async Task<(List<string> Changed, List<string> Removed)> ReindexChangedAsync(
        CancellationToken ct = default)
    {
        var indexed = new Dictionary<string, string>(StringComparer.Ordinal);
        if (File.Exists(options.DatabasePath))
        {
            using var con = new SqliteConnection($"Data Source={options.DatabasePath}");
            con.Open();
            using var q = con.CreateCommand();
            q.CommandText = "SELECT path, sha FROM docs";
            using var r = q.ExecuteReader();
            while (r.Read())
                indexed[r.GetString(0)] = r.IsDBNull(1) ? "" : r.GetString(1);
        }

        var disk = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (full, rel) in EnumerateDocuments())
        {
            try { disk[rel] = MarkdownChunker.ContentSha(File.ReadAllText(full)); }
            catch (IOException) { }
        }

        var changed = disk
            .Where(kv => !indexed.TryGetValue(kv.Key, out var sha) || sha != kv.Value)
            .Select(kv => kv.Key).OrderBy(p => p, StringComparer.Ordinal).ToList();
        var removed = indexed.Keys
            .Where(p => !disk.ContainsKey(p)).OrderBy(p => p, StringComparer.Ordinal).ToList();

        foreach (var rel in changed.Concat(removed))
            await ReindexPathAsync(rel, ct);

        return (changed, removed);
    }

    /// <summary>
    /// The documents the index walks: markdown and text under the root, hidden and
    /// skipped directories pruned. Order matters only for determinism in tests.
    /// </summary>
    private IEnumerable<(string Full, string Rel)> EnumerateDocuments()
    {
        var root = Path.GetFullPath(options.Root);
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] subdirs;
            string[] files;
            try
            {
                subdirs = Directory.GetDirectories(dir);
                files = Directory.GetFiles(dir);
            }
            catch (IOException) { continue; }

            foreach (var d in subdirs)
            {
                var name = Path.GetFileName(d);
                if (name.StartsWith('.') || IndexScope.SkipDirs.Contains(name)) continue;
                stack.Push(d);
            }

            foreach (var f in files.OrderBy(p => p, StringComparer.Ordinal))
            {
                if (!IndexScope.IsIndexable(f)) continue;
                yield return (f, Path.GetRelativePath(root, f));
            }
        }
    }

    private static void ApplySchema(SqliteConnection con)
    {
        // FTS5's CREATE VIRTUAL TABLE must be its own statement, so split on ';'
        foreach (var stmt in IndexSchema.Meta.Split(';'))
        {
            var s = stmt.Trim();
            if (s.Length == 0) continue;
            using var one = con.CreateCommand();
            one.CommandText = s;
            one.ExecuteNonQuery();
        }
    }

    /// <summary>Read one meta value straight from a database file, or null.</summary>
    private static string? ReadMetaFromFile(string dbPath, string key)
    {
        if (!File.Exists(dbPath)) return null;
        try
        {
            using var con = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
            con.Open();
            return ReadMeta(con, key);
        }
        catch
        {
            // absent, unreadable or a legacy index without a meta table — the caller
            // treats all three the same way, as "nothing recorded"
            return null;
        }
    }

    private static long LastRowId(SqliteConnection con)
    {
        // Microsoft.Data.Sqlite exposes the last rowid as a query, not a property
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT last_insert_rowid()";
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    private static string? ReadMeta(SqliteConnection con, string key)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key=$k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    private static void Meta(SqliteConnection con, string key, string value)
        => Exec(con, "INSERT OR REPLACE INTO meta(key,value) VALUES($k,$v)", ("$k", key), ("$v", value));

    private static void Exec(SqliteConnection con, string sql, params (string Name, object? Value)[] ps)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in ps)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection con, string sql)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }
}
