using System;
using System.Collections.Generic;
using ES.Proto.Chat;

namespace ES.Engine.Service
{
    /// <summary>
    /// Makes a STORED conversation safe to replay to a provider before it is continued.
    ///
    /// ⚠️ WHY THIS EXISTS — TWO DIFFERENT 400s, ONE INVARIANT.
    ///
    /// An OpenAI-compatible backend enforces, on the payload it is handed:
    ///   1. every tool_calls id on an assistant message has a matching tool message with that tool_call_id,
    ///      and those tool messages sit immediately after it;
    ///   2. every tool message answers a call that precedes it.
    ///
    /// Stored sessions can break that in two ways that look unrelated:
    ///   * a tool message lost its id — SessionStore.Trim rebuilt messages field-by-field before
    ///     <c>ToolCallId</c> existed, so long results were stored without it. The provider answered
    ///     "messages with role 'tool' must have a 'tool_call_id'". Fixed at the store; the sessions already
    ///     on disk were repaired by ops/repair-tool-call-ids.py.
    ///   * a CALL was never answered — which is what <c>finish</c> does BY DESIGN: the terminator ends the
    ///     run, so it never gets a tool result, and the assistant message carrying it is the last message of
    ///     the conversation. Replaying that session answers "An assistant message with 'tool_calls' must be
    ///     followed by tool messages responding to each 'tool_call_id' …". Measured on the engine host 2026-11-16:
    ///     249 of 273 stored sessions carry an unpaired call, so every finished thread was uncontinuable.
    ///
    /// The rule belongs HERE, at the seam where the stored copy becomes a request, because it has to hold
    /// for sessions written before the fix as well as after it — and because both clients continue a thread
    /// by asking the engine.
    ///
    /// Two passes, in this order, because the order is the whole subtlety: an id-less tool result must get
    /// the chance to claim the call it answers BEFORE anything is invented for that call.
    ///
    ///   pass 1 — tool messages: an id-less (or unmatched) tool message takes the next waiting id of the
    ///            assistant message before it. A tool message with nothing left to answer is DROPPED: the
    ///            backend refuses it, and no honest rewrite of it exists.
    ///   pass 2 — assistant calls: a <c>finish</c> call with no answer is REMOVED (the run ended on it; its
    ///            answer is in the message content and the session's final message, so nothing the model
    ///            needs is lost). Any OTHER unanswered call gets a synthetic tool message saying the run
    ///            ended before the call returned — a lie would be worse than the truth, and later turns stay
    ///            valid, which is the point.
    ///   pass 3 — an assistant turn left with no content, no parts and no calls is dropped, because an empty
    ///            turn is refused too.
    ///
    /// A pure function of the list, so the rule is tested by running it (see SessionReplayTests).
    /// </summary>
    internal static class SessionReplay
    {
        /// <summary>What a repair did, for the one log line at the call site.</summary>
        internal sealed class Report
        {
            public int FinishCallsDropped { get; set; }
            public int CallsAnsweredWithPlaceholder { get; set; }
            public int ToolMessagesRepaired { get; set; }
            public int MessagesDropped { get; set; }

            public bool Changed =>
                FinishCallsDropped > 0 || CallsAnsweredWithPlaceholder > 0
                || ToolMessagesRepaired > 0 || MessagesDropped > 0;

            public override string ToString() =>
                $"finish calls dropped={FinishCallsDropped}, calls answered with a placeholder={CallsAnsweredWithPlaceholder}, "
                + $"tool messages repaired={ToolMessagesRepaired}, messages dropped={MessagesDropped}";
        }

        internal const string PLACEHOLDER =
            "The run ended before this call returned a result, so no output is stored for it. "
            + "This is a record of that, not a result.";

        internal static Report Normalize(ChatHistory history)
        {
            var report = new Report();

            if (history == null || history.Messages == null)
                return report;

            List<ChatMessage> messages = new List<ChatMessage>(history.Messages);

            RepairToolMessages(messages, report);
            AnswerCalls(messages, report);
            DropEmptyTurns(messages, report);

            if (report.Changed)
            {
                history.Messages.Clear();
                history.Messages.Add(messages);
            }

            return report;
        }

        /// <summary>Pass 1: give every tool message the id of the call it answers, or drop it.</summary>
        private static void RepairToolMessages(List<ChatMessage> messages, Report report)
        {
            for (int i = 0; i < messages.Count; i++)
            {
                ChatMessage message = messages[i];

                if (message == null || !IsRole(message, "tool"))
                    continue;

                if (AnswersAPrecedingCall(messages, i, message.ToolCallId))
                    continue;

                string waiting = NextWaitingId(messages, i);

                if (waiting != null)
                {
                    message.ToolCallId = waiting;

                    report.ToolMessagesRepaired++;
                }
                else
                {
                    messages.RemoveAt(i);
                    i--;

                    report.MessagesDropped++;
                }
            }
        }

        /// <summary>Pass 2: every call an assistant message makes must be answered, before the next turn.</summary>
        private static void AnswerCalls(List<ChatMessage> messages, Report report)
        {
            for (int i = 0; i < messages.Count; i++)
            {
                ChatMessage message = messages[i];

                if (message == null || !IsRole(message, "assistant") || message.ToolCalls.Count == 0)
                    continue;

                // ⚠️ An EMPTY id is the other half of the old Trim defect: the call was stamped in memory but
                // the stored copy lost it, and a call with no id cannot be answered at all.
                foreach (ToolCall call in message.ToolCalls)
                {
                    if (call != null && string.IsNullOrWhiteSpace(call.Id))
                    {
                        call.Id = "call_" + Guid.NewGuid().ToString("N");

                        report.ToolMessagesRepaired++;
                    }
                }

                // The answers it is allowed to use: the consecutive tool messages that follow it.
                var answered = new HashSet<string>(StringComparer.Ordinal);
                int end = i + 1;

                while (end < messages.Count && messages[end] != null && IsRole(messages[end], "tool"))
                {
                    if (!string.IsNullOrWhiteSpace(messages[end].ToolCallId))
                        answered.Add(messages[end].ToolCallId);

                    end++;
                }

                var unanswered = new List<ToolCall>();

                foreach (ToolCall call in message.ToolCalls)
                {
                    if (call != null && !answered.Contains(call.Id))
                        unanswered.Add(call);
                }

                foreach (ToolCall call in unanswered)
                {
                    if (IsFinish(call))
                    {
                        // The terminator ENDS the run: it was never going to be answered, and replaying it is
                        // what the provider refuses.
                        message.ToolCalls.Remove(call);

                        report.FinishCallsDropped++;

                        continue;
                    }

                    messages.Insert(end, new ChatMessage
                    {
                        Role = "tool",
                        ToolCallId = call.Id,
                        Content = PLACEHOLDER
                    });

                    end++;

                    report.CallsAnsweredWithPlaceholder++;
                }
            }
        }

        /// <summary>Pass 3: an assistant turn with nothing in it is refused as well.</summary>
        private static void DropEmptyTurns(List<ChatMessage> messages, Report report)
        {
            for (int i = messages.Count - 1; i >= 0; i--)
            {
                ChatMessage message = messages[i];

                bool empty = message == null
                             || (IsRole(message, "assistant")
                                 && string.IsNullOrWhiteSpace(message.Content)
                                 && message.Parts.Count == 0
                                 && message.ToolCalls.Count == 0);

                if (!empty)
                    continue;

                messages.RemoveAt(i);

                report.MessagesDropped++;
            }
        }

        private static bool IsRole(ChatMessage message, string role) =>
            string.Equals((message.Role ?? string.Empty).Trim(), role, StringComparison.OrdinalIgnoreCase);

        /// <summary>Whether this tool message answers a call of the assistant message before it.</summary>
        private static bool AnswersAPrecedingCall(List<ChatMessage> messages, int index, string toolCallId)
        {
            if (string.IsNullOrWhiteSpace(toolCallId))
                return false;

            int assistant = PrecedingAssistant(messages, index);

            if (assistant < 0)
                return false;

            foreach (ToolCall call in messages[assistant].ToolCalls)
            {
                if (call != null && string.Equals(call.Id, toolCallId, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The first call id of the preceding assistant message that no tool message has claimed yet, or null
        /// when everything it asked for is already answered.
        /// </summary>
        private static string NextWaitingId(List<ChatMessage> messages, int index)
        {
            int assistant = PrecedingAssistant(messages, index);

            if (assistant < 0)
                return null;

            var claimed = new HashSet<string>(StringComparer.Ordinal);

            for (int i = assistant + 1; i < messages.Count; i++)
            {
                if (messages[i] == null)
                    continue;

                if (!IsRole(messages[i], "tool"))
                    break;

                if (!string.IsNullOrWhiteSpace(messages[i].ToolCallId))
                    claimed.Add(messages[i].ToolCallId);
            }

            foreach (ToolCall call in messages[assistant].ToolCalls)
            {
                if (call != null && !string.IsNullOrWhiteSpace(call.Id) && !claimed.Contains(call.Id))
                    return call.Id;
            }

            return null;
        }

        /// <summary>
        /// The assistant message this tool run belongs to: the nearest non-tool message before
        /// <paramref name="index"/> — which is the assistant turn unless the record is broken.
        /// </summary>
        private static int PrecedingAssistant(List<ChatMessage> messages, int index)
        {
            for (int i = index - 1; i >= 0; i--)
            {
                if (messages[i] == null || IsRole(messages[i], "tool"))
                    continue;

                return IsRole(messages[i], "assistant") ? i : -1;
            }

            return -1;
        }

        private static bool IsFinish(ToolCall call) =>
            call?.Function != null
            && string.Equals(call.Function.Name, EngineTerminator.FINISH_TOOL, StringComparison.OrdinalIgnoreCase);
    }
}
