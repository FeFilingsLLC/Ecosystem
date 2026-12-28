using System.Collections.Generic;

namespace ES.Central.Ui
{
    // ---------------------------------------------------------------- the board's rows, as the service states them

    public sealed record BoardRow(long Id, string Slug, string Name, string Description, int Version, bool Archived);
    public sealed record ColumnRow(long Id, long BoardId, string Name, long Position, int Version, bool Archived);
    public sealed record CardRow(long Id, long BoardId, long ColumnId, string Title, string Description,
                                 string DueDate, string EngineId, string AssignedAgentId, long Position, int Version,
                                 bool Archived, string Tier);
    /// <summary>
    /// What an agent IS, as the board now reports it. ⚠️ The tier panel is the one place a person decides
    /// which model may do which class of work, so the model has to be on the row beside the id.
    /// </summary>
    public sealed record AgentFactRow(string Id, string Name, string Description, string Model, string Proxy,
                                      int Tools, int Skills, int LiveCards);

    /// <summary>
    /// One (engine, agent) pair in a tier. ⚠️ An agent id is scoped to its engine: two engines can both run a
    /// `software-1`, and a flat list could not tell them apart.
    /// </summary>
    public sealed record TierEntryRow(string Engine, string Agent);

    public sealed record LinkRow(long Id, string Kind, string Target, string CreatedAt);
    public sealed record EventRow(long Id, string At, string Actor, string Action, string Before, string After);
    public sealed record AttachmentRow(long Id, long CardId, string Filename, string Mime, long Size,
                                       string UploadedBy, string UploadedAt, bool Archived);
    public sealed record CardView(CardRow Card, List<long> CategoryIds, List<LinkRow> Links,
                                    List<AttachmentRow> Attachments, List<EventRow> Events);
    public sealed record BurnRow(long Id, string State, string OrchestratorAgentId, long? CurrentCardId,
                                 int Started, int Completed, int Failed, string LastReason);

    /// <summary>An engine the board may call, as the console shows it.</summary>
    public sealed record BoardEngineRow(string Id, string Label, string Endpoint, bool IsDefault, bool Enabled);

    /// <summary>Version and archive state are part of the row: every category write states the version it read.</summary>
    public sealed record CategoryRow(long Id, string Name, string Colour, int Version, bool Archived);
}
