using System;
using System.Collections.Generic;
using System.Text;

namespace ES.Central.Ui
{
    /// <summary>
    /// One event, in the shape BOTH renderers can produce: the stored log (<c>SessionEvent</c>) and the live
    /// stream (<c>OperationProgress</c>). The two protos name their fields differently — message/agentmsg,
    /// context/agentcontext — which is exactly why the console reads them through this type instead of each
    /// view growing its own idea of what an event is.
    /// </summary>
    public sealed class TranscriptEvent
    {
        public int Step { get; set; }

        /// <summary>
        /// Which TURN of the thread this event belongs to (0 when the source does not say).
        ///
        /// ⚠️ STEP NUMBERS RESTART AT 1 ON EVERY RUN, and a continued thread is a new run. Keying a transcript
        /// by step alone therefore merges turn 2's "step 1" into turn 1's — the continued run looked like it had
        /// overwritten the earlier steps. The pair (turn, step) is the identity; see SessionTree.StepFor.
        /// </summary>
        public int Turn { get; set; }

        public string Role { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public bool Success { get; set; } = true;
        public DateTime? When { get; set; }

        /// <summary>
        /// What this event IS, straight from the engine (<c>SessionEvent.kind</c> / <c>OperationProgress.kind</c>).
        /// <see cref="EventKind.Unspecified"/> — every event recorded before the field existed, and any site that
        /// has not been taught to set it — means "work it out from the wording of <c>State</c>", which is what
        /// this class did for everything until 2026-10-09.
        /// </summary>
        public EventKind Kind { get; set; } = EventKind.Unspecified;

        /// <summary>
        /// The tool this event is about, when it is about one — <c>SessionEvent.toolname</c> /
        /// <c>OperationProgress.toolname</c>. Empty for everything else, and for every event recorded before the
        /// field existed (which is why the state line is still parsed as the fallback).
        /// </summary>
        public string ToolName { get; set; } = string.Empty;
    }

    /// <summary>A tool call, its result when it has one, and the notes about it.</summary>
    public sealed class ToolNode
    {
        public string Name { get; set; } = string.Empty;

        /// <summary>The call's JSON, lifted out of the model's prose — this is the bracket notation a reader sees otherwise.</summary>
        public string CallJson { get; set; } = string.Empty;

        /// <summary>What the model said around the call, with the JSON taken out.</summary>
        public string CallProse { get; set; } = string.Empty;

        public string ResultState { get; set; } = string.Empty;
        public string ResultMessage { get; set; } = string.Empty;
        public bool HasResult { get; set; }
        public bool ResultOk { get; set; } = true;
    }

    /// <summary>One step of a run: what the model said, the calls it made, and what was said about them.</summary>
    public sealed class StepNode
    {
        /// <summary>The turn (run) this step belongs to. 0 when the source did not say.</summary>
        public int Turn { get; set; }

        public int Step { get; set; }
        public List<ToolNode> Tools { get; } = new List<ToolNode>();
        public List<string> Notes { get; } = new List<string>();

        /// <summary>The model's own prose for this step — collapsed by default when rendered.</summary>
        public List<string> Model { get; } = new List<string>();
    }

    /// <summary>Something said about the thread rather than about a step: the prompt, the startup lines, the ending.</summary>
    public sealed class ThreadLine
    {
        public string Role { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public bool Success { get; set; } = true;
    }

    /// <summary>
    /// One TURN of a continued thread: its prompt/startup lines, its steps, and the summary/usage lines written
    /// after the last step. ⚠️ These three lists belong to the turn, not to the whole thread. The stored log
    /// is chronological, so a turn's summary and token-usage lines sit immediately after its last step and
    /// before the next turn's prompt. Keeping them in one flat per-thread tail made every earlier turn's
    /// ending read as if it came after the newest turn's work.
    /// </summary>
    public sealed class TranscriptTurn
    {
        /// <summary>The turn number from the source, or 0 for live/legacy events that do not name one.</summary>
        public int Turn { get; set; }

        public List<ThreadLine> Before { get; } = new List<ThreadLine>();
        public List<StepNode> Steps { get; } = new List<StepNode>();
        public List<ThreadLine> After { get; } = new List<ThreadLine>();
    }

    /// <summary>A whole thread, arranged as its turns in order; each turn owns its steps and summary lines.</summary>
    public sealed class Transcript
    {
        public List<TranscriptTurn> Turns { get; } = new List<TranscriptTurn>();

        public bool HasSteps => Turns.Exists(t => t.Steps.Count > 0);
    }

    /// <summary>
    /// Turns a flat list of events into that tree.
    ///
    /// ⚠️ WHY THE CLASSIFICATION IS BY STATE PREFIX. The engine records what happened in `state` — "Tool call
    /// detected -> run_command", "Result of tool 'run_command': exit 0 …" — and these two literals are the
    /// contract between engine and console. They live HERE, once, so a change on either side has one place to
    /// look; the alternative (a `kind` field on the event) is the cleaner fix if this ever grows a third
    /// consumer.
    ///
    /// ⚠️ AND WHY IT TOLERATES EVENTS WITH NO STEP. Sessions recorded before the step field existed have none,
    /// so `step` is 0 on every event and there is nothing to group by. Those runs still render: the events fall
    /// back to one unnumbered step in the order they arrived, which is exactly how they read today.
    /// </summary>
    public static class SessionTree
    {
        public const string CALL_PREFIX = "Tool call detected -> ";
        public const string RESULT_PREFIX = "Result of tool '";

        /// <summary>
        /// ⚠️ The NATIVE channel's literals. The text convention was retired on 2026-10-09, so these are now the
        /// only ones a NEW run produces — but the text ones above are still matched, because every session
        /// recorded before that date is full of them and a transcript must keep rendering its own history.
        ///
        /// The engine writes them in <c>AgentWorkerThread.AnswerNativeToolCallsAsync</c>; a change on either side
        /// has this one place to look.
        ///
        /// ⚠️ The result/refusal split is load-bearing. A call whose arguments will not parse, or whose tool
        /// throws, is reported as "Refusal of native tool …" — NOT the same prefix as a result — so a matcher
        /// that only knew "Result of" dropped every failed call into the notes, which is precisely the case a
        /// reader most wants to see as a tool.
        /// </summary>
        public const string NATIVE_CALL_PREFIX = "Native tool call -> ";
        public const string NATIVE_RESULT_PREFIX = "Result of native tool '";
        public const string NATIVE_REFUSAL_PREFIX = "Refusal of native tool '";

        /// <summary>
        /// True for a line that OPENS a tool node.
        ///
        /// ⚠️ The KIND is asked first and the wording is only the fallback: an event that says it is a tool call
        /// IS one, whatever its `state` happens to read. The wording is still consulted for
        /// <see cref="EventKind.Unspecified"/>, because that is what every event recorded before the kind field
        /// existed carries — and for the prose channels, which are exactly the ones that drifted.
        /// </summary>
        public static bool IsCall(EventKind kind, string state)
        {
            if (kind == EventKind.ToolCall)
                return true;

            if (kind != EventKind.Unspecified)
                return false;

            return state != null
                   && (state.StartsWith(CALL_PREFIX, StringComparison.OrdinalIgnoreCase)
                       || state.StartsWith(NATIVE_CALL_PREFIX, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>True for a line that ANSWERS a tool node — a result, a refusal, or the old wording.</summary>
        public static bool IsResult(EventKind kind, string state)
        {
            if (kind == EventKind.ToolResult || kind == EventKind.ToolRefusal)
                return true;

            if (kind != EventKind.Unspecified)
                return false;

            return state != null
                   && (state.StartsWith(RESULT_PREFIX, StringComparison.OrdinalIgnoreCase)
                       || state.StartsWith(NATIVE_RESULT_PREFIX, StringComparison.OrdinalIgnoreCase)
                       || state.StartsWith(NATIVE_REFUSAL_PREFIX, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// The tool's name for a CALL line: the structured field when the engine set it, otherwise the name
        /// parsed off the wording (which is what every event recorded before `toolname` existed needs).
        /// </summary>
        public static string ToolNameFromCall(string toolName, string state)
        {
            if (!string.IsNullOrWhiteSpace(toolName))
                return toolName.Trim();

            if (state == null)
                return string.Empty;

            foreach (string prefix in new[] { CALL_PREFIX, NATIVE_CALL_PREFIX })
            {
                if (state.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return state.Substring(prefix.Length).Trim();
            }

            return string.Empty;
        }

        /// <summary>The engine's label in front of a model line, which is not part of what the model said.</summary>
        public const string APPROACH_PREFIX = "Approach stated by the model";

        /// <summary>Roles whose words are the model's, and therefore prose to render rather than a log line.</summary>
        public const string ROLE_TOOL = "tool";
        public const string ROLE_AGENT = "agent";
        public const string ROLE_PLAN = "plan";
        public const string ROLE_SYSTEM = "system";

        /// <summary>The engine's other two prefixes, alongside CALL_PREFIX/RESULT_PREFIX above.</summary>
        public const string TOOL_RESULT_PREFIX = "Tool result";
        public const string PLAN_PREFIX = "Plan generated";

        /// <summary>
        /// The role of a LIVE event, inferred from its state and message.
        ///
        /// ⚠️ WHY THIS EXISTS: the stored log carries a role per event and the live stream does not —
        /// `OperationProgress` has no role field at all. This MIRRORS `SessionStore.ClassifyRole` in the engine, so
        /// both sides reach the same answer from the same evidence; the marker comment names the source so a
        /// change there has somewhere to lead.
        ///
        /// ⚠️ AND WHY IT TAKES THE MESSAGE. The first version classified by state prefix alone, which put the
        /// run's FINAL ANSWER under "system": its state is "Harness operation complete" and nothing about that
        /// prefix says the model is talking — the message does. The engine's rule is the one to copy: a tool
        /// prefix is a tool, and **anything carrying a message is the model's words**.
        /// </summary>
        public static string RoleForLive(EventKind kind, string state, string message)
        {
            string text = state ?? string.Empty;

            // ⚠️ Through the same two rules the tree uses, so a live run and the same run read afterwards
            // classify identically — a native result used to fall through here as ROLE_SYSTEM.
            if (IsCall(kind, text) || IsResult(kind, text)
                || (kind == EventKind.Unspecified && text.StartsWith(TOOL_RESULT_PREFIX, StringComparison.OrdinalIgnoreCase)))
                return ROLE_TOOL;

            if (kind == EventKind.Plan
                || (kind == EventKind.Unspecified && text.StartsWith(PLAN_PREFIX, StringComparison.OrdinalIgnoreCase)))
                return ROLE_PLAN;

            if (string.IsNullOrWhiteSpace(message))
                return ROLE_SYSTEM;

            return ROLE_AGENT;
        }

        /// <summary>
        /// The engine's own label off a model line. "Approach stated by the model -> &lt;the words&gt;" is a state
        /// line, and the reader wants the words: a one-line preview that begins "Approach stated by the model ->"
        /// has spent its only line on the label. Kept beside the other two prefixes because all three are the
        /// engine/console contract.
        /// </summary>
        public static string StripLabel(string state)
        {
            if (string.IsNullOrWhiteSpace(state))
                return string.Empty;

            string text = state.Trim();

            if (text.StartsWith(APPROACH_PREFIX, StringComparison.OrdinalIgnoreCase))
                text = text.Substring(APPROACH_PREFIX.Length).TrimStart(' ', '-', '>', '—');

            return text;
        }

        public static Transcript Build(IEnumerable<TranscriptEvent> events)
        {
            Transcript transcript = new Transcript();

            if (events == null)
                return transcript;

            TranscriptTurn currentTurn = null;
            StepNode currentStep = null;

            foreach (TranscriptEvent ev in events)
            {
                if (ev == null)
                    continue;

                string state = ev.State ?? string.Empty;

                // A tool call opens a node inside the step and turn it belongs to.
                if (IsCall(ev.Kind, state))
                {
                    TranscriptTurn turn = TurnFor(transcript, ev.Turn, ref currentTurn);
                    StepNode step = StepFor(turn, ev.Step, ref currentStep);

                    ToolNode tool = new ToolNode() { Name = ToolNameFromCall(ev.ToolName, state) };

                    SplitToolJson(ev.Message, out string prose, out string json);

                    tool.CallProse = prose;
                    tool.CallJson = json;

                    step.Tools.Add(tool);

                    continue;
                }

                // Its result attaches to that call — the last one in this step with the same tool name, which is
                // what makes a call/result pair exact even when a step makes several calls.
                if (IsResult(ev.Kind, state))
                {
                    TranscriptTurn turn = TurnFor(transcript, ev.Turn, ref currentTurn);
                    StepNode step = StepFor(turn, ev.Step, ref currentStep);

                    string name = ToolNameFromResult(ev.ToolName, state);

                    ToolNode tool = LastUnmatched(step, name);

                    if (tool == null)
                    {
                        // A result with no call of that name: shown rather than dropped, because losing an event
                        // is worse than an untidy tree.
                        tool = new ToolNode() { Name = name };

                        step.Tools.Add(tool);
                    }

                    tool.ResultState = state;
                    tool.ResultMessage = ev.Message ?? string.Empty;
                    tool.ResultOk = ev.Success;
                    tool.HasResult = true;

                    continue;
                }

                // Everything else is either the model talking about a step, or a fact about the turn.
                if (ev.Step > 0)
                {
                    TranscriptTurn turn = TurnFor(transcript, ev.Turn, ref currentTurn);
                    StepNode step = StepFor(turn, ev.Step, ref currentStep);

                    if (IsModelRole(ev.Role))
                        // ⚠️ The stored log puts the model's words in `state`; the live stream puts them in
                        // `message` and leaves the label in `state`. Preferring the message when there is one
                        // makes the same normaliser serve both, which is the whole point of this class.
                        step.Model.Add(StripLabel(string.IsNullOrWhiteSpace(ev.Message) ? state : ev.Message));
                    else
                        step.Notes.Add(state);

                    continue;
                }

                TranscriptTurn lineTurn = TurnFor(transcript, ev.Turn, ref currentTurn);

                ThreadLine line = new ThreadLine()
                {
                    Role = ev.Role ?? string.Empty,
                    Text = string.IsNullOrWhiteSpace(ev.Message) ? state : ev.Message,
                    Success = ev.Success
                };

                // ⚠️ Order matters WITHIN the turn: the prompt and startup lines arrive before the first step,
                // and the ending summary/token lines after the last, so "before" versus "after" is decided by
                // whether THIS turn has a step yet — not by the state text and not by the thread as a whole.
                if (lineTurn.Steps.Count > 0)
                    lineTurn.After.Add(line);
                else
                    lineTurn.Before.Add(line);
            }

            return transcript;
        }

        /// <summary>
        /// The turn a step or thread-level event belongs to, creating the turn on first sight. Events that do not
        /// name a turn (legacy sessions and live streams) share one implicit turn, so they still read in order.
        /// </summary>
        static TranscriptTurn TurnFor(Transcript transcript, int turn, ref TranscriptTurn current)
        {
            if (current != null && current.Turn == turn)
                return current;

            foreach (TranscriptTurn existing in transcript.Turns)
            {
                if (existing.Turn == turn)
                {
                    current = existing;

                    return existing;
                }
            }

            current = new TranscriptTurn() { Turn = turn };

            transcript.Turns.Add(current);

            return current;
        }

        /// <summary>
        /// The node for one step OF ONE TURN.
        ///
        /// ⚠️ KEYED BY (turn, step), NOT STEP ALONE. Step numbers restart at 1 on every run, and continuing a
        /// thread starts a new run — so matching on the number alone merged turn 2's steps into turn 1's, and a
        /// continued thread looked like it had overwritten the earlier one. A turn of 0 (a live stream that
        /// cannot name its turn) still matches by number, which is right for a single-run view.
        /// </summary>
        static StepNode StepFor(TranscriptTurn turn, int step, ref StepNode current)
        {
            if (current != null && current.Step == step && current.Turn == turn.Turn)
                return current;

            foreach (StepNode existing in turn.Steps)
            {
                if (existing.Step == step)
                {
                    current = existing;

                    return existing;
                }
            }

            current = new StepNode() { Step = step, Turn = turn.Turn };

            turn.Steps.Add(current);

            return current;
        }

        /// <summary>The call in this step still waiting for a result, by tool name.</summary>
        static ToolNode LastUnmatched(StepNode step, string name)
        {
            for (int i = step.Tools.Count - 1; i >= 0; i--)
            {
                ToolNode tool = step.Tools[i];

                if (tool.HasResult)
                    continue;

                if (string.Equals(tool.Name, name, StringComparison.OrdinalIgnoreCase))
                    return tool;
            }

            return null;
        }

        /// <summary>Result of tool 'NAME': exit 0 — … → NAME. Knows the native prefixes beside the text one.</summary>
        public static string ToolNameFromResult(string toolName, string state)
        {
            if (!string.IsNullOrWhiteSpace(toolName))
                return toolName.Trim();

            if (state == null)
                return string.Empty;

            foreach (string prefix in new[] { RESULT_PREFIX, NATIVE_RESULT_PREFIX, NATIVE_REFUSAL_PREFIX })
            {
                if (!state.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                int start = prefix.Length;
                int end = state.IndexOf('\'', start);

                return (end < 0 ? state.Substring(start) : state.Substring(start, end - start)).Trim();
            }

            return string.Empty;
        }

        /// <summary>
        /// Lift the tool call's JSON out of what the event carries.
        ///
        /// ⚠️ Two shapes arrive here, and both must produce a call's JSON rather than prose:
        ///   * the TEXT convention (old sessions): the model wrote its call inside a sentence, so the JSON is
        ///     found by scanning for the <c>{"name"</c> that starts the old contract, brace-balanced because
        ///     arguments nest;
        ///   * the NATIVE channel (2026-10-09 on): the event's message IS the arguments object and nothing else,
        ///     e.g. <c>{"cmd":"ls /tmp"}</c>, which carries no "name" key at all — the scan above finds nothing
        ///     and the raw JSON would be shown as prose.
        /// </summary>
        public static void SplitToolJson(string message, out string prose, out string json)
        {
            prose = message ?? string.Empty;
            json = string.Empty;

            if (string.IsNullOrEmpty(prose))
                return;

            int start = prose.IndexOf("{\"name\"", StringComparison.Ordinal);

            if (start < 0)
            {
                // The native shape: the whole message is the arguments object.
                string whole = prose.Trim();

                if (whole.StartsWith("{", StringComparison.Ordinal) && Parses(whole))
                {
                    json = whole;
                    prose = string.Empty;
                }

                return;
            }

            int depth = 0;
            bool inString = false;
            bool escaped = false;

            for (int i = start; i < prose.Length; i++)
            {
                char c = prose[i];

                if (inString)
                {
                    if (escaped)
                        escaped = false;
                    else if (c == '\\')
                        escaped = true;
                    else if (c == '"')
                        inString = false;

                    continue;
                }

                if (c == '"')
                    inString = true;
                else if (c == '{')
                    depth++;
                else if (c == '}')
                {
                    depth--;

                    if (depth == 0)
                    {
                        json = prose.Substring(start, i - start + 1);
                        prose = (prose.Substring(0, start) + prose.Substring(i + 1)).Trim();

                        return;
                    }
                }
            }
        }

        static bool IsModelRole(string role)
        {
            return string.Equals(role, "agent", StringComparison.OrdinalIgnoreCase)
                || string.Equals(role, "plan", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Whether the text parses as JSON at all — how a native arguments object is told from prose.</summary>
        static bool Parses(string text)
        {
            try
            {
                using (System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(text))
                    return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Pretty-print a tool call's arguments for display, or hand back the raw JSON if it will not parse.</summary>
        public static string PrettyJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return string.Empty;

            try
            {
                using (System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(json))
                    return System.Text.Json.JsonSerializer.Serialize(doc,
                        new System.Text.Json.JsonSerializerOptions() { WriteIndented = true });
            }
            catch
            {
                // A model that emitted almost-JSON still gets shown what it emitted.
                return json;
            }
        }
    }
}