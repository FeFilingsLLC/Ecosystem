using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ES.Central.Ui
{
    /// <summary>
    /// The project board's surface, as a page sees it.
    ///
    /// ⚠️ MIRRORS BoardApi ONE-FOR-ONE, ON PURPOSE. The board's REST client already encodes three rules that a
    /// page must not re-implement — every mutation carries `X-Board-Request: 1` and an `If-Match` version, every
    /// write names its actor, and a refusal comes back as the service's own sentence. Copying that shape into
    /// this interface means a page can be moved without being rewritten, and the rules stay in one place in
    /// each host.
    ///
    /// A refusal is an exception here (unlike the file surface, which returns a result): the board's messages
    /// are sentences meant for a human, and the page already renders the exception's first line.
    /// </summary>
    public interface IBoardHost : IDisposable
    {
        // ---- boards ----
        Task<List<BoardRow>> ListBoardsAsync(bool includeArchived = false);
        Task<BoardRow> CreateBoardAsync(string slug, string name, string description);
        Task UpdateBoardAsync(BoardRow board, string name, string description);
        Task SetBoardArchivedAsync(BoardRow board, bool archived);

        // ---- permanent removal ---------------------------------------------------------------------
        // ⚠️ Archive is the reversible verb above; these three cannot be undone. Each carries a `confirm`
        // that NAMES the target — the service refuses anything else, so a mis-click that only says "yes"
        // cannot lose a board. The page asks the person to type the name for the same reason.
        Task DeleteBoardAsync(BoardRow board, string confirm);
        Task DeleteColumnAsync(ColumnRow column, string confirm);
        Task DeleteCardAsync(CardRow card, string confirm);

        // ---- columns ----
        Task<List<ColumnRow>> ListColumnsAsync(string slug, bool includeArchived = false);
        Task CreateColumnAsync(string slug, string name);
        Task RenameColumnAsync(ColumnRow column, string name);
        Task MoveColumnAsync(ColumnRow column, long position);
        Task SetColumnArchivedAsync(ColumnRow column, bool archived);

        // ---- cards ----
        Task<List<CardRow>> ListCardsAsync(string slug, bool includeArchived = false,
                                           long? columnId = null, string assignedAgentId = null,
                                           long? categoryId = null, bool? overdue = null);
        Task<Dictionary<long, List<long>>> CategoryMapAsync(string slug);
        Task<List<CategoryRow>> ListCategoriesAsync(string slug, bool includeArchived = false);
        Task<CategoryRow> CreateCategoryAsync(string slug, string name, string colour);
        Task UpdateCategoryAsync(CategoryRow category, string name, string colour);
        Task SetCategoryArchivedAsync(CategoryRow category, bool archived);
        Task<CardRow> CreateCardAsync(string slug, long columnId, string title, string description,
                                      string dueDate, string engineId, string agentId, string tier,
                                      IEnumerable<long> categoryIds);
        Task UpdateCardAsync(CardRow card, string title, string description, string dueDate,
                             string engineId, string agentId, string tier, IEnumerable<long> categoryIds);

        // ---- tiers: which class of work each agent may do -------------------------------------------
        // ⚠️ A tier is a policy, not a preference: a labelled card is REFUSED when it names an agent outside
        // its tier, and a tier with nobody mapped refuses rather than widening to "any agent".
        Task<Dictionary<string, List<TierEntryRow>>> GetTiersAsync();

        /// <summary>Replace the whole map. The board validates tier names and agent ids before saving.</summary>
        Task<Dictionary<string, List<TierEntryRow>>> SaveTiersAsync(Dictionary<string, List<TierEntryRow>> tiers);
        Task MoveCardAsync(CardRow card, long columnId, long? position);
        Task SetCardArchivedAsync(CardRow card, bool archived);
        Task<CardView> GetCardAsync(long id);

        // ---- a card's trail ----
        Task AddNoteAsync(long cardId, string text);
        Task AddLinkAsync(long cardId, string kind, string target);
        Task ArchiveLinkAsync(long linkId);
        Task UploadAttachmentAsync(long cardId, string filename, byte[] bytes, string mime);
        Task ArchiveAttachmentAsync(long attachmentId);
        Task<(byte[] Bytes, string Mime, string Name)> DownloadAttachmentAsync(long attachmentId);

        // ---- engines, agents and burn-down ----
        Task<List<BoardEngineRow>> ListEnginesAsync();

        // ---- the board's engine directory -----------------------------------------------------------
        // ⚠️ Adding an engine is connection configuration, not board content: it goes to the board's own
        // engines.json and is read by the board on every call, so no restart is involved. `default` is the
        // engine the service started against and is neither editable nor removable here.
        Task<BoardEngineRow> AddEngineAsync(string id, string label, string host, int port);
        Task<BoardEngineRow> EditEngineAsync(string id, string label, string host, int port, bool enabled);
        Task RemoveEngineAsync(string id);

        /// <summary>What each agent on that engine IS — description, model, tools, skills, live cards.</summary>
        Task<List<AgentFactRow>> ListAgentFactsAsync(string engineId = null);

        /// <summary>The "test" button: that engine's live roster, or the refusal in words.</summary>
        Task<(bool Ok, List<string> Agents, string Error)> ProbeEngineAsync(string id);

        /// <summary>The board's assignable agents on ONE engine — that engine's roster minus its allow-list.</summary>
        Task<(bool Available, List<string> Agents, bool Restricted)> ListAssignableAsync(string slug, string engineId = null);

        Task<(bool Available, List<string> Agents)> ListAgentsAsync();
        Task<(string ThreadId, string Agent, string Mode)> LaunchAsync(long cardId, string mode, string agentId);
        Task<(long Id, string State)> StartBurnAsync(string slug, string orchestratorAgentId, string engineId,
                                                     IEnumerable<long> pendingColumns,
                                                     IEnumerable<long> doneColumns,
                                                     long? blockedColumn);
        Task<(bool Active, BurnRow Burn, long Pending)> GetBurnAsync(string slug);
        Task StopBurnAsync(long burnId);
    }
}
