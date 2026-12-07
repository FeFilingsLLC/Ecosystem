using ES.Engine.Package;
using ES.Engine.Service;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

namespace ES.Engine.UnitTests;

/// <summary>
/// The package rules: what may travel, what an import writes, and what a zip must never be allowed
/// to do. Every case here is a file somebody will hand to another engine.
/// </summary>
public sealed class SkillPackageTests : IDisposable
{
    private readonly string _root;

    public SkillPackageTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "eskill-" + Guid.NewGuid().ToString("N").Substring(0, 10));
        Directory.CreateDirectory(Path.Combine(_root, "skills"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* a leftover temp tree fails nothing */ }
    }

    private string Skills => Path.Combine(_root, "skills");

    private string MakeSkill(string id, params (string Path, string Content)[] files)
    {
        string dir = Path.Combine(Skills, id);
        Directory.CreateDirectory(dir);

        Directory.CreateDirectory(Path.Combine(dir, "scripts"));
        Directory.CreateDirectory(Path.Combine(dir, "references"));

        File.WriteAllText(Path.Combine(dir, "SKILL.md"),
            "---\nname: " + id + "\ndescription: test skill\ntags: Test\n---\n\n# " + id + "\n\nBody.\n");

        foreach ((string path, string content) in files)
        {
            string target = Path.Combine(dir, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, content);
        }

        return dir;
    }

    private static byte[] Zip(params (string Name, string Content)[] entries)
    {
        using MemoryStream buffer = new MemoryStream();

        using (ZipArchive zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            foreach ((string name, string content) in entries)
            {
                ZipArchiveEntry entry = zip.CreateEntry(name);

                using Stream stream = entry.Open();
                byte[] bytes = Encoding.UTF8.GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
            }

        return buffer.ToArray();
    }

    #region round trip

    [Fact]
    public void A_skill_round_trips_with_its_scripts_and_references()
    {
        MakeSkill("report-writer",
            ("scripts/report.sh", "#!/bin/sh\necho hi\n"),
            ("references/style.md", "# Style\n"));

        byte[] package = SkillPackage.Export(Skills, "report-writer");
        SkillPackageContents contents = SkillPackage.Read(package);

        Assert.Equal("report-writer", contents.Id);
        Assert.Contains("SKILL.md", contents.Files.Select(f => f.Path));
        Assert.Contains("scripts/report.sh", contents.Files.Select(f => f.Path));
        Assert.Contains("references/style.md", contents.Files.Select(f => f.Path));
        Assert.Single(contents.Scripts);

        // Import into a SECOND library, as another engine would.
        string other = Path.Combine(_root, "other-skills");
        Directory.CreateDirectory(other);

        SkillPackageImportResult result = SkillPackage.Import(contents, other, "refuse", null, Array.Empty<string>());

        Assert.Equal("report-writer", result.Id);
        Assert.False(result.Replaced);

        Assert.Equal("#!/bin/sh\necho hi\n", File.ReadAllText(Path.Combine(other, "report-writer", "scripts", "report.sh")));
        Assert.Equal("# Style\n", File.ReadAllText(Path.Combine(other, "report-writer", "references", "style.md")));
        Assert.True(File.Exists(Path.Combine(other, "report-writer", "SKILL.md")));

        // And the store sees it as a usable skill — nothing left behind under a staging name.
        Assert.Contains(new SkillStore(other).List(), s => s.Id == "report-writer" && s.Valid);
        Assert.DoesNotContain(Directory.GetDirectories(other), d => Path.GetFileName(d).StartsWith(".import-", StringComparison.Ordinal));
    }

    [Fact]
    public void A_skill_that_does_not_exist_cannot_be_exported()
    {
        SkillPackageException error = Assert.Throws<SkillPackageException>(() => SkillPackage.Export(Skills, "nope"));

        Assert.Contains("no skill", error.Message);
    }

    #endregion

    #region what a zip may contain

    [Fact]
    public void A_package_with_two_top_level_folders_is_refused()
    {
        byte[] package = Zip(("one/SKILL.md", "x"), ("two/SKILL.md", "y"));

        SkillPackageException error = Assert.Throws<SkillPackageException>(() => SkillPackage.Read(package));

        Assert.Contains("two top-level folders", error.Message);
    }

    [Fact]
    public void A_root_folder_that_is_not_a_valid_id_is_refused()
    {
        byte[] package = Zip(("..SKILL/SKILL.md", "x"));

        SkillPackageException error = Assert.Throws<SkillPackageException>(() => SkillPackage.Read(package));

        Assert.Contains("not a usable skill id", error.Message);
    }

    [Theory]
    [InlineData("good/../../../etc/passwd")]
    [InlineData("good/scripts/../../../escape.sh")]
    [InlineData("good//SKILL.md")]
    public void A_path_that_climbs_out_is_refused(string name)
    {
        byte[] package = Zip(("good/SKILL.md", "x"), (name, "y"));

        Assert.Throws<SkillPackageException>(() => SkillPackage.Read(package));
    }

    [Fact]
    public void A_file_outside_the_allowed_shape_is_refused()
    {
        byte[] package = Zip(("good/SKILL.md", "x"), ("good/payload.exe", "y"));

        SkillPackageException error = Assert.Throws<SkillPackageException>(() => SkillPackage.Read(package));

        Assert.Contains("cannot be imported", error.Message);
    }

    [Fact]
    public void A_package_without_a_skill_file_is_refused()
    {
        byte[] package = Zip(("good/scripts/a.sh", "x"));

        SkillPackageException error = Assert.Throws<SkillPackageException>(() => SkillPackage.Read(package));

        Assert.Contains("no SKILL.md", error.Message);
    }

    [Fact]
    public void Too_many_files_is_refused_before_anything_is_written()
    {
        List<(string, string)> entries = new List<(string, string)> { ("good/SKILL.md", "x") };

        for (int i = 0; i < SkillPackage.MAX_FILES + 5; i++)
            entries.Add(("good/references/f" + i + ".md", "y"));

        byte[] package = Zip(entries.ToArray());

        Assert.Throws<SkillPackageException>(() => SkillPackage.Read(package));
    }

    #endregion

    #region collisions

    [Fact]
    public void An_existing_id_is_refused_by_default()
    {
        MakeSkill("clash");
        byte[] package = SkillPackage.Export(Skills, "clash");
        SkillPackageContents contents = SkillPackage.Read(package);

        SkillPackageException error = Assert.Throws<SkillPackageException>(
            () => SkillPackage.Import(contents, Skills, "refuse", null, Array.Empty<string>()));

        Assert.Contains("already exists", error.Message);
    }

    [Fact]
    public void Rename_writes_the_next_free_id()
    {
        MakeSkill("clash");
        SkillPackageContents contents = SkillPackage.Read(SkillPackage.Export(Skills, "clash"));

        SkillPackageImportResult result = SkillPackage.Import(contents, Skills, "rename", null, Array.Empty<string>());

        Assert.Equal("clash-2", result.Id);
        Assert.True(Directory.Exists(Path.Combine(Skills, "clash-2")));
        Assert.True(Directory.Exists(Path.Combine(Skills, "clash")));
    }

    [Fact]
    public void Replace_moves_the_previous_version_beside_the_library()
    {
        MakeSkill("clash", ("scripts/old.sh", "old\n"));
        SkillPackageContents contents = SkillPackage.Read(SkillPackage.Export(Skills, "clash"));

        SkillPackageImportResult result = SkillPackage.Import(contents, Skills, "replace", "clash", Array.Empty<string>());

        Assert.True(result.Replaced);
        Assert.NotNull(result.TrashPath);
        Assert.True(Directory.Exists(result.TrashPath));

        // ⚠️ Beside skills/, never inside it: that directory is exactly the set that runs.
        Assert.Equal(Path.Combine(_root, "skills-trash"), Path.GetDirectoryName(result.TrashPath));
        Assert.Contains("clash-", Path.GetFileName(result.TrashPath));
    }

    [Fact]
    public void Replacing_a_granted_skill_needs_the_id_typed()
    {
        MakeSkill("granted");
        SkillPackageContents contents = SkillPackage.Read(SkillPackage.Export(Skills, "granted"));
        string[] agents = { "software-3", "cyborgage-review" };

        SkillPackageException error = Assert.Throws<SkillPackageException>(
            () => SkillPackage.Import(contents, Skills, "replace", "yes", agents));

        Assert.Contains("software-3, cyborgage-review", error.Message);

        SkillPackageImportResult result = SkillPackage.Import(contents, Skills, "replace", "granted", agents);

        Assert.True(result.Replaced);
    }

    #endregion
}
