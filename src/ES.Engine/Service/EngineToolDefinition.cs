using ES.Proto.Agents;
using ES.Proto.Chat;
using Fe.Proto.Config;
using Google.Protobuf.WellKnownTypes;
using System;
using System.Text.Json.Nodes;

namespace ES.Engine.Service
{
    /// <summary>
    /// Turns the engine's own tools into the function definitions an OpenAI-compatible endpoint reads, and
    /// reads a native call's arguments back into the engine's <see cref="Configuration"/>.
    ///
    /// ⚠️ The input descriptions are all this engine has. <c>Tool.Inputs</c> is a flat map of
    /// name → description ("the command line to run"), with optional-ness stated in the prose and nothing
    /// machine-readable about types or which are required. So the schema is deliberately PERMISSIVE: every
    /// input is a string, and nothing is marked required. The engine already refuses a call that omits a
    /// needed argument and hands the model the sentence, which is the same behaviour the text convention
    /// had — a stricter schema would be a guess, and a wrong "required" stops the model using a tool at all.
    /// Giving the tools real schemas is its own piece of work, not a by-product of this one.
    ///
    /// Pure functions of a tool and a string, so the rule is tested by running it.
    /// </summary>
    internal static class EngineToolDefinition
    {
        const string FUNCTION = "function";

        /// <summary>The native function definition for one of this engine's tools.</summary>
        public static ToolDefinition For(Tool tool)
        {
            return new ToolDefinition()
            {
                Type = FUNCTION,
                Function = new FunctionDefinition()
                {
                    Name = tool == null ? string.Empty : (tool.Name ?? string.Empty),
                    Description = tool == null ? string.Empty : (tool.Description ?? string.Empty),
                    Parameters = SchemaFor(tool == null ? null : tool.Inputs)
                }
            };
        }

        /// <summary>
        /// A permissive JSON Schema for a tool's inputs: an object whose properties are the inputs the tool
        /// declared, each a string with its description. No `required` list — see the class note.
        /// </summary>
        static Value SchemaFor(Configuration inputs)
        {
            JsonObject properties = new JsonObject();

            if (inputs != null && inputs.Pairs != null)
            {
                foreach (ConfigPair pair in inputs.Pairs)
                {
                    if (string.IsNullOrWhiteSpace(pair.Key))
                        continue;

                    properties[pair.Key] = new JsonObject()
                    {
                        ["type"] = "string",
                        ["description"] = pair.Value ?? string.Empty
                    };
                }
            }

            JsonObject schema = new JsonObject()
            {
                ["type"] = "object",
                ["properties"] = properties
            };

            return Value.Parser.ParseJson(schema.ToJsonString());
        }

        /// <summary>
        /// A native call's arguments — a JSON object in a string — read into the engine's
        /// <see cref="Configuration"/>. Returns false with a reason when the payload is not a JSON object,
        /// so the caller hands the model a refusal instead of running a tool with nothing.
        /// </summary>
        public static bool TryParseArguments(string arguments, out Configuration parsed, out string error)
        {
            parsed = new Configuration();
            error = null;

            if (string.IsNullOrWhiteSpace(arguments))
                return true;

            try
            {
                JsonNode node = JsonNode.Parse(arguments);

                if (node == null)
                    return true;

                JsonObject obj = node as JsonObject;

                if (obj == null)
                {
                    error = "the arguments were not a JSON object";
                    return false;
                }

                foreach (System.Collections.Generic.KeyValuePair<string, JsonNode> pair in obj)
                {
                    parsed.Pairs.Add(new ConfigPair()
                    {
                        Key = pair.Key,
                        Value = Render(pair.Value)
                    });
                }

                return true;
            }
            catch (Exception exc)
            {
                error = exc.Message;
                return false;
            }
        }

        /// <summary>A JSON value as the flat string the engine's Configuration carries.</summary>
        static string Render(JsonNode node)
        {
            if (node == null)
                return string.Empty;

            JsonValue value = node as JsonValue;

            if (value != null && value.TryGetValue(out string text))
                return text;

            return node.ToJsonString();
        }
    }
}
