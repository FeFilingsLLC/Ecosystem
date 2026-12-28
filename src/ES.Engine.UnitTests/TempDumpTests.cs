using ES.Engine.Service;
using System.IO;
using Xunit;

namespace ES.Engine.UnitTests
{
    public class TempDumpTests
    {
        [Fact]
        public void Dump()
        {
            EngineGlobalPromptDefaults.Composed c = EngineGlobalPromptDefaults.Read();
            File.WriteAllText("/tmp/gpd/composed.txt", c.Text);
            File.WriteAllText("/tmp/gpd/meta.txt",
                "which=" + c.Which + "\nevidence=" + c.Evidence + "\nbytes=" + c.Bytes + "\n");
            Assert.True(c.Bytes > 0);
        }
    }
}
