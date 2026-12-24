using ES.Routine.TaskHandlers.Text;
using Fe.Proto.Config;
using Xunit;

namespace ES.Routine.UnitTests
{
    [Collection("routine")]
    public class TextTaskHandlerTests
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
        public void Extract_reads_capture_group_from_prose()
        {
            Configuration config = Tape(
                ("TextInput", "IssueComments"),
                ("TextPattern", @"Automated implementation.*?PR #(\d+)"),
                ("TextOutput", "PrNumber"),
                ("IssueComments", "some words\nAutomated implementation opened PR #60: https://github.com/x/y/pull/60"));

            TextTaskHandler handler = new TextTaskHandler();
            Assert.True(handler.ExecuteTask("Text Extract", config));
            Assert.Equal("60", Value(config, "PrNumber"));
            Assert.Equal("true", Value(config, "TextMatched"));
        }

        [Fact]
        public void Extract_without_match_is_success_and_empty()
        {
            Configuration config = Tape(
                ("TextInput", "Status"),
                ("TextPattern", @"STATUS: (\w+)"),
                ("TextOutput", "Status"),
                ("Status", "nothing here"));

            TextTaskHandler handler = new TextTaskHandler();
            Assert.True(handler.ExecuteTask("Text Extract", config));
            Assert.Equal(string.Empty, Value(config, "Status"));
            Assert.Equal("false", Value(config, "TextMatched"));
        }

        [Fact]
        public void Extract_rejects_invalid_pattern()
        {
            Configuration config = Tape(
                ("TextInput", "Status"),
                ("TextPattern", "("),
                ("TextOutput", "Status"),
                ("Status", "abc"));

            TextTaskHandler handler = new TextTaskHandler();
            Assert.False(handler.ExecuteTask("Text Extract", config));
        }
    }
}
