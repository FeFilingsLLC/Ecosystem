using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace ES.Central.Ui.UnitTests;

/// <summary>
/// A selectable theme must arrive with its textures, or the console offers a grey rectangle instead of
/// the material its name promises. ES.Web.Central is deliberately not referenced here, so the console's
/// ThemeChoice source and the stylesheet's theme selectors are read as text and checked against each
/// other rather than duplicating their ids in this test.
///
/// The image variables must also keep their flat-colour fallback: a host that has not copied wwwroot
/// should lose a texture, never acquire a hole in the page. These tests intentionally describe the
/// completed asset contract, so unfinished textures and stylesheet work fail the build.
/// </summary>
public sealed class ThemeAssetContractTests
{
    private const string ThemeChoicePattern = @"new\s+ThemeChoice\(\s*""(?<id>[^""]+)""";
    private const string ThemeSelectorPattern = @"html\[data-theme=""(?<id>[^""]+)""\]";

    private static readonly string[] TextureNames = { "body", "panel", "btn" };

    private static readonly string[] ImageVariables =
    {
        "--body-bg-image",
        "--panel-bg-image",
        "--sidebar-bg-image",
        "--btn-bg-image",
        "--brand-bg-image",
    };

    [Fact]
    public void Every_offered_theme_has_its_three_textures_on_disk()
    {
        string root = RepoRoot();
        List<string> offered = ThemeIds(File.ReadAllText(
            Path.Combine(root, "src", "ES.Web.Central", "Services", "ThemeState.cs")),
            ThemeChoicePattern);
        List<string> styled = ThemeIds(File.ReadAllText(StylesheetPath(root)), ThemeSelectorPattern);

        Assert.True(offered.Count > 0, "No ThemeChoice ids were found; the console's theme list was not read.");
        Assert.True(styled.Count > 0, "No html[data-theme] selectors were found; the stylesheet was not read.");
        Assert.True(offered.OrderBy(id => id, StringComparer.Ordinal)
                .SequenceEqual(styled.OrderBy(id => id, StringComparer.Ordinal)),
            "The console and stylesheet theme ids disagree. Offered: " + string.Join(", ", offered)
            + ". Styled: " + string.Join(", ", styled) + ".");

        foreach (string id in offered)
        {
            foreach (string texture in TextureNames)
            {
                string path = Path.Combine(root, "src", "ES.Central.Ui", "wwwroot", "themes",
                    id, texture + ".webp");

                Assert.True(File.Exists(path),
                    $"Theme '{id}' is offered but its {texture} texture is missing: {path}");
            }
        }
    }

    [Fact]
    public void The_stylesheet_references_every_texture_by_a_relative_path_that_resolves()
    {
        string root = RepoRoot();
        string stylesheetPath = StylesheetPath(root);
        string css = File.ReadAllText(stylesheetPath);
        string cssDirectory = Path.GetDirectoryName(stylesheetPath);
        List<string> offered = ThemeIds(File.ReadAllText(
            Path.Combine(root, "src", "ES.Web.Central", "Services", "ThemeState.cs")),
            ThemeChoicePattern);
        List<string> styled = ThemeIds(css, ThemeSelectorPattern);

        Assert.True(offered.Count > 0, "No ThemeChoice ids were found; the console's theme list was not read.");
        Assert.True(styled.Count > 0, "No themed stylesheet blocks were found.");
        Assert.True(offered.OrderBy(id => id, StringComparer.Ordinal)
                .SequenceEqual(styled.OrderBy(id => id, StringComparer.Ordinal)),
            "The console and stylesheet theme ids disagree. Offered: " + string.Join(", ", offered)
            + ". Styled: " + string.Join(", ", styled) + ".");

        foreach (string id in offered)
        {
            foreach (string texture in TextureNames)
            {
                string relative = $"../themes/{id}/{texture}.webp";
                string reference = $"url(\"{relative}\")";

                // The exact relative spelling is required in both hosts: an absolute URL resolves
                // against the host root and cannot work for both the web console and MAUI.
                Assert.True(css.Contains(reference, StringComparison.Ordinal),
                    $"Theme '{id}' does not reference {reference}; its {texture} texture would not render.");

                string resolved = Path.GetFullPath(Path.Combine(cssDirectory, relative));
                Assert.True(File.Exists(resolved),
                    $"The stylesheet reference {reference} does not resolve to a file: {resolved}");
            }
        }
    }

    [Fact]
    public void The_root_image_variables_keep_their_flat_colour_fallback()
    {
        string css = File.ReadAllText(StylesheetPath(RepoRoot()));
        Match root = Regex.Match(css,
            @":root\s*,\s*html\[data-theme=""dark""\]\s*\{(?<declarations>[^}]*)\}",
            RegexOptions.Singleline);

        Assert.True(root.Success,
            "The :root, html[data-theme=\"dark\"] defaults block was not found; image fallbacks cannot be checked.");

        foreach (string variable in ImageVariables)
        {
            Match declaration = Regex.Match(root.Groups["declarations"].Value,
                Regex.Escape(variable) + @"\s*:\s*(?<value>[^;]+);");

            Assert.True(declaration.Success,
                $"The :root defaults do not declare {variable}; a missing texture has no defined fallback.");
            Assert.True(declaration.Groups["value"].Value.Trim() == "none",
                $"The :root default for {variable} is '{declaration.Groups["value"].Value.Trim()}', not 'none'; "
                + "a theme without its texture would lose the flat-colour fallback.");
        }
    }

    private static List<string> ThemeIds(string source, string pattern) =>
        Regex.Matches(source, pattern)
            .Select(match => match.Groups["id"].Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static string StylesheetPath(string root) =>
        Path.Combine(root, "src", "ES.Central.Ui", "wwwroot", "css", "site.css");

    private static string RepoRoot()
    {
        DirectoryInfo directory = new(AppContext.BaseDirectory);

        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Ecosystem.sln")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not find Ecosystem.sln above {AppContext.BaseDirectory}; the asset contract needs the checkout root.");
    }
}
