using ES.Routine.TaskHandlers.JsonTask;
using Fe.Proto.Config;
using Xunit;

namespace ES.Routine.UnitTests
{
    [Collection("routine")]
    public class JsonTaskHandlerTests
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
        public void Field_reads_nested_value()
        {
            Configuration config = Tape(
                ("JsonInput", "IssueJson"),
                ("JsonPath", "user.login"),
                ("JsonOutput", "IssueAuthor"),
                ("IssueJson", "{\"number\":56,\"user\":{\"login\":\"alice\"}}"));

            JsonTaskHandler handler = new JsonTaskHandler();
            Assert.True(handler.ExecuteTask("Json Field", config));
            Assert.Equal("alice", Value(config, "IssueAuthor"));
        }

        [Fact]
        public void Fields_maps_multiple_paths_and_nulls_to_empty()
        {
            Configuration config = Tape(
                ("JsonInput", "IssueJson"),
                ("JsonMap", "IssueTitle=title;IssueBody=body;IssueUrl=html_url"),
                ("IssueJson", "{\"title\":\"Expanded themes\",\"body\":null,\"html_url\":\"https://example/56\"}"));

            JsonTaskHandler handler = new JsonTaskHandler();
            Assert.True(handler.ExecuteTask("Json Fields", config));
            Assert.Equal("Expanded themes", Value(config, "IssueTitle"));
            Assert.Equal(string.Empty, Value(config, "IssueBody"));
            Assert.Equal("https://example/56", Value(config, "IssueUrl"));
        }

        [Fact]
        public void List_joins_numbers_and_empty_list_is_success()
        {
            Configuration config = Tape(
                ("JsonInput", "SearchJson"),
                ("JsonPath", "items"),
                ("JsonField", "number"),
                ("JsonOutput", "PendingIssues"),
                ("SearchJson", "{\"items\":[{\"number\":56},{\"number\":57}]}"));

            JsonTaskHandler handler = new JsonTaskHandler();
            Assert.True(handler.ExecuteTask("Json List", config));
            Assert.Equal("56,57", Value(config, "PendingIssues"));

            Configuration empty = Tape(
                ("JsonInput", "SearchJson"),
                ("JsonPath", "items"),
                ("JsonField", "number"),
                ("JsonOutput", "PendingIssues"),
                ("SearchJson", "{\"items\":[]}"));

            Assert.True(handler.ExecuteTask("Json List", empty));
            Assert.Equal(string.Empty, Value(empty, "PendingIssues"));
        }

        [Fact]
        public void Json_preceded_by_prose_is_still_Read()
        {
            Configuration config = Tape(
                ("JsonInput", "Result"),
                ("JsonMap", "Status=status;Summary=summary"),
                ("Result", "I checked the tree and here is my verdict.\n\n{\"status\":\"READY-FOR-PR\",\"summary\":\"docs updated\"}\n"));

            JsonTaskHandler handler = new JsonTaskHandler();
            Assert.True(handler.ExecuteTask("Json Fields", config));
            Assert.Equal("READY-FOR-PR", Value(config, "Status"));
            Assert.Equal("docs updated", Value(config, "Summary"));
        }

        [Fact]
        public void Last_array_item_works_for_root_comment_arrays()
        {
            Configuration config = Tape(
                ("JsonInput", "CommentsJson"),
                ("JsonPath", "[-1].body"),
                ("JsonOutput", "LastComment"),
                ("CommentsJson", "[{\"body\":\"first\"},{\"body\":\"last\"}]"));

            JsonTaskHandler handler = new JsonTaskHandler();
            Assert.True(handler.ExecuteTask("Json Field", config));
            Assert.Equal("last", Value(config, "LastComment"));
        }

        [Fact]
        public void Invalid_json_fails_with_reason()
        {
            Configuration config = Tape(
                ("JsonInput", "IssueJson"),
                ("JsonPath", "title"),
                ("IssueJson", "{not json"));

            JsonTaskHandler handler = new JsonTaskHandler();
            Assert.False(handler.ExecuteTask("Json Field", config));
            Assert.Contains("not valid JSON", Value(config, JsonTaskHandler.RUN_MESSAGE_PARAM));
        }
    }
}
