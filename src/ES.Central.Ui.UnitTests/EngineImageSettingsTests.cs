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
        // ⚠️ The count is pinned ON PURPOSE, and this test is where it is checked: the catalogue is the
        // page, and a setting that is not in this list is a setting the owner cannot see or change — which
        // is a promise the engine did not keep. It is a deliberate failure: when you add a row to
        // EngineSettingCatalogue.All you have to come here and say why, and the number in the test is the
        // one a reader trusts to be the whole page. (Was 9; MEMORYMAXBYTES made it 10 on card #38.)
        Assert.Equal(10, EngineSettingCatalogue.All.Count);
    }
}
