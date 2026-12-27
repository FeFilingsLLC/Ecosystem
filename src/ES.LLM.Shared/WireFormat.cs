using ES.Proto.Chat;
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ES.LLM.Shared
{
    /// <summary>
    /// What actually goes on the wire, and what we say when a call fails.
    ///
    /// Both halves exist because a live failure was undiagnosable without them: the proxy logged
    /// <c>HTTP 400 Bad Request</c> and threw the backend's own sentence away, so a reasoning model
    /// rejecting a request looked like a timeout for hours.
    /// </summary>
    public static class WireFormat
    {
        /// <summary>How much of a backend error body is kept. Enough to name the problem, bounded so a log stays a log.</summary>
        public const int MAX_DETAIL_CHARS = 300;

        /// <summary>
        /// One line naming a failed attempt, including what the backend SAID.
        ///
        /// ⚠️ The body is the whole point. `HTTP 400 Bad Request` says a call failed; the body says
        /// *"Assistant message must contain either 'content' or 'tool_calls'!"*, which names the bug.
        /// llama.cpp/Herdsman, OpenRouter and Ollama all put the reason in the body and never in the
        /// status line, so a log that keeps only the status line throws away every real answer.
        /// </summary>
        public static string DescribeFailure(int status, string reason, string body)
        {
            string head = string.IsNullOrWhiteSpace(reason)
                ? $"HTTP {status}"
                : $"HTTP {status} {reason.Trim()}";

            string detail = Summarise(body);

            return detail.Length == 0 ? head : head + " — " + detail;
        }

        /// <summary>
        /// An error body as one bounded line.
        ///
        /// Collapsed to single spaces because a backend error is usually pretty-printed JSON and a
        /// multi-line body would bury the journal. Truncated rather than trusted: this text is
        /// remote, of unknown length, and goes straight into a log.
        /// </summary>
        public static string Summarise(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return string.Empty;

            string flat = Regex.Replace(body, @"\s+", " ").Trim();

            return flat.Length <= MAX_DETAIL_CHARS ? flat : flat.Substring(0, MAX_DETAIL_CHARS) + "…";
        }

        /// <summary>
        /// A message without its reasoning channel — the form the conversation is allowed to carry back.
        ///
        /// ⚠️ This contract declares <c>reasoning_content</c> as a repeated message, so protobuf
        /// serialises it as an ARRAY of objects. llama.cpp/Herdsman refuses that shape outright
        /// ("Failed to parse messages: [json.exception.type_error.302] type must be string, but is array"
        /// — HTTP 500), and it is refused on the way IN, which is what makes it dangerous: the parse
        /// normaliser produces that shape, and the engine hands its own history straight back.
        ///
        /// The model does not need its own earlier thinking replayed either — only what it decided and
        /// what the tools returned. Reasoning is kept in the session record, where the person reads it.
        /// </summary>
        public static ChatMessage WithoutReasoning(ChatMessage message)
        {
            if (message == null)
                return null;

            ChatMessage clean = new ChatMessage()
            {
                Role = message.Role,
                Content = message.Content,

                // ⚠️ A role="tool" message MUST name the call it answers, and this field was added with the
                // native tool channel and MISSED here. The omission is invisible to llama.cpp/Herdsman, which
                // does not check it — every local run passed — while OpenRouter/DeepSeek answers
                // "messages[5]: tool messages must include a non-empty string tool_call_id" (HTTP 400), which
                // reads like a malformed conversation rather than a field this function dropped.
                ToolCallId = message.ToolCallId
            };

            if (message.ToolCalls != null)
                clean.ToolCalls.AddRange(message.ToolCalls);

            // ⚠️ THE FILE PARTS COME TOO — and this line is the difference between an image reaching the
            // model and vanishing in silence. The proxy builds its request by running the history through
            // THIS function (OpenAIClient sends `WithoutReasoning(fullHistory.Messages)`), and then hands the
            // result to ToOpenAIBody. So a part dropped here is a part ToOpenAIBody never sees: `hasParts`
            // stays false, the body goes out as plain text, the call succeeds, and the model answers a
            // question about a picture it was never shown while every log looks clean. That is the exact
            // failure the multimodal design exists to prevent, and it was live until this line: the
            // projection's own test builds its request directly and never went through here, so a green
            // suite proved nothing about the production path.
            //
            // AddRange shares the part OBJECTS (no clone), which is what lets the engine's own resolution —
            // bytes filled immediately before the call, cleared immediately after — work on the same message
            // the proxy serialises. The strip this function performs is about `reasoning_content`, never
            // about a person's file.
            if (message.Parts != null)
                clean.Parts.AddRange(message.Parts);

            return clean;
        }

        /// <summary>
        /// The same conversation, stripped for the wire. Null-safe and order-preserving.
        /// </summary>
        public static List<ChatMessage> WithoutReasoning(IEnumerable<ChatMessage> messages)
        {
            List<ChatMessage> clean = new List<ChatMessage>();

            if (messages == null)
                return clean;

            foreach (ChatMessage message in messages)
                clean.Add(WithoutReasoning(message));

            return clean;
        }

        /// <summary>
        /// Add this step's prompt as the conversation's next USER turn — merged into the turn that is
        /// already last when that turn cannot legally be followed by another user turn.
        ///
        /// ⚠️ Two shapes are legal on OpenAI and FATAL on a strict chat template, and each one was a live
        /// failure against a local llama.cpp endpoint serving `mistralai/ministral-3-3b`:
        ///
        /// 1. **user after user.** The history already ends with the user's ask (`BuildHistory` + the ask) and
        ///    the per-step prompt used to be appended after it, so a fresh thread sent user,user before the
        ///    model had said anything. The template raises "Jinja Exception: After the optional system message,
        ///    conversation roles must alternate user and assistant roles except for tool calls and results"
        ///    and answers HTTP 500 — which reaches the engine as "the proxy returned no response", while the
        ///    same text typed into LM Studio's own chat pane works, because that pane sends one turn.
        /// 2. **user after tool results.** After a native tool call the conversation ends with `tool`; the
        ///    template refuses a user turn there too (assistant-after-tool is accepted, tool-after-tool is
        ///    accepted, user is not). Measured on the same endpoint: [system,user,asst(tc),tool] → 200,
        ///    […,tool,user] → 400, […,tool,asst] → 200.
        ///
        /// So the prompt joins whichever turn is last in those two cases. For a tool result that means the
        /// instruction is carried at the END of the result, under a marker, which is also where the model
        /// needs it: the instruction lands after the output it is asking the model to act on, and everything
        /// before it stays byte-identical so a hosted provider's prompt cache still hits.
        ///
        /// The alternative — moving the standing instructions into the system message — is the cleaner
        /// arrangement and would let a tool step carry no synthetic text at all, but it rewrites the preface
        /// on every step and therefore breaks prompt caching for every model in the estate. Not worth it for
        /// one template's grammar.
        ///
        /// An empty prompt adds nothing; an empty history simply gets the turn.
        /// </summary>
        public static void AppendPromptTurn(ChatHistory history, string text)
        {
            if (history == null || string.IsNullOrWhiteSpace(text))
                return;

            ChatMessage last = history.Messages.Count > 0
                ? history.Messages[history.Messages.Count - 1]
                : null;

            if (last != null && string.Equals(last.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                // Parts are left alone on purpose: they belong to the turn being continued, and the engine
                // clears their bytes immediately after each call.
                last.Content = string.IsNullOrEmpty(last.Content)
                    ? text
                    : last.Content.TrimEnd() + "\n\n" + text;

                return;
            }

            if (last != null && string.Equals(last.Role, "tool", StringComparison.OrdinalIgnoreCase))
            {
                // ⚠️ The marker is not decoration: without it the harness's own instruction reads as part of
                // the tool's output, and a model summarising that output would repeat it to the owner.
                last.Content = (last.Content ?? string.Empty)
                    + "\n\n--- end of tool output ---\n*harness:* " + text;

                return;
            }

            history.Messages.Add(new ChatMessage() { Role = "user", Content = text });
        }

        /// <summary>
        /// The body to POST for a call.
        ///
        /// ⚠️ Text-only traffic is serialised EXACTLY as before — the protobuf JSON, untouched — so nothing
        /// about an existing conversation changes and this can ship before anything uses parts.
        ///
        /// When a message carries file parts the same JSON is REWRITTEN, because the protobuf serialiser
        /// cannot emit the shape an image needs. Left to itself it puts <c>parts</c> on the wire as its own
        /// array while <c>content</c> stays a string, and an OpenAI-compatible backend silently ignores a
        /// field it does not know — so the model never sees the image, the call succeeds, and no log
        /// anywhere says the picture was dropped. That silence is the whole reason this function exists.
        ///
        /// The rewrite gives <c>content</c> the OpenAI content-array shape — a leading text item from the
        /// message's own <c>content</c>, then one item per part, in order — and removes <c>parts</c>.
        /// </summary>
        public static string ToOpenAIBody(OpenAIChatRequest request)
        {
            return ToOpenAIBody(request, null);
        }

        /// <summary>
        /// The same body, with a reasoning budget when the connection wants one.
        ///
        /// ⚠️ `reasoning_effort` is not a tuning knob here, it is a COMPATIBILITY field. On gpt-5.6 and
        /// later, a Chat Completions request that carries function tools is REFUSED unless this is `none`
        /// — and this harness sends tools on every step of every run, so without it an Azure government
        /// deployment answers nothing at all and the failure arrives as a bare 400.
        ///
        /// Sent only when the connection asks for it: an absent value must leave the body byte-for-byte
        /// what it was, because every model in the estate is working with that body today.
        /// </summary>
        public static string ToOpenAIBody(OpenAIChatRequest request, string reasoningEffort)
        {
            bool hasParts = false;

            foreach (ChatMessage message in request.Messages)
            {
                if (message.Parts.Count > 0)
                {
                    hasParts = true;

                    break;
                }
            }

            string effort = string.IsNullOrWhiteSpace(reasoningEffort)
                ? null
                : reasoningEffort.Trim().ToLowerInvariant();

            // The fast path, and the one that must stay untouched: no images, no reasoning budget.
            if (!hasParts && effort == null)
                return request.ToString();

            JsonNode root = JsonNode.Parse(request.ToString());

            if (effort != null)
                root["reasoning_effort"] = effort;

            if (!hasParts)
                return root.ToJsonString();

            if (!(root["messages"] is JsonArray messages))
                return root.ToJsonString();

            for (int index = 0; index < messages.Count && index < request.Messages.Count; index++)
            {
                ChatMessage message = request.Messages[index];

                if (message.Parts.Count == 0)
                    continue;

                // ⚠️ A PART ON A TOOL RESULT IS REFUSED, LOUDLY, BEFORE IT REACHES THE BACKEND. The rewrite below
                // turns `content` into an OpenAI CONTENT ARRAY for every message carrying parts whatever its role,
                // and `role="tool"` with array content is refused by OpenAI-compatible backends. The shape that
                // works is the one the engine now uses: put the image on a FOLLOW-UP USER TURN, which is also
                // exactly what a person attaching a file produces. This throw exists so that shape cannot come
                // back silently, and it names the fix rather than only the failure.
                if (string.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase))
                {
                    throw new NotSupportedException(
                        $"A content part cannot travel on a role=\"tool\" message: a backend will not read an "
                        + $"image on a tool result, because this rewrites the message's content into a "
                        + $"content-array. The engine attaches it on a follow-up user turn instead.");
                }

                JsonArray content = new JsonArray();

                if (!string.IsNullOrEmpty(message.Content))
                    content.Add(TextItem(message.Content));

                foreach (ContentPart part in message.Parts)
                {
                    if (string.Equals(part.Type, "text", StringComparison.OrdinalIgnoreCase))
                    {
                        content.Add(TextItem(part.Text ?? string.Empty));
                    }
                    else if (string.Equals(part.Type, "image", StringComparison.OrdinalIgnoreCase))
                    {
                        content.Add(ImageItem(part));
                    }
                    else
                    {
                        // ⚠️ Loud, never silent. An unknown part type means the engine and the proxy are out
                        // of step, and quietly dropping it is exactly how a caller's document reaches a
                        // model that was never given it.
                        throw new NotSupportedException(
                            $"Content part type [{part.Type}] is not one this proxy can send — engine and "
                            + "proxy must be deployed together.");
                    }
                }

                messages[index]["content"] = content;
                messages[index].AsObject().Remove("parts");
            }

            return root.ToJsonString();
        }

        /// <summary>
        /// Clear every part's bytes, leaving its reference (path, mime, size, sha256) intact — the form a
        /// session may keep.
        ///
        /// The twin of <see cref="WithoutReasoning"/>. That one strips the channel a backend REFUSES, on the
        /// way out; this strips the bytes that would BLOAT a record we intend to keep, on the way in. A
        /// session is machine state and a console drags it to a browser, so a conversation holding base64
        /// images would grow by megabytes a turn and be re-sent on every continuation.
        ///
        /// ⚠️ In place on purpose. A resolved byte string exists only for the duration of one call — the
        /// engine resolves a reference immediately before it and clears it immediately after — and copying
        /// megabytes into a second list only to discard them would defeat the point.
        ///
        /// ⚠️ A part carrying bytes but NO path cannot survive this: nothing would be left to resolve it by.
        /// The engine sets the path when it resolves, so the invariant holds by construction, and the count
        /// is returned so a caller can assert it rather than hope.
        /// </summary>
        public static int StripPartBytes(ChatHistory history)
        {
            int cleared = 0;

            if (history == null)
                return 0;

            foreach (ChatMessage message in history.Messages)
            {
                foreach (ContentPart part in message.Parts)
                {
                    if (part.Content.Length > 0)
                    {
                        part.Content = Google.Protobuf.ByteString.Empty;
                        cleared++;
                    }
                }
            }

            return cleared;
        }

        /// <summary>One `{"type":"text","text":…}` item of a content array.</summary>
        static JsonObject TextItem(string text)
        {
            return new JsonObject
            {
                ["type"] = "text",
                ["text"] = text
            };
        }

        /// <summary>
        /// One `{"type":"image_url","image_url":{"url":"data:…;base64,…"}}` item.
        ///
        /// A data URL rather than a hosted link: the file is on this host, behind no listener the model
        /// could reach, and every hop that could fetch it would be a second file-access decision. The
        /// engine has already decided the model may read it; this carries the bytes, once.
        /// </summary>
        static JsonObject ImageItem(ContentPart part)
        {
            string mime = string.IsNullOrEmpty(part.Mime) ? "application/octet-stream" : part.Mime;

            return new JsonObject
            {
                ["type"] = "image_url",
                ["image_url"] = new JsonObject
                {
                    ["url"] = "data:" + mime + ";base64," + Convert.ToBase64String(part.Content.ToByteArray())
                }
            };
        }
    }
}
