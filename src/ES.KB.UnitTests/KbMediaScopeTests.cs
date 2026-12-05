using System.Text;
using ES.KB.Repo;
using Xunit;

namespace ES.KB.UnitTests;

/// <summary>
/// The image scope. These matter more than they look: this is the one place in the service
/// where arbitrary BYTES from a caller are stored and then served back from the same origin,
/// so the path rules and the byte rules are the whole safety story.
/// </summary>
public class KbMediaScopeTests
{
    private static readonly byte[] Png =
        { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);
    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    // ---------------------------------------------------------------- paths

    [Fact]
    public void Accepts_an_image_under_media()
        => Assert.Null(KbMediaScope.Resolve("/kb", "media/diagram.png").Reason);

    [Fact]
    public void Accepts_a_subdirectory_under_media()
        => Assert.Null(KbMediaScope.Resolve("/kb", "media/infrastructure/topology.png").Reason);

    [Fact]
    public void Refuses_an_image_outside_media()
    {
        var (full, reason) = KbMediaScope.Resolve("/kb", "operations/diagram.png");
        Assert.Null(full);
        Assert.Contains("media/", reason);
    }

    [Fact]
    public void Refuses_a_traversal()
    {
        var (full, reason) = KbMediaScope.Resolve("/kb", "media/../../etc/passwd.png");
        Assert.Null(full);
        Assert.NotNull(reason);
    }

    [Fact]
    public void Refuses_a_hidden_segment()
    {
        // this is what keeps .git/ and .index/ out without naming either
        Assert.NotNull(KbMediaScope.Resolve("/kb", "media/.ssh/authorized_keys.png").Reason);
    }

    [Fact]
    public void Refuses_a_non_image_extension()
        => Assert.NotNull(KbMediaScope.Resolve("/kb", "media/notes.md").Reason);

    [Fact]
    public void Refuses_a_bare_media_directory()
        => Assert.NotNull(KbMediaScope.Resolve("/kb", "media/").Reason);

    // ---------------------------------------------------------------- bytes

    [Fact]
    public void A_png_that_is_really_html_is_refused()
    {
        var html = Utf8("<html><body><script>alert(1)</script></body></html>");
        var (mime, reason) = KbMediaScope.Sniff(html, ".png");
        Assert.Null(mime);
        Assert.NotNull(reason);
    }

    [Fact]
    public void The_raster_signatures_are_recognised()
    {
        Assert.Equal("image/png", KbMediaScope.Sniff(Png, ".png").Mime);
        Assert.Equal("image/jpeg", KbMediaScope.Sniff(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, ".jpg").Mime);
        Assert.Equal("image/gif", KbMediaScope.Sniff(Ascii("GIF89a....."), ".gif").Mime);
        Assert.Equal("image/gif", KbMediaScope.Sniff(Ascii("GIF87a....."), ".gif").Mime);
        Assert.Equal("image/webp", KbMediaScope.Sniff(Ascii("RIFF????WEBPVP8 "), ".webp").Mime);
    }

    [Fact]
    public void A_wrong_extension_for_the_bytes_is_refused()
    {
        // a JPEG named .png: the name and the content must agree
        Assert.Null(KbMediaScope.Sniff(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, ".png").Mime);
    }

    [Fact]
    public void Svg_is_recognised_behind_a_declaration_and_refused_when_it_is_not_svg()
    {
        Assert.Equal("image/svg+xml",
            KbMediaScope.Sniff(Utf8("<?xml version=\"1.0\"?>\n<svg xmlns=\"http://www.w3.org/2000/svg\"/>"), ".svg").Mime);
        Assert.Equal("image/svg+xml", KbMediaScope.Sniff(Utf8("<svg/>"), ".svg").Mime);
        Assert.Null(KbMediaScope.Sniff(Utf8("this is just prose, no element"), ".svg").Mime);
    }

    [Fact]
    public void An_unknown_extension_has_no_mime()
        => Assert.Null(KbMediaScope.Sniff(Png, ".bmp").Mime);
}
