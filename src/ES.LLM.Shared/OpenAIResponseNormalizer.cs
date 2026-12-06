using System;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace ES.LLM.Shared
{
    /// <summary>
    /// Makes an OpenAI-compatible chat-completion response safe for the strict
    /// protobuf JSON parser.
    ///
    /// chat.proto declares <c>ChatMessage.reasoning_content</c> as a repeated
    /// ReasoningContent, but backends disagree about it: Herdsman (and Ollama) return
    /// it as a plain string. Google.Protobuf rejects the string form outright —
    /// "Repeated field value was not an array. Token type: StringValue" — and the
    /// whole response is discarded, which surfaced as the agent reporting
    /// "The model returned no plan" while the model had in fact answered.
    ///
    /// This rewrites a string <c>reasoning_content</c> into the array-of-objects form
    /// so both shapes parse. Everything else is left exactly as it arrived.
    /// </summary>
    public static class OpenAIResponseNormalizer
    {
        /// <summary>
        /// Settings that make protobuf's JSON reader tolerate the extra members every
        /// OpenAI-compatible backend sends. NB: <c>MessageParser.WithDiscardUnknownFields</c>
        /// does NOT do this — it only affects binary parsing, which is why responses
        /// carrying <c>system_fingerprint</c>/<c>timings</c> were rejected with
        /// "Unknown field" after the reasoning_content issue was fixed.
        /// </summary>
        private static readonly JsonParser Parser =
            new JsonParser(new JsonParser.Settings(200, TypeRegistry.Empty).WithIgnoreUnknownFields(true));

        /// <summary>
        /// Parse a chat-completion response, normalising it first and ignoring the
        /// members the harness does not model.
        /// </summary>
        public static ES.Proto.Chat.OpenAIChatResponse ParseChatResponse(string json)
        {
            return Parser.Parse<ES.Proto.Chat.OpenAIChatResponse>(Normalize(json));
        }

        public static string Normalize(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return json;

            try
            {
                JsonNode root = JsonNode.Parse(json);

                if (root == null)
                    return json;

                JsonArray choices = root["choices"] as JsonArray;

                if (choices == null)
                    return json;

                foreach (JsonNode choice in choices)
                {
                    if (choice == null)
                        continue;

                    JsonObject message = choice["message"] as JsonObject;

                    if (message == null)
                        continue;

                    JsonNode reasoningNode = message["reasoning_content"];

                    if (reasoningNode != null)
                        FlattenReasoning(message, reasoningNode);
                }

                return root.ToJsonString();
            }
            catch (Exception)
            {
                // Never make things worse: if this is not the JSON we expected, hand
                // the original text to the parser and let it report the real problem.
                return json;
            }
        }

        /// <summary>
        /// Rewrite a string <c>reasoning_content</c> into the array-of-objects form the contract expects —
        /// the body that used to sit inline in <see cref="Normalize"/>, lifted out so the native tool-call
        /// flatten could sit beside it without one of them `continue`-ing past the other.
        /// </summary>
        static void FlattenReasoning(JsonObject message, JsonNode reasoningNode)
        {
            // Already an array (the shape the contract expects) — leave it.
            if (reasoningNode as JsonArray != null)
                return;

            string text = null;

            JsonValue value = reasoningNode as JsonValue;

            if (value != null)
                value.TryGetValue(out text);

            JsonArray replacement = new JsonArray();

            if (!string.IsNullOrEmpty(text))
            {
                JsonObject entry = new JsonObject();
                entry["type"] = "reasoning";
                entry["content"] = text;
                replacement.Add(entry);
            }

            message["reasoning_content"] = replacement;
        }
    }
}
