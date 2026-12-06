using System.Diagnostics;
using ES.KB.Llm;
using ES.KB.Options;
using ES.KB.Repo;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ES.KB.UnitTests;

/// <summary>
/// The write path against a REAL throwaway git repository and a REAL index file.
///
/// This is the test that matters: it proves a document is written, committed with the
/// acting user's name, and made searchable — and that a stale write is refused rather
/// than clobbering the other writer. It runs offline because a fresh index records no
/// embed model, so the reindex takes the keyword path and never calls the embedding host.
/// </summary>
public class WritePathTests : IDisposable
{
    private readonly string _root;
    private readonly KbOptions _options;
    private readonly KbGit _git;
    private readonly KbWriteService _svc;

    public WritePathTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "kb-repo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        Git("init", "-q");
        Git("config", "user.email", "test@example.invalid");
        Git("config", "user.name", "Test");

        _options = new KbOptions
        {
            Root = _root,
            EmbedModel = "",          // no embed model recorded -> no network on reindex
            WriteEnabled = true,
            RefusePublicEdge = false,
        };
        _git = new KbGit(_root);
        var embed = new EmbedClient(new HttpClient(), _options);
        _svc = new KbWriteService(_options, _git, new KbIndexer(_options, embed));
    }

    [Fact]
    public async Task A_write_is_committed_named_and_searchable()
    {
        var result = await _svc.WriteFileAsync(
            "operations/written-by-test.md",
            "# Written by test\n\nA unique phrase: quokkazoo.\n",
            baseSha: null, note: "from the test suite", actor: "Jeli");

        Assert.True(result.Ok, result.Error);
        Assert.Equal("create", result.Action);
        Assert.NotNull(result.Commit);
        Assert.True(result.Reindexed, result.Reindex);

        // the file is on disk with the content that was sent
        var full = Path.Combine(_root, "operations", "written-by-test.md");
        Assert.Contains("quokkazoo", await File.ReadAllTextAsync(full));

        // the commit names who acted, in the message (the author is the repo identity)
        var message = Git("log", "-1", "--format=%B");
        Assert.Contains("for Jeli", message);
        Assert.Contains("from the test suite", message);

        // and it is searchable, which is the part a plain file write would miss
        using var con = new SqliteConnection($"Data Source={_options.DatabasePath}");
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM chunks WHERE path=$p";
        cmd.Parameters.AddWithValue("$p", "operations/written-by-test.md");
        Assert.True(Convert.ToInt64(cmd.ExecuteScalar()) > 0);

        using var docs = con.CreateCommand();
        docs.CommandText = "SELECT title FROM docs WHERE path=$p";
        docs.Parameters.AddWithValue("$p", "operations/written-by-test.md");
        Assert.Equal("Written by test", docs.ExecuteScalar() as string);
    }

    [Fact]
    public async Task A_stale_base_sha_is_refused_rather_than_clobbering()
    {
        var first = await _svc.WriteFileAsync("operations/race.md", "# One\n\nbody\n", null, null, "Jeli");
        Assert.True(first.Ok);

        var stale = await _svc.WriteFileAsync(
            "operations/race.md", "# Two\n\nother\n", "0000000000000000", null, "Jeli");
        Assert.False(stale.Ok);
        Assert.Equal(409, stale.Code);
        Assert.Equal(first.Sha, stale.CurrentSha);

        // and the document on disk is untouched
        Assert.Contains("# One", await File.ReadAllTextAsync(Path.Combine(_root, "operations", "race.md")));
    }

    [Fact]
    public async Task Update_requires_the_current_sha()
    {
        var first = await _svc.WriteFileAsync("operations/up.md", "# One\n\nbody\n", null, null, "Jeli");
        Assert.True(first.Ok);

        var noSha = await _svc.WriteFileAsync("operations/up.md", "# Two\n", null, null, "Jeli");
        Assert.Equal(409, noSha.Code);

        var withSha = await _svc.WriteFileAsync(
            "operations/up.md", "# Two\n\nbody\n", first.Sha, null, "Jeli");
        Assert.True(withSha.Ok);
        Assert.Equal("update", withSha.Action);
    }

    [Fact]
    public async Task A_delete_removes_the_file_from_the_index()
    {
        var created = await _svc.WriteFileAsync("operations/gone.md", "# Gone\n\nbody here\n", null, null, "Jeli");
        Assert.True(created.Ok);

        var deleted = await _svc.DeleteAsync("operations/gone.md", created.Sha, "Jeli");
        Assert.True(deleted.Ok, deleted.Error);
        Assert.Equal("delete", deleted.Action);
        Assert.False(File.Exists(Path.Combine(_root, "operations", "gone.md")));

        using var con = new SqliteConnection($"Data Source={_options.DatabasePath}");
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM docs WHERE path=$p";
        cmd.Parameters.AddWithValue("$p", "operations/gone.md");
        Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));
    }

    [Fact]
    public async Task The_guards_hold_before_anything_is_written()
    {
        var code = await _svc.WriteFileAsync("tools/kb_web.py", "print(1)", null, null, "Jeli");
        Assert.Equal(422, code.Code);
        Assert.False(File.Exists(Path.Combine(_root, "tools", "kb_web.py")));

        var name = await _svc.WriteFileAsync("operations/bad name.md", "x", null, null, "Jeli");
        Assert.Equal(422, name.Code);

        var binary = await _svc.WriteFileAsync("operations/nul.md", "a\0b", null, null, "Jeli");
        Assert.Equal(422, binary.Code);

        var huge = await _svc.WriteFileAsync(
            "operations/huge.md", new string('x', _options.MaxBodyBytes + 1), null, null, "Jeli");
        Assert.Equal(413, huge.Code);
    }

    [Fact]
    public async Task Move_and_revert_keep_the_index_honest()
    {
        var created = await _svc.WriteFileAsync("operations/from-here.md", "# v1\n\nbody\n", null, null, "Jeli");
        Assert.True(created.Ok);

        var moved = await _svc.MoveAsync("operations/from-here.md", "operations/to-here.md", "Jeli");
        Assert.True(moved.Ok, moved.Error);
        Assert.False(File.Exists(Path.Combine(_root, "operations", "from-here.md")));
        Assert.True(File.Exists(Path.Combine(_root, "operations", "to-here.md")));

        using var con = new SqliteConnection($"Data Source={_options.DatabasePath}");
        con.Open();
        using (var q = con.CreateCommand())
        {
            q.CommandText = "SELECT COUNT(*) FROM docs WHERE path=$p";
            q.Parameters.AddWithValue("$p", "operations/from-here.md");
            Assert.Equal(0L, Convert.ToInt64(q.ExecuteScalar()));
        }

        // Revert a DIFFERENT document back to its first revision. A revert names a
        // revision and a path, and the path has to exist IN that revision — which is
        // why a moved file cannot be reverted to a commit from before the move (and
        // why the guard above refuses that with "no such revision for that path").
        var first = await _svc.WriteFileAsync(
            "operations/revert-me.md", "# first\n\nbody\n", null, null, "Jeli");
        Assert.True(first.Ok, first.Error);

        var second = await _svc.WriteFileAsync(
            "operations/revert-me.md", "# second\n\nbody\n", first.Sha, null, "Jeli");
        Assert.True(second.Ok, second.Error);
        Assert.Contains("# second", await File.ReadAllTextAsync(Path.Combine(_root, "operations", "revert-me.md")));

        var reverted = await _svc.RevertAsync("operations/revert-me.md", first.Commit!, "Jeli");
        Assert.True(reverted.Ok, reverted.Error);
        Assert.Contains("# first", await File.ReadAllTextAsync(Path.Combine(_root, "operations", "revert-me.md")));
    }

    // ---------------------------------------------------------------- helpers

    private string Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(_root);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(30_000);
        return output;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }
}
