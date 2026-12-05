using ES.Proto.Chat;
using Google.Protobuf.WellKnownTypes;
using System;
using System.Text.Json.Nodes;

namespace ES.Engine.Service
{
    /// <summary>
    /// The native terminator: a <c>finish</c> tool offered to the model so that "the work is done" is a
    /// STRUCTURED call rather than a magic word the model has to remember to put on its own final line.
    ///
    /// ⚠️ Why this exists. The engine's tool calls are a text convention ("reply with ONLY a JSON object")
    /// and its clean exit is a marker on the last line ("…end your reply with a final line containing
    /// exactly: Success"). Both are formatting chores, and a small model skips them. Seen live 2026-10-08:
    /// Software I–III on `Qwen3.6-35B-A3B` did correct work and never emitted the marker, so the loop
    /// could not end on its own and the owner stopped all three by hand. Offering a tool moves the whole
    /// problem onto the channel a tool-trained model actually uses.
    ///
    /// ⚠️ It is offered, never forced: `tool_choice` is not honoured by the harness host (probed — a forced
    /// choice came back as prose), so a run ends on `finish` only when the model chooses to call it. The
    /// text marker and the no-progress guard both stay as fallbacks.
    ///
    /// ⚠️ A native tool call must never be replayed without a matching result — the backend refuses an
    /// assistant turn that carries <c>tool_calls</c> and no <c>tool</c> message after it. This is why a
    /// finish call ENDS the run (so it is never sent back) and any OTHER native call, which this stage
    /// never offers, is dropped by the caller rather than replayed.
    ///
    /// Everything here is a pure function of a message, so the rule is tested by running it.
    /// </summary>
    internal static class EngineTerminator
    {
        /// <summary>The tool name the model calls to end a run.</summary>
        public const string FINISH_TOOL = "finish";

        const string RESULT_PARAM = "result";

        /// <summary>
        /// The <c>finish(result)</c> tool, in the OpenAI function shape the wire expects:
        /// <c>{"type":"function","function":{"name":…,"description":…,"parameters":&lt;JSON Schema&gt;}}</c>.
        /// </summary>
        public static ToolDefinition FinishTool()
        {
            return new ToolDefinition()
            {
                Type = "function",
                Function = new FunctionDefinition()
                {
                    Name = FINISH_TOOL,
                    Description = "Call this ONLY when the whole task is finished, with the final result. It "
                                + "ends the run; do not call it while there is still work to do.",
                    Parameters = Value.Parser.ParseJson(
                        "{\"type\":\"object\",\"properties\":{\"result\":{\"type\":\"string\",\"description\":"
                        + "\"The final answer for whoever asked — what changed, the evidence, what is left.\"}},"
                        + "\"required\":[\"result\"]}")
                }
            };
        }

        /// <summary>
        /// The run's final message when this turn is the terminator being called, otherwise null. A null
        /// return is not "not finished" — it is "this turn did not call the terminator".
        /// </summary>
        public static string ReadFinish(ChatMessage message)
        {
            if (message == null || message.ToolCalls == null)
                return null;

            foreach (ToolCall call in message.ToolCalls)
            {
                if (call != null && call.Function != null
                    && string.Equals(call.Function.Name, FINISH_TOOL, StringComparison.OrdinalIgnoreCase))
                {
                    return ResultOf(call.Function.Arguments);
                }
            }

            return null;
        }

        /// <summary>Whether the turn carries any native tool call at all.</summary>
        public static bool HasToolCall(ChatMessage message) =>
            message != null && message.ToolCalls != null && message.ToolCalls.Count > 0;

        /// <summary>
        /// The <c>result</c> argument of a finish call. Never empty: a finish with an unreadable argument
        /// still ends the run and says so, rather than reporting a run with no answer.
        /// </summary>
        static string ResultOf(string arguments)
        {
            if (!string.IsNullOrWhiteSpace(arguments))
            {
                try
                {
                    JsonNode node = JsonNode.Parse(arguments);
                    JsonNode result = node == null ? null : node[RESULT_PARAM];

                    if (result != null)
                    {
                        string text = result.ToString();

                        if (!string.IsNullOrWhiteSpace(text))
                            return text;
                    }
                }
                catch (Exception)
                {
                    // A malformed argument is not a crash; fall through to the honest sentence below.
                }
            }

            return "The model ended the run with the finish tool but gave no readable result.";
        }
    }
}
