using ES.Proto.Chat;
using System;
using System.Collections.Generic;

namespace ES.Engine.Service
{
    /// <summary>
    /// The context window, and what happens when a run outgrows it.
    ///
    /// A run that dies of context dies having lost everything it learned, and the message list is the one
    /// thing in a run that grows without limit. So before each model call the engine measures the list and,
    /// once it has passed the upper threshold, has an LLM summarise the middle of it down towards the
    /// target.
    ///
    /// ⚠️ The measurement is an ESTIMATE — characters ÷ 4. There is no tokenizer in this engine and there
    /// is not going to be one: the estimate only has to be good enough to decide "this is getting close",
    /// and the thresholds are percentages precisely so a rough number is safe. A connection's window is
    /// something a person told us; the estimate is a guess, and the gap between the two is why the upper
    /// threshold is 75% rather than 95%.
    ///
    /// Everything here is a pure function of the message list and the settings, so the rules can be tested
    /// without a model, a proxy, or a window that happens to be full.
    /// </summary>
    internal static class EngineContext
    {
        // ---- Settings ------------------------------------------------------
        // Read from the engine's configuration, editable in the console's LLM Proxy page.

        /// <summary>The window assumed for a connection that does not declare one.</summary>
        public const int DEFAULT_WINDOW = 32768;

        /// <summary>Summarise when the estimate passes this share of the window.</summary>
        public const int DEFAULT_UPPER_PERCENT = 75;

        /// <summary>And aim the summary at this share, so the next stretch has room.</summary>
        public const int DEFAULT_TARGET_PERCENT = 30;

        public const string WINDOW_SETTING = "CONTEXTWINDOW";
        public const string UPPER_SETTING = "SUMMARISEUPPER";
        public const string TARGET_SETTING = "SUMMARISETARGET";
        public const string MODEL_SETTING = "SUMMARISEMODEL";

        /// <summary>
        /// The owner's rule for an attached image: shrink it so its FILE SIZE fits this budget.
        ///
        /// A byte budget rather than a pixel cap because pixels are the wrong unit for it — a 3000x2000 PNG
        /// of flat colour is tiny while a 1200x800 photo is large. Shrinking always keeps the aspect ratio.
        /// 1 MiB is generous for a screenshot and costs about a thousand tokens (≈1,000 px per token,
        /// measured against the inference host's Qwen3.8-27B on 2026-10-14).
        /// </summary>
        public const int DEFAULT_IMAGE_MAX_BYTES = 1048576;

        public const string IMAGE_MAX_SETTING = "IMAGEMAXBYTES";

        /// <summary>
        /// The default ceiling on an agent's MEMORY FILE, in BYTES.
        ///
        /// ⚠️ BYTES, not characters: memory is re-sent in full on the first call of EVERY run, so the size of
        /// the file is a per-run cost — and characters stop being bytes the moment a line is non-ASCII. A
        /// cap counted in characters would let a CJK memory grow to roughly three times what the owner
        /// allowed, on every call of every run.
        ///
        /// Small on purpose: memory is what the agent believes about itself and its owner, and the moment it
        /// grows to a transcript it has stopped being a memory and become a second context window.
        /// </summary>
        public const int DEFAULT_MEMORY_MAX_BYTES = 4096;

        public const string MEMORY_MAX_SETTING = "MEMORYMAXBYTES";

        /// <summary>
        /// How many recent messages are kept verbatim.
        ///
        /// Not configurable on purpose: a run that cannot see what it just did will do it again, and six
        /// messages is enough for the last exchange and its tool results. It is also small enough that the
        /// summary has somewhere to go.
        /// </summary>
        public const int KEEP_RECENT_MESSAGES = 6;

        /// <summary>
        /// Below this many messages in the middle, summarising costs more than it saves — the call itself
        /// has a price, and a summary of two messages is not a summary.
        /// </summary>
        public const int MIN_MESSAGES_TO_SUMMARISE = 3;

        public const int CHARS_PER_TOKEN = 4;

        /// <summary>
        /// Roughly how many tokens a message list will cost.
        ///
        /// Characters ÷ 4 over role and content, plus a small fixed cost per message for the framing every
        /// chat API adds. Deliberately an over-estimate: being early to summarise is cheap, being late is a
        /// failed run.
        /// </summary>
        internal static long EstimateTokens(IEnumerable<ChatMessage> messages)
        {
            if (messages == null)
                return 0;

            long characters = 0;
            long count = 0;

            foreach (ChatMessage message in messages)
            {
                if (message == null)
                    continue;

                count++;

                characters += (message.Content ?? string.Empty).Length;
                characters += (message.Role ?? string.Empty).Length;

                // Tool calls are part of what the model was sent, and they can be long: a patch or a file
                // write is a tool call with a large argument body.
                if (message.ToolCalls != null)
                {
                    foreach (ToolCall call in message.ToolCalls)
                    {
                        if (call == null || call.Function == null)
                            continue;

                        characters += (call.Function.Name ?? string.Empty).Length;
                        characters += call.Function.Arguments == null ? 0 : call.Function.Arguments.ToString().Length;
                    }
                }
            }

            return (characters / CHARS_PER_TOKEN) + (count * MESSAGE_FRAME_TOKENS);
        }

        /// <summary>Framing per message (role markers, separators) — a few tokens each, counted so they are not free.</summary>
        const int MESSAGE_FRAME_TOKENS = 4;

        /// <summary>
        /// Whether the list has passed the upper threshold of the window.
        /// </summary>
        internal static bool ShouldCompact(long estimatedTokens, int window, int upperPercent)
        {
            if (window <= 0)
                return false;

            long threshold = window * (long)ClampPercent(upperPercent, DEFAULT_UPPER_PERCENT) / 100;

            return estimatedTokens > threshold;
        }

        /// <summary>
        /// The window to measure against: the connection's own if it declares one, otherwise the engine's
        /// default. A connection that says 0 has not been told a window, and pretending otherwise would
        /// silently disable the whole mechanism for it.
        /// </summary>
        internal static int WindowFor(int connectionWindow, int engineDefault)
        {
            if (connectionWindow > 0)
                return connectionWindow;

            return engineDefault > 0 ? engineDefault : DEFAULT_WINDOW;
        }

        /// <summary>
        /// A percentage that makes sense: 1–100, or the fallback when the setting is nonsense.
        /// </summary>
        internal static int ClampPercent(int percent, int fallback)
        {
            if (percent < 1 || percent > 100)
                return fallback;

            return percent;
        }

        /// <summary>
        /// What a compaction keeps, and what it hands to the summariser.
        ///
        /// Kept as it is: **every system message** — the agent's prompt, its memory and its pinned skills are
        /// rebuilt by the engine and are not the summariser's to rewrite — and **the thread's opening
        /// message**, because the ask is the one thing a summary must never lose. Kept verbatim: the **last
        /// few messages**, so the run still knows what it just did.
        ///
        /// Everything between the opening and the tail is the middle, and the middle is what gets summarised.
        /// Returns false when there is nothing worth summarising.
        ///
        /// ⚠️ **The three lists partition the input**: every message lands in exactly one of them, so nothing
        /// is lost and nothing is counted twice. That is an invariant, not an accident — the obvious
        /// implementation hoists every system message into the opening and then slices the tail by position,
        /// which duplicates a system message that appears late (a summary from an earlier compaction) and
        /// silently drops another message to compensate.
        ///
        /// ⚠️ **A previous summary is NOT protected.** It sits in the middle and gets summarised again, and
        /// that is deliberate: protecting it means the opening grows by a brief on every compaction, so a
        /// long run ends up carrying five briefs plus the prompt and the pinned skills as "what must be
        /// kept", until nothing can be compacted at all. Seen on a live run: 17,500 tokens of opening after
        /// five compactions, and the guards then refusing every attempt. The brief instruction asks for the
        /// decisions, refusals and paths to be preserved, so a second pass over a brief keeps what matters.
        /// A constant opening with some detail lost twice beats an opening that grows until the mechanism
        /// stops working.
        /// </summary>
        internal static bool SplitForCompaction(
            IList<ChatMessage> messages,
            int keepRecent,
            out List<ChatMessage> opening,
            out List<ChatMessage> middle,
            out List<ChatMessage> tail)
        {
            opening = new List<ChatMessage>();
            middle = new List<ChatMessage>();
            tail = new List<ChatMessage>();

            if (messages == null || messages.Count == 0)
                return false;

            // The opening: the leading system messages, then the first thing that is not one — the ask.
            int openingEnd = 0;

            while (openingEnd < messages.Count && IsSystem(messages[openingEnd]))
                openingEnd++;

            if (openingEnd < messages.Count)
                openingEnd++;       // the ask, kept whether or not it is a system message

            int keep = keepRecent < 1 ? KEEP_RECENT_MESSAGES : keepRecent;
            int tailStart = Math.Max(openingEnd, messages.Count - keep);

            for (int index = 0; index < openingEnd; index++)
                opening.Add(messages[index]);

            for (int index = openingEnd; index < tailStart; index++)
                middle.Add(messages[index]);

            for (int index = tailStart; index < messages.Count; index++)
                tail.Add(messages[index]);

            return middle.Count >= MIN_MESSAGES_TO_SUMMARISE;
        }

        /// <summary>
        /// Whether the middle is worth a model call at all.
        ///
        /// Everything a compaction must keep — the prompt, the memory, the pinned skills, the ask and the tail —
        /// stays exactly where it is, so a middle that is a small share of the whole cannot move the number
        /// much. Summarising it would spend a model call to free a few hundred tokens, and then fire again on
        /// the next step, which is a loop that costs a call per step to achieve nothing.
        ///
        /// A quarter of the history is the line, and it is a judgement rather than a law: below it, the call is
        /// not worth making.
        ///
        /// Learned from a live run: an agent carrying ~6,400 tokens of prompt, memory and pinned skills in an
        /// 8,000-token window has no middle worth summarising, and said so rather than spinning.
        /// </summary>
        internal static bool MiddleIsWorthSummarising(long estimated, long middleTokens)
        {
            return estimated > 0 && middleTokens * 4 >= estimated;
        }

        /// <summary>
        /// Whether to ask the summariser again after it has already failed once.
        ///
        /// A summariser that failed will usually fail again on the very next step: the middle it is handed has
        /// barely changed. Retrying each step is how a run spends thirty model calls rediscovering one failure
        /// — seen on a live run, which grew to four times its window while the log filled with the same
        /// sentence. A failure waits for the history to grow by a quarter before it is tried again.
        /// </summary>
        internal static bool ShouldRetrySummariser(long estimated, long failedAt)
        {
            if (failedAt <= 0)
                return true;

            return estimated >= failedAt + (failedAt / 4);
        }

        /// <summary>
        /// Whether a message is a turn that says NOTHING: an assistant message with no content and no
        /// tool call.
        ///
        /// ⚠️ This is not a cosmetic shape. A reasoning model spends a turn thinking and can return the
        /// whole thing — including the tool call it decided on — inside its reasoning channel, leaving
        /// <c>content</c> empty. That is not a step, and if it is ever sent back the backend refuses the
        /// WHOLE request: llama.cpp/Herdsman answers *"Assistant message must contain either 'content'
        /// or 'tool_calls'!"* with HTTP 400, the proxy does not retry a 4xx, and the run dies reporting
        /// "the LLM proxy returned no response". Seen live: **1 turn in 10** from Qwen3.8-27B, which
        /// killed a 20-step routine essentially every time while a single chat call sailed through.
        ///
        /// Only ASSISTANT turns. An empty user message is some caller's mistake, not this one, and
        /// dropping it would delete something a person said.
        /// </summary>
        internal static bool IsEmptyAssistantTurn(ChatMessage message)
        {
            if (message == null)
                return false;

            if (!string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrWhiteSpace(message.Content))
                return false;

            return message.ToolCalls == null || message.ToolCalls.Count == 0;
        }

        /// <summary>
        /// Remove trailing empty assistant turns and say how many went, so the caller can report it.
        ///
        /// Trailing only, deliberately: a turn in the middle of a history has already been answered
        /// around, and rewriting the past is not this function's job. Returns 0 for a healthy history
        /// and touches nothing.
        /// </summary>
        internal static int DropTrailingEmptyTurns(ChatHistory history)
        {
            if (history == null || history.Messages == null)
                return 0;

            int dropped = 0;

            while (history.Messages.Count > 0
                   && IsEmptyAssistantTurn(history.Messages[history.Messages.Count - 1]))
            {
                history.Messages.RemoveAt(history.Messages.Count - 1);

                dropped++;
            }

            return dropped;
        }

        static bool IsSystem(ChatMessage message) =>
            message != null && string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The message that takes the summarised block's place.
        ///
        /// ⚠️ An `assistant` message, and the role is load-bearing in both directions.
        ///
        /// It was a `system` message, chosen so it could not be mistaken for something the owner said. That
        /// still holds — it is not the owner's channel, and it is headed so it cannot be read as an
        /// instruction — but **some backends refuse a system message that is not at the very front**:
        /// llama.cpp/Herdsman answers *"Jinja Exception: System message must be at the beginning"* with
        /// HTTP 500, and the summary lands mid-list by construction. A 500 is not retried, so the compaction
        /// that was supposed to save the run killed it instead.
        ///
        /// ⚠️ The obvious repair — hoist it to the front — is WORSE, and the reason is worth keeping: the
        /// summary describes work done AFTER the ask, so putting it before the ask inverts the thread and
        /// invites the model to read the ask as a follow-up to work it cannot attribute. So the position
        /// stays (after the ask, where the work happened) and the ROLE moves instead. Chronology is not
        /// negotiable; the role is.
        /// </summary>
        internal static ChatMessage BuildSummaryMessage(string summary, int summarised)
        {
            string content =
                "## Earlier in this thread\n\n"
                + $"The engine summarised {summarised} earlier message(s) to stay inside the model's context "
                + "window. What follows is that summary, not a new instruction. The full log is in the "
                + "session record.\n\n"
                + (summary ?? string.Empty).Trim();

            return new ChatMessage() { Role = "assistant", Content = content };
        }

        /// <summary>
        /// The message list as it must go on the wire.
        ///
        /// ⚠️ A message list is an INPUT, and every backend has its own rules about what it will accept as
        /// one. All four of these were found by runs dying on the live backend, not by reading a spec:
        ///
        ///   1. no assistant turn with neither content nor a tool call — refused with
        ///      *"Assistant message must contain either 'content' or 'tool_calls'!"* (400);
        ///   2. every `system` message at the very front — refused with
        ///      *"Jinja Exception: System message must be at the beginning"* (500);
        ///   3. the list may not END with two or more assistant turns — refused with
        ///      *"Cannot have 2 or more assistant messages at the end of the list."* (400);
        ///   4. no reasoning channel replayed (handled where the request is built — `WireFormat`).
        ///
        /// ⚠️ Repairs here rather than at each producer. Rule 2 was broken by the compaction and rule 3 can be
        /// broken by the run loop alone (a step with no tool call appends nothing, so assistant turns
        /// accumulate at the end) — and rules 1 and 2 have each been fixed once already at a call site. One
        /// function at the boundary owns the whole class, so the next code path that builds a history cannot
        /// reintroduce one of them quietly.
        ///
        /// ⚠️ Returns a COPY: the engine's own history is left exactly as the model produced it, because the
        /// session record should hold what actually happened. This is a transport concern.
        /// </summary>
        internal static ChatHistory ForSending(ChatHistory history)
        {
            ChatHistory wire = new ChatHistory();

            if (history == null)
                return wire;

            wire.Id = history.Id;
            wire.Model = history.Model;

            if (history.Messages == null)
                return wire;

            // Rule 2: the system messages first, in the order they arrived.
            foreach (ChatMessage message in history.Messages)
            {
                if (IsSystem(message))
                    wire.Messages.Add(message);
            }

            foreach (ChatMessage message in history.Messages)
            {
                if (IsSystem(message))
                    continue;

                // Rule 1.
                if (IsEmptyAssistantTurn(message))
                    continue;

                wire.Messages.Add(message);
            }

            // Rule 3: collapse a trailing run of assistant turns into one. Trailing only — the backend
            // tolerates them elsewhere, and rewriting the middle would be a repair nobody asked for.
            while (wire.Messages.Count >= 2
                   && IsAssistant(wire.Messages[wire.Messages.Count - 1])
                   && IsAssistant(wire.Messages[wire.Messages.Count - 2]))
            {
                ChatMessage last = wire.Messages[wire.Messages.Count - 1];

                wire.Messages.RemoveAt(wire.Messages.Count - 1);

                MergeInto(wire.Messages[wire.Messages.Count - 1], last);
            }

            return wire;
        }

        /// <summary>
        /// Fold one turn's content and tool calls into the turn before it.
        ///
        /// Nothing is dropped where it can be carried: merging is how rule 3 is satisfied without losing
        /// what the model said, which dropping the extra turn would. Tool calls come across too, or a
        /// merged turn could lose the only record of a call that ran.
        /// </summary>
        static void MergeInto(ChatMessage target, ChatMessage other)
        {
            string first = target.Content ?? string.Empty;
            string second = other.Content ?? string.Empty;

            target.Content = string.IsNullOrEmpty(second)
                ? first
                : (string.IsNullOrEmpty(first) ? second : first + "\n\n" + second);

            if (other.ToolCalls != null)
                target.ToolCalls.AddRange(other.ToolCalls);
        }

        static bool IsAssistant(ChatMessage message) =>
            message != null && string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// What the summariser is asked for.
        ///
        /// A brief with headings rather than "summarise this": a model asked for a summary writes prose about
        /// the session, and prose about a session loses the paths, the commit ids and the refusals — which
        /// are the only parts that matter to whoever carries on.
        /// </summary>
        internal static string BuildSummaryInstruction(int targetPercent, int window)
        {
            int targetTokens = Math.Max(1, window * ClampPercent(targetPercent, DEFAULT_TARGET_PERCENT) / 100);

            return
                "You are summarising the earlier part of a working session so the same agent can carry on after "
                + "its context was trimmed. What you write REPLACES those messages, so anything you leave out "
                + "is gone for good.\n\n"
                + $"Write a brief, not a story, and keep it under {targetTokens} tokens. Cover all five, in this "
                + "order, and write \"none\" rather than dropping a heading:\n\n"
                + "  1. What was asked, and by whom.\n"
                + "  2. What was decided, with the reasoning that made it the decision.\n"
                + "  3. What was actually done — files, paths, commits, hosts, and what the tools returned.\n"
                + "  4. What was tried and failed, or was refused, and why. Do not lose a refusal: a refusal is "
                + "a decision someone already made.\n"
                + "  5. What is still open, and the next step as it stood.\n\n"
                + "Names, paths, ids and numbers exactly as they appeared — a paraphrase of a path is a wrong "
                + "path. Do not add anything that did not happen, and do not guess at a value you were not "
                + "shown; if something is uncertain, say that it is uncertain.\n\n"
                + "Reply with the brief only. No preamble, no questions, and no tool calls.";
        }
    }
}