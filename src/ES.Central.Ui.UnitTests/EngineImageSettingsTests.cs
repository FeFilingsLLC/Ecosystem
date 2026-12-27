using Xunit;

namespace ES.Central.Ui.UnitTests;

public sealed class EngineImageSettingsTests
{
    [Fact]
    public void The_engine_page_catalogue_exposes_the_image_fallback()
    {
        EngineSetting setting = Assert.Single(EngineSettingCatalogue.All,
            candidate => candidate.Key == "AGENTIMAGEFALLBACK");

        Assert.Equal(string.Empty, setting.Default);
        Assert.Contains("agent's image connection field is blank", setting.Hint);
        Assert.Contains("chat connection is never used", setting.Hint);
        Assert.Equal(9, EngineSettingCatalogue.All.Count);
    }
}
