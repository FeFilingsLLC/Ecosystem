using System;
using System.Collections.Generic;

namespace ES.Central.Ui
{
    /// <summary>
    /// What an event IS, straight from the engine. <see cref="Unspecified"/> means "work it out from the wording
    /// of the state line" — every event recorded before the field existed.
    ///
    /// ⚠️ A copy of the engine's enum, not the protobuf one: a page that renders a transcript has no business
    /// holding a message type, and the host maps between them in one place.
    /// </summary>
    public enum EventKind
    {
        Unspecified,
        Prompt,
        System,
        Agent,
        Plan,
        ToolCall,
        ToolResult,
        ToolRefusal
    }

    /// <summary>
    /// The engine's enum values line up one-for-one with <see cref="EventKind"/>, so the host (and any page still
    /// in a host) converts by value rather than by name.
    /// </summary>
    public static class EventKinds
    {
        public static EventKind FromEngine(int value) => (EventKind)value;
    }

    /// <summary>
    /// Which ceiling ended a capped run. A copy of the engine's enum, for the same reason as
    /// <see cref="EventKind"/>: the wording lives with the display, the value comes from the service.
    /// </summary>
    public enum RunCap
    {
        None,
        RunSteps,
        ThreadSteps,
        Deadline,
        WallCap,
        EmptyTurns,
        ConsecutiveFailures,
        RepeatedTurns
    }

    /// <summary>One row in the session list.</summary>
    public sealed record SessionRow(string Id, string AgentId, string AgentName, DateTime? Started, DateTime? Ended,
                                    string State, string Title, int EventCount, string LastMessage,
                                    IReadOnlyList<string> Tags, int Turns, RunCap RunCap);

    /// <summary>
    /// One attached file, as a REFERENCE: the engine owns the bytes, the type and the size.
    ///
    /// ⚠️ <see cref="Type"/> and <see cref="Sha256"/> are carried even though no page shows them, because an
    /// agent's system prompt may already carry attachments and a save that dropped a field would drop the
    /// reference's identity with it — the same rule as every other mutable DTO in this library.
    /// </summary>
    public sealed record PromptPart(string Path, string Mime, long Size,
                                    string Type = null, string Sha256 = null);

    /// <summary>The prompt that started a thread, with whatever files it carried.</summary>
    public sealed class SessionPrompt
    {
        public string Text { get; set; } = string.Empty;
        public List<PromptPart> Parts { get; set; } = new();
    }

    /// <summary>A session in full: its header, its tags, and its events in the order the engine stored them.</summary>
    public sealed class SessionDetail
    {
        public string Id { get; set; } = string.Empty;
        public string AgentId { get; set; } = string.Empty;
        public string AgentName { get; set; } = string.Empty;
        public DateTime? Started { get; set; }
        public DateTime? Ended { get; set; }
        public string State { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string LastMessage { get; set; } = string.Empty;
        public int Turns { get; set; }
        public SessionPrompt OriginalPrompt { get; set; }

        /// <summary>Tokens the run spent, and the ceiling it was given. 0 when the engine did not report them.</summary>
        public int PromptTokens { get; set; }
        public int CachedTokens { get; set; }
        public RunCap RunCap { get; set; }
        public List<string> Tags { get; set; } = new();
        public List<TranscriptEvent> Events { get; set; } = new();
    }

    /// <summary>
    /// An agent, as the session page's picker needs it. <see cref="ConnectionId"/> is the LLM proxy connection
    /// the agent's runs use — the session record names the agent but not its model, and the attach picker needs
    /// the model to tell a person whether their file stays on the estate.
    /// </summary>
    public sealed record AgentRow(string Id, string Name, string Description, string ConnectionId);

    /// <summary>One update from a live run. The page renders these as they arrive.</summary>
    public sealed record RunUpdate(int Step, EventKind Kind, string State, string Message,
                                   string ToolName, bool Success)
    {
        /// <summary>
        /// The engine's operation id for this run — which is also the SESSION id, so the log of the thread can
        /// be opened while it is still running, and StopOperation addresses the run rather than this browser's
        /// view of it. Progress carries it; a host that cannot name one leaves it empty.
        /// </summary>
        public string OperationId { get; init; } = string.Empty;
    }

    /// <summary>A tag and how many sessions carry it.</summary>
    public sealed record TagCountRow(string Tag, int Count);

    /// <summary>The outcome of a session write. A refusal is a result, not an exception.</summary>
    public sealed record SessionOpResult(bool Ok, string Message);
}
