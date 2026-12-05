using ES.KB.Media;
using Xunit;

namespace ES.KB.UnitTests;

/// <summary>
/// The description sidecar's shape and the "is this image owed a description" rule.
///
/// The rule is the load-bearing part: it is decided by the IMAGE's sha recorded in the
/// description, so replacing an image re-describes it. A description of an image that is no longer
/// there is worse than no description, because it is confidently wrong.
/// </summary>
public class KbDescriptionTests
{
    private static readonly DateTimeOffset When = new(2026, 10, 18, 20, 41, 0, TimeSpan.Zero);

    [Fact]
    public void The_description_sits_beside_its_image()
        => Assert.Equal("media/x.png.md", KbDescriptionSweep.SidecarFor("media/x.png"));

    [Fact]
    public void Render_carries_the_description_the_facts_and_the_image_itself()
    {
        var text = KbDescriptionSweep.Render(
            "media/x.png", "A red wax seal on a plain ground.", "image/png",
            360, 340, 142607, "71e94e38a7cffcff", "Qwen3.8-27B", "4326027e-8464", When);

        Assert.Contains("# Image: media/x.png", text);
        Assert.Contains("A red wax seal on a plain ground.", text);
        Assert.Contains("Qwen3.8-27B", text);
        Assert.Contains("71e94e38a7cffcff", text);
        Assert.Contains("![x.png](/media/x.png)", text);
        Assert.Contains("360x340", text);
    }

    [Fact]
    public void An_unresolved_model_name_falls_back_to_the_connection_id()
    {
        var text = KbDescriptionSweep.Render("media/x.png", "d", "image/png", 0, 0, 1,
                                             "abc", null, "4326027e-8464-4497", When);
        Assert.Contains("4326027e", text);
    }

    [Fact]
    public void The_recorded_sha_round_trips_and_is_null_when_there_is_none()
    {
        var text = KbDescriptionSweep.Render("media/x.png", "d", "image/png", 1, 1, 1,
                                             "abc123", "m", "c", When);
        Assert.Equal("abc123", KbDescriptionSweep.RecordedSha(text));
        Assert.Null(KbDescriptionSweep.RecordedSha("no table in here"));
        Assert.Null(KbDescriptionSweep.RecordedSha(null));
    }

    [Fact]
    public void Replacing_the_image_makes_it_owed_a_new_description()
    {
        var before = KbDescriptionSweep.ShaOf(new byte[] { 1, 2, 3 });
        var after = KbDescriptionSweep.ShaOf(new byte[] { 1, 2, 4 });
        Assert.NotEqual(before, after);

        var text = KbDescriptionSweep.Render("media/x.png", "d", "image/png", 1, 1, 1,
                                             before, "m", "c", When);
        Assert.NotEqual(after, KbDescriptionSweep.RecordedSha(text));
    }

    [Fact]
    public void Only_the_raster_types_the_decoder_handles_are_resized()
    {
        Assert.True(KbImage.CanResize("image/png"));
        Assert.True(KbImage.CanResize("image/jpeg"));
        Assert.True(KbImage.CanResize("image/webp"));
        Assert.False(KbImage.CanResize("image/svg+xml"));  // vector: a dimension cap means nothing
        Assert.False(KbImage.CanResize("image/gif"));      // animation: resizing keeps one frame
    }
}
