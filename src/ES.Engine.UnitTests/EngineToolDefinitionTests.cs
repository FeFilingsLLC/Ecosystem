using ES.Engine.Service;
using ES.Proto.Agents;
using ES.Proto.Chat;
using Fe.Proto.Config;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The native tool channel's two pure rules: a tool turned into the OpenAI function definition an
    /// endpoint reads, and a native call's arguments read back into the engine's <c>Configuration</c>.
    ///
    /// ⚠️ The schema is deliberately PERMISSIVE and that is pinned, not an oversight. <c>Tool.Inputs</c> is
    /// a flat map of name → description with optional-ness stated in prose and nothing machine-readable
    /// about types or required-ness. Marking a guessed `required` would stop a model using a tool at all,
    /// so nothing is required and the engine's own refusal in words does that job — the same behaviour the
    /// text convention had.
    /// </summary>
    public class EngineToolDefinitionTests
    {
        static Tool Command()
        {
            Tool tool = new Tool()
            {
                Id = "run_command",
                Name = "run_command",
                Description = "Run a command.",
                Inputs = new Configuration()
            };

            tool.Inputs.Pairs.Add(new ConfigPair() { Key = "command", Value = "the command line to run" });
            tool.Inputs.Pairs.Add(new ConfigPair() { Key = "cwd", Value = "optional directory to run in" });

            return tool;
        }

        [Fact]
        public void A_tool_becomes_a_function_whose_properties_are_its_inputs()
        {
            ToolDefinition definition = EngineToolDefinition.For(Command());

            Assert.Equal("function", definition.Type);
            Assert.Equal("run_command", definition.Function.Name);
            Assert.Equal("Run a command.", definition.Function.Description);

            string schema = definition.Function.Parameters.ToString();

            Assert.Contains("command", schema);
            Assert.Contains("the command line to run", schema);
            Assert.Contains("cwd", schema);
            Assert.Contains("object", schema);
        }

        [Fact]
        public void Nothing_is_marked_required()
        {
            string schema = EngineToolDefinition.For(Command()).Function.Parameters.ToString();

            Assert.DoesNotContain("required", schema);
        }

        [Fact]
        public void A_tool_with_no_inputs_still_gets_an_object_schema()
        {
            Tool bare = new Tool() { Id = "ping", Name = "ping", Description = "nothing to pass" };

            Assert.Contains("object", EngineToolDefinition.For(bare).Function.Parameters.ToString());
        }

        [Fact]
        public void Valid_arguments_come_back_as_the_engine_configuration()
        {
            Configuration parsed;
            string error;

            Assert.True(EngineToolDefinition.TryParseArguments("{\"command\":\"ls\",\"cwd\":\"/tmp\"}", out parsed, out error));
            Assert.Null(error);
            Assert.Equal(2, parsed.Pairs.Count);
            Assert.Equal("ls", parsed.Pairs[0].Value);
            Assert.Equal("/tmp", parsed.Pairs[1].Value);
        }

        [Fact]
        public void An_empty_argument_list_is_not_an_error()
        {
            Configuration parsed;
            string error;

            Assert.True(EngineToolDefinition.TryParseArguments(string.Empty, out parsed, out error));
            Assert.Empty(parsed.Pairs);
        }

        [Fact]
        public void Arguments_that_are_not_a_json_object_are_refused_with_a_reason()
        {
            Configuration parsed;
            string error;

            Assert.False(EngineToolDefinition.TryParseArguments("[1,2,3]", out parsed, out error));
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        [Fact]
        public void Broken_json_is_refused_with_a_reason_not_an_exception()
        {
            Configuration parsed;
            string error;

            Assert.False(EngineToolDefinition.TryParseArguments("{not json", out parsed, out error));
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
    }
}
