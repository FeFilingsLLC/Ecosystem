using ES.Routine.TaskHandlers.VersionTask;
using Fe.Proto.Config;
using Xunit;

namespace ES.Routine.UnitTests
{
    [Collection("routine")]
    public class VersionTaskHandlerTests
    {
        static Configuration Tape(params (string Key, string Value)[] pairs)
        {
            Configuration config = new Configuration();
            foreach ((string key, string value) in pairs)
                config.Pairs.Add(new ConfigPair { Key = key, Value = value });
            return config;
        }

        static string Value(Configuration config, string key)
        {
            string found = null;
            foreach (ConfigPair pair in config.Pairs)
                if (pair.Key == key)
                    found = pair.Value;
            return found;
        }

        [Fact]
        public void Next_patch_bumps_and_keeps_v_on_tag()
        {
            Configuration config = Tape(("VersionInput", "LatestTag"), ("LatestTag", "v0.1.6"));

            VersionTaskHandler handler = new VersionTaskHandler();
            Assert.True(handler.ExecuteTask("Version NextPatch", config));
            Assert.Equal("v0.1.7", Value(config, "NextTag"));
            Assert.Equal("0.1.7", Value(config, "NextVersion"));
        }

        [Fact]
        public void Next_patch_rejects_invalid_version()
        {
            Configuration config = Tape(("VersionInput", "LatestTag"), ("LatestTag", "latest"));

            VersionTaskHandler handler = new VersionTaskHandler();
            Assert.False(handler.ExecuteTask("Version NextPatch", config));
        }
    }
}
