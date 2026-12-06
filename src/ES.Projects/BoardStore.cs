using SQLite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ES.Projects
{
    /// <summary>
    /// The board's records, and the ONE place its rules live.
    ///
    /// Every caller — the UI, an engine agent's skill script, a routine's `Http` handler — goes through
    /// these methods, so a rule written here cannot be walked around by a caller that forgets it. The two
    /// rules that matter most:
    ///
    ///   * **ARCHIVE only, and nothing that would orphan a card is archived** (the owner's decision 6). A
    ///     BOARD archives with its columns and cards (containment, reversible); a COLUMN holding cards and
    ///     a CATEGORY still assigned are REFUSED, naming what is in the way.
    ///   * **Every mutation is an event.** The audit is append-only and records the actor and whether the
    ///     write arrived through the LAN or the public edge (`arrived_via`) — a card assigned to an agent
    ///     is an instruction that agent acts on, so an internet-arrived one has to be knowable as such.
    ///
    /// Optimistic concurrency: every mutable record carries a `Version`, and an update must state the
    /// version it read. A stale write is refused rather than silently clobbering another actor's move —
    /// which matters because an agent retries.
    /// </summary>
    public sealed partial class BoardStore : IDisposable
    {
        #region Rows

        [Table("Board")]
        public sealed class Board
        {
            [PrimaryKey, AutoIncrement] public long Id { get; set; }
            [Indexed(Unique = true)] public string Slug { get; set; }
            public string Name { get; set; }
            public string Description { get; set; }
            public string CreatedAt { get; set; }
            public string ArchivedAt { get; set; }
            public int Version { get; set; }
        }

        [Table("BoardColumn")]
        public sealed class Column
        {
            [PrimaryKey, AutoIncrement] public long Id { get; set; }
            [Indexed] public long BoardId { get; set; }
            public string Name { get; set; }
            public int Position { get; set; }
            public string ArchivedAt { get; set; }
            public int Version { get; set; }
        }

        [Table("Category")]
        public sealed class Category
        {
            [PrimaryKey, AutoIncrement] public long Id { get; set; }
            [Indexed] public long BoardId { get; set; }
            public string Name { get; set; }
            public string Colour { get; set; }
            public string ArchivedAt { get; set; }
            public int Version { get; set; }
        }

        [Table("Card")]
        public sealed class Card
        {
            [PrimaryKey, AutoIncrement] public long Id { get; set; }
            [Indexed] public long BoardId { get; set; }
            [Indexed] public long ColumnId { get; set; }
            public string Title { get; set; }
            public string Description { get; set; }
            public string DueDate { get; set; }
            public string AssignedAgentId { get; set; }

            /// <summary>
            /// Which engine this card's agent lives on. Null means the engine the service was started with —
            /// the meaning every card written before this column existed must keep.
            /// </summary>
            public string EngineId { get; set; }

            /// <summary>
            /// How hard this card is to get right — mechanical, standard or design (see <see cref="TierRules"/>).
            /// Null means "not labelled", and an unlabelled card goes exactly where it went before tiers
            /// existed: its assignee, else the burn's orchestrator.
            /// </summary>
            public string Tier { get; set; }

            public int Position { get; set; }
            public string CreatedAt { get; set; }
            public string UpdatedAt { get; set; }
            public string ArchivedAt { get; set; }
            public int Version { get; set; }
        }

        [Table("CardCategory")]
        public sealed class CardCategory
        {
            [PrimaryKey, AutoIncrement] public long Id { get; set; }
            [Indexed("IX_CardCategory", 1, Unique = true)] public long CardId { get; set; }
            [Indexed("IX_CardCategory", 2, Unique = true)] public long CategoryId { get; set; }
        }

        /// <summary>
        /// One agent a board MAY assign on one engine. An empty set for a board+engine means "any agent
        /// that engine has" — the behaviour every board had before this table existed, so an upgrade does
        /// not silently unassign anything or lock a board down.
        ///
        /// ⚠️ The agent id alone is ambiguous across engines: two engines can both have `software-1` and
        /// they are different agents. That is why the engine id is part of the key, not a note.
        /// </summary>
        [Table("BoardAgent")]
        public sealed class BoardAgent
        {
            [PrimaryKey, AutoIncrement] public long Id { get; set; }
            [Indexed("IX_BoardAgent", 1, Unique = true)] public long BoardId { get; set; }
            [Indexed("IX_BoardAgent", 2, Unique = true)] public string EngineId { get; set; }
            [Indexed("IX_BoardAgent", 3, Unique = true)] public string AgentId { get; set; }
        }

        [Table("Link")]
        public sealed class Link
        {
            [PrimaryKey, AutoIncrement] public long Id { get; set; }
            [Indexed] public long CardId { get; set; }
            public string Kind { get; set; }
            public string Target { get; set; }
            public string CreatedAt { get; set; }
            public string ArchivedAt { get; set; }
        }

        [Table("BoardEvent")]
        public sealed class Event
        {
            [PrimaryKey, AutoIncrement] public long Id { get; set; }
            [Indexed] public long? BoardId { get; set; }
            [Indexed] public long? CardId { get; set; }
            public string At { get; set; }
            public string Actor { get; set; }
            public string Action { get; set; }
            public string Before { get; set; }
            public string After { get; set; }
            public string ArrivedVia { get; set; }
        }

        [Table("Idempotency")]
        public sealed class Idempotency
        {
            [PrimaryKey] public string Key { get; set; }
            public long CardId { get; set; }
            public string CreatedAt { get; set; }
        }

        /// <summary>
        /// An attached file. The BYTES are not here and never will be: this row carries a filename, a
        /// sniffed mime, a size, a sha256 and a stored path. A model reading a card gets a reference it
        /// can hand to the engine, not a wall of base64 — which is the whole point of the design.
        /// </summary>
        [Table("Attachment")]
        public sealed class Attachment
        {
            [PrimaryKey, AutoIncrement] public long Id { get; set; }
            [Indexed] public long CardId { get; set; }
            public string Filename { get; set; }
            public string Mime { get; set; }
            public long Size { get; set; }
            public string Sha256 { get; set; }
            public string StoredPath { get; set; }
            public string UploadedBy { get; set; }
            public string UploadedAt { get; set; }
            public string ArchivedAt { get; set; }
        }

        #endregion

        #region Refusal

        /// <summary>
        /// A rule said no, with a sentence a caller can act on — which matters because the caller is
        /// often a model. 404 for a thing that is not there, 409 for a conflict (a stale version, a
        /// name already taken, a column that still holds cards), 400 for a malformed request.
        /// </summary>
        public sealed class Refusal : Exception
        {
            public int Status { get; }

            public Refusal(int status, string message) : base(message) { Status = status; }

            public static Refusal NotFound(string what) => new Refusal(404, what);
            public static Refusal Conflict(string why) => new Refusal(409, why);
            public static Refusal Bad(string why) => new Refusal(400, why);
        }

        #endregion

        readonly SQLiteConnection _db;
        readonly string _attachmentRoot;
        readonly object _sync = new object();

        /// <summary>The most one attached file may weigh — 24 MiB, the owner's decision.</summary>
        public const int MaxAttachmentBytes = 24 * 1024 * 1024;

        public BoardStore(string path, string attachmentRoot = null)
        {
            _attachmentRoot = attachmentRoot
                              ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), "attachments");

            Directory.CreateDirectory(_attachmentRoot);

            _db = new SQLiteConnection(path);

            // WAL: a reader (a UI poll) must not block a writer (an agent's move), and a crash must not
            // leave a half-written record. Chosen deliberately, not by default. (The pragma answers with
            // the mode it settled on, so it is read as a scalar rather than executed as a statement.)
            _db.ExecuteScalar<string>("PRAGMA journal_mode=WAL;");
            _db.Execute("PRAGMA foreign_keys=ON;");

            _db.CreateTable<Board>();
            _db.CreateTable<Column>();
            _db.CreateTable<Category>();
            _db.CreateTable<Card>();
            _db.CreateTable<CardCategory>();
            _db.CreateTable<BoardAgent>();
            _db.CreateTable<Link>();
            _db.CreateTable<Event>();
            _db.CreateTable<Idempotency>();
            _db.CreateTable<Attachment>();

            // A burn-down is board state and lives beside the cards (see BoardStore.Burn.cs).
            _db.CreateTable<Burn>();
        }

        public void Dispose() => _db?.Dispose();

        #region Boards

        public List<Board> ListBoards(bool includeArchived = false) => Lock(() =>
            _db.Table<Board>()
               .Where(b => includeArchived || b.ArchivedAt == null)
               .ToList()
               .OrderBy(b => b.Name)
               .ToList());

        public Board GetBoard(string slug) => Lock(() =>
            _db.Table<Board>().FirstOrDefault(b => b.Slug == slug));

        public Board RequireBoard(long id) =>
            Lock(() => _db.Find<Board>(id)) ?? throw Refusal.NotFound($"no board with id {id}");

        public Board CreateBoard(string slug, string name, string description, string actor, string via) => Lock(() =>
        {
            slug = Normalize(slug, "slug");
            name = Normalize(name, "name");

            if (_db.Table<Board>().Any(b => b.Slug == slug))
                throw Refusal.Conflict($"a board with the slug [{slug}] already exists");

            Board board = new Board
            {
                Slug = slug,
                Name = name,
                Description = description ?? string.Empty,
                CreatedAt = Now(),
                Version = 1
            };

            _db.Insert(board);
            Append(board.Id, null, actor, "board.create", null, Json(board), via);

            return board;
        });

        public Board UpdateBoard(long id, string name, string description, int expectedVersion,
                                 string actor, string via) => Lock(() =>
        {
            Board board = _db.Find<Board>(id) ?? throw Refusal.NotFound($"no board with id {id}");

            RequireVersion(board.Version, expectedVersion, $"board [{board.Slug}]");

            string before = Json(board);

            board.Name = Normalize(name, "name");
            board.Description = description ?? string.Empty;
            board.Version++;

            _db.Update(board);
            Append(board.Id, null, actor, "board.update", before, Json(board), via);

            return board;
        });

        /// <summary>
        /// Archive a board — WITH its columns and cards. Containment is not orphaning: the cards stay
        /// inside a board that is itself archived, and the whole thing is one restore away.
        /// </summary>
        public Board ArchiveBoard(long id, int expectedVersion, string actor, string via) => Lock(() =>
        {
            Board board = _db.Find<Board>(id) ?? throw Refusal.NotFound($"no board with id {id}");

            RequireVersion(board.Version, expectedVersion, $"board [{board.Slug}]");

            if (board.ArchivedAt != null)
                throw Refusal.Conflict($"board [{board.Slug}] is already archived");

            string at = Now();

            board.ArchivedAt = at;
            board.Version++;
            _db.Update(board);

            foreach (Column column in _db.Table<Column>().Where(c => c.BoardId == id).ToList())
            {
                column.ArchivedAt = at;
                column.Version++;
                _db.Update(column);
            }

            foreach (Card card in _db.Table<Card>().Where(c => c.BoardId == id).ToList())
            {
                card.ArchivedAt = at;
                card.Version++;
                _db.Update(card);
            }

            Append(board.Id, null, actor, "board.archive", null,
                  $"archived with {(from c in _db.Table<Column>() where c.BoardId == id select c.Id).Count()} columns",
                  via);

            return board;
        });

        public Board RestoreBoard(long id, int expectedVersion, string actor, string via) => Lock(() =>
        {
            Board board = _db.Find<Board>(id) ?? throw Refusal.NotFound($"no board with id {id}");

            RequireVersion(board.Version, expectedVersion, $"board [{board.Slug}]");

            if (board.ArchivedAt == null)
                throw Refusal.Conflict($"board [{board.Slug}] is not archived");

            board.ArchivedAt = null;
            board.Version++;
            _db.Update(board);

            foreach (Column column in _db.Table<Column>().Where(c => c.BoardId == id).ToList())
            {
                column.ArchivedAt = null;
                column.Version++;
                _db.Update(column);
            }

            foreach (Card card in _db.Table<Card>().Where(c => c.BoardId == id).ToList())
            {
                card.ArchivedAt = null;
                card.Version++;
                _db.Update(card);
            }

            Append(board.Id, null, actor, "board.restore", null, null, via);

            return board;
        });

        #endregion

        #region Columns

        public List<Column> ListColumns(long boardId, bool includeArchived = false) => Lock(() =>
            _db.Table<Column>()
               .Where(c => c.BoardId == boardId && (includeArchived || c.ArchivedAt == null))
               .ToList()
               .OrderBy(c => c.Position).ThenBy(c => c.Id)
               .ToList());

        public Column CreateColumn(long boardId, string name, string actor, string via) => Lock(() =>
        {
            Board board = _db.Find<Board>(boardId) ?? throw Refusal.NotFound($"no board with id {boardId}");

            RequireLive(board.ArchivedAt, $"board [{board.Slug}]");

            name = Normalize(name, "name");

            if (_db.Table<Column>().Any(c => c.BoardId == boardId && c.ArchivedAt == null && c.Name == name))
                throw Refusal.Conflict($"board [{board.Slug}] already has a column named [{name}]");

            int next = _db.Table<Column>().Where(c => c.BoardId == boardId).ToList().Count == 0
                ? 0
                : _db.Table<Column>().Where(c => c.BoardId == boardId).ToList().Max(c => c.Position) + 1;

            Column column = new Column { BoardId = boardId, Name = name, Position = next, Version = 1 };

            _db.Insert(column);
            Append(boardId, null, actor, "column.create", null, Json(column), via);

            return column;
        });

        public Column UpdateColumn(long id, string name, int expectedVersion, string actor, string via) => Lock(() =>
        {
            Column column = _db.Find<Column>(id) ?? throw Refusal.NotFound($"no column with id {id}");

            RequireVersion(column.Version, expectedVersion, $"column [{column.Name}]");

            string before = Json(column);
            column.Name = Normalize(name, "name");
            column.Version++;

            _db.Update(column);
            Append(column.BoardId, null, actor, "column.update", before, Json(column), via);

            return column;
        });

        public Column MoveColumn(long id, int position, int expectedVersion, string actor, string via) => Lock(() =>
        {
            Column column = _db.Find<Column>(id) ?? throw Refusal.NotFound($"no column with id {id}");

            RequireVersion(column.Version, expectedVersion, $"column [{column.Name}]");

            column.Position = position;
            column.Version++;
            _db.Update(column);

            NormalizeColumnPositions(column.BoardId);
            Append(column.BoardId, null, actor, "column.move", null, $"position {position}", via);

            return _db.Find<Column>(id);
        });

        /// <summary>
        /// Remove a column — REFUSED while it still holds cards (owner's decision 4), and the refusal
        /// names them, because "no" alone tells an operator nothing they can act on.
        /// </summary>
        public Column ArchiveColumn(long id, int expectedVersion, string actor, string via) => Lock(() =>
        {
            Column column = _db.Find<Column>(id) ?? throw Refusal.NotFound($"no column with id {id}");

            RequireVersion(column.Version, expectedVersion, $"column [{column.Name}]");

            if (column.ArchivedAt != null)
                throw Refusal.Conflict($"column [{column.Name}] is already archived");

            List<Card> held = _db.Table<Card>()
                                 .Where(c => c.ColumnId == id && c.ArchivedAt == null)
                                 .ToList();

            if (held.Count > 0)
            {
                string names = string.Join(", ", held.Take(5).Select(c => $"[{c.Title}]"));
                string more = held.Count > 5 ? $" and {held.Count - 5} more" : string.Empty;

                throw Refusal.Conflict(
                    $"column [{column.Name}] still holds {held.Count} card(s): {names}{more}. "
                    + "Move or archive them first — removing the column would leave them with no column.");
            }

            column.ArchivedAt = Now();
            column.Version++;
            _db.Update(column);

            Append(column.BoardId, null, actor, "column.archive", null, null, via);

            return column;
        });

        public Column RestoreColumn(long id, int expectedVersion, string actor, string via) => Lock(() =>
        {
            Column column = _db.Find<Column>(id) ?? throw Refusal.NotFound($"no column with id {id}");

            RequireVersion(column.Version, expectedVersion, $"column [{column.Name}]");

            // Symmetry with RestoreBoard: restoring something that is not archived is a no-op, and a no-op
            // that reports success is how a caller learns to distrust the status code.
            if (column.ArchivedAt == null)
                throw Refusal.Conflict($"column [{column.Name}] is not archived");

            column.ArchivedAt = null;
            column.Version++;
            _db.Update(column);

            Append(column.BoardId, null, actor, "column.restore", null, null, via);

            return column;
        });

        #endregion

        #region Categories

        public List<Category> ListCategories(long boardId, bool includeArchived = false) => Lock(() =>
            _db.Table<Category>()
               .Where(c => c.BoardId == boardId && (includeArchived || c.ArchivedAt == null))
               .ToList()
               .OrderBy(c => c.Name)
               .ToList());

        public Category CreateCategory(long boardId, string name, string colour, string actor, string via) => Lock(() =>
        {
            Board board = _db.Find<Board>(boardId) ?? throw Refusal.NotFound($"no board with id {boardId}");

            RequireLive(board.ArchivedAt, $"board [{board.Slug}]");

            name = Normalize(name, "name");

            if (_db.Table<Category>().Any(c => c.BoardId == boardId && c.ArchivedAt == null && c.Name == name))
                throw Refusal.Conflict($"board [{board.Slug}] already has a category named [{name}]");

            Category category = new Category
            {
                BoardId = boardId,
                Name = name,
                Colour = colour ?? string.Empty,
                Version = 1
            };

            _db.Insert(category);
            Append(boardId, null, actor, "category.create", null, Json(category), via);

            return category;
        });

        public Category UpdateCategory(long id, string name, string colour, int expectedVersion,
                                       string actor, string via) => Lock(() =>
        {
            Category category = _db.Find<Category>(id) ?? throw Refusal.NotFound($"no category with id {id}");

            RequireVersion(category.Version, expectedVersion, $"category [{category.Name}]");

            string before = Json(category);
            category.Name = Normalize(name, "name");
            category.Colour = colour ?? string.Empty;
            category.Version++;

            _db.Update(category);
            Append(category.BoardId, null, actor, "category.update", before, Json(category), via);

            return category;
        });

        /// <summary>REFUSED while any live card carries it, naming the cards.</summary>
        public Category ArchiveCategory(long id, int expectedVersion, string actor, string via) => Lock(() =>
        {
            Category category = _db.Find<Category>(id) ?? throw Refusal.NotFound($"no category with id {id}");

            RequireVersion(category.Version, expectedVersion, $"category [{category.Name}]");

            if (category.ArchivedAt != null)
                throw Refusal.Conflict($"category [{category.Name}] is already archived");

            List<long> cardIds = (from link in _db.Table<CardCategory>()
                                  where link.CategoryId == id
                                  select link.CardId).ToList();

            List<Card> users = _db.Table<Card>()
                                  .Where(c => cardIds.Contains(c.Id) && c.ArchivedAt == null)
                                  .ToList();

            if (users.Count > 0)
            {
                string names = string.Join(", ", users.Take(5).Select(c => $"[{c.Title}]"));
                string more = users.Count > 5 ? $" and {users.Count - 5} more" : string.Empty;

                throw Refusal.Conflict(
                    $"category [{category.Name}] is on {users.Count} card(s): {names}{more}. "
                    + "Take it off them first — archiving it would lose those assignments.");
            }

            category.ArchivedAt = Now();
            category.Version++;
            _db.Update(category);

            Append(category.BoardId, null, actor, "category.archive", null, null, via);

            return category;
        });

        public Category RestoreCategory(long id, int expectedVersion, string actor, string via) => Lock(() =>
        {
            Category category = _db.Find<Category>(id) ?? throw Refusal.NotFound($"no category with id {id}");

            RequireVersion(category.Version, expectedVersion, $"category [{category.Name}]");

            if (category.ArchivedAt == null)
                throw Refusal.Conflict($"category [{category.Name}] is not archived");

            category.ArchivedAt = null;
            category.Version++;
            _db.Update(category);

            Append(category.BoardId, null, actor, "category.restore", null, null, via);

            return category;
        });

        #endregion

        #region Cards

        public List<Card> ListCards(long boardId, bool includeArchived = false,
                                    long? columnId = null, string assignedAgentId = null,
                                    long? categoryId = null, bool? overdue = null) => Lock(() =>
        {
            IEnumerable<Card> cards = _db.Table<Card>()
                                         .Where(c => c.BoardId == boardId && (includeArchived || c.ArchivedAt == null))
                                         .ToList();

            if (columnId.HasValue)
                cards = cards.Where(c => c.ColumnId == columnId.Value);

            if (!string.IsNullOrWhiteSpace(assignedAgentId))
                cards = cards.Where(c => c.AssignedAgentId == assignedAgentId);

            if (categoryId.HasValue)
            {
                List<long> withCategory = (from link in _db.Table<CardCategory>()
                                           where link.CategoryId == categoryId.Value
                                           select link.CardId).ToList();

                cards = cards.Where(c => withCategory.Contains(c.Id));
            }

            if (overdue == true)
                cards = cards.Where(c => c.DueDate != null && string.CompareOrdinal(c.DueDate, Today()) < 0);

            return cards.OrderBy(c => c.ColumnId).ThenBy(c => c.Position).ThenBy(c => c.Id).ToList();
        });

        public Card GetCard(long id) => Lock(() =>
            _db.Find<Card>(id) ?? throw Refusal.NotFound($"no card with id {id}"));

        public List<long> CategoriesOf(long cardId) => Lock(() =>
            (from link in _db.Table<CardCategory>() where link.CardId == cardId select link.CategoryId).ToList());

        /// <summary>
        /// Every card's categories for one board, in one query — the board list itself does not carry
        /// them (they live in their own table), and a request per card to draw a label is absurd.
        /// </summary>
        public Dictionary<long, List<long>> CategoryMap(long boardId) => Lock(() =>
        {
            List<long> cardIds = (from card in _db.Table<Card>() where card.BoardId == boardId select card.Id).ToList();

            return _db.Table<CardCategory>().ToList()
                      .Where(link => cardIds.Contains(link.CardId))
                      .GroupBy(link => link.CardId)
                      .ToDictionary(group => group.Key, group => group.Select(l => l.CategoryId).OrderBy(id => id).ToList());
        });

        public List<Link> LinksOf(long cardId) => Lock(() =>
            _db.Table<Link>().Where(l => l.CardId == cardId && l.ArchivedAt == null).ToList());

        public List<Event> EventsOf(long cardId) => Lock(() =>
            _db.Table<Event>().Where(e => e.CardId == cardId).ToList().OrderBy(e => e.Id).ToList());

        public List<Event> BoardEvents(long boardId, int limit) => Lock(() =>
            _db.Table<Event>().Where(e => e.BoardId == boardId).ToList()
              .OrderByDescending(e => e.Id).Take(limit).ToList());

        /// <summary>
        /// Create a card. `knownAgents` is the roster of the engine the card names, fetched by the caller:
        /// a null roster means the engine could not be asked, and an assignment is then REFUSED rather than
        /// recorded unvalidated (a card naming an agent that cannot run is a promise the board cannot keep).
        ///
        /// This overload means the engine the service was started with — every caller written before cards
        /// could name an engine keeps meaning exactly that.
        /// </summary>
        public Card CreateCard(long boardId, long columnId, string title, string description,
                               string dueDate, string assignedAgentId, IEnumerable<long> categoryIds,
                               string idempotencyKey, IReadOnlyCollection<string> knownAgents,
                               string actor, string via) =>
            CreateCard(boardId, columnId, title, description, dueDate, null, assignedAgentId, categoryIds,
                       idempotencyKey, knownAgents, actor, via);

        public Card CreateCard(long boardId, long columnId, string title, string description,
                               string dueDate, string engineId, string assignedAgentId, IEnumerable<long> categoryIds,
                               string idempotencyKey, IReadOnlyCollection<string> knownAgents,
                               string actor, string via) =>
            CreateCard(boardId, columnId, title, description, dueDate, engineId, assignedAgentId, null,
                       categoryIds, idempotencyKey, knownAgents, actor, via);

        public Card CreateCard(long boardId, long columnId, string title, string description,
                               string dueDate, string engineId, string assignedAgentId, string tier,
                               IEnumerable<long> categoryIds, string idempotencyKey,
                               IReadOnlyCollection<string> knownAgents, string actor, string via) => Lock(() =>
        {
            Board board = _db.Find<Board>(boardId) ?? throw Refusal.NotFound($"no board with id {boardId}");

            RequireLive(board.ArchivedAt, $"board [{board.Slug}]");

            Column column = _db.Find<Column>(columnId) ?? throw Refusal.NotFound($"no column with id {columnId}");

            if (column.BoardId != boardId)
                throw Refusal.Bad($"column [{column.Name}] is not on board [{board.Slug}]");

            RequireLive(column.ArchivedAt, $"column [{column.Name}]");

            title = Normalize(title, "title");

            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                Idempotency seen = _db.Find<Idempotency>(idempotencyKey);

                if (seen != null)
                    return _db.Find<Card>(seen.CardId);
            }

            RequireAssignable(boardId, engineId, assignedAgentId, knownAgents);

            string normalizedTier = TierRules.Normalize(tier);

            int next = _db.Table<Card>().Where(c => c.ColumnId == columnId).ToList().Count == 0
                ? 0
                : _db.Table<Card>().Where(c => c.ColumnId == columnId).ToList().Max(c => c.Position) + 1;

            Card card = new Card
            {
                BoardId = boardId,
                ColumnId = columnId,
                Title = title,
                Description = description ?? string.Empty,
                DueDate = Blank(dueDate),
                AssignedAgentId = Blank(assignedAgentId),
                EngineId = Blank(engineId),
                Tier = normalizedTier,
                Position = next,
                CreatedAt = Now(),
                UpdatedAt = Now(),
                Version = 1
            };

            _db.Insert(card);

            SetCardCategories(card.Id, boardId, categoryIds);

            if (!string.IsNullOrWhiteSpace(idempotencyKey))
                _db.Insert(new Idempotency { Key = idempotencyKey, CardId = card.Id, CreatedAt = Now() });

            Append(boardId, card.Id, actor, "card.create", null, Json(card), via);

            return card;
        });

        public Card UpdateCard(long id, string title, string description, string dueDate,
                               string assignedAgentId, IEnumerable<long> categoryIds, bool categoriesGiven,
                               int expectedVersion, IReadOnlyCollection<string> knownAgents,
                               string actor, string via) =>
            UpdateCard(id, title, description, dueDate, null, assignedAgentId, categoryIds, categoriesGiven,
                       expectedVersion, knownAgents, actor, via);

        public Card UpdateCard(long id, string title, string description, string dueDate,
                               string engineId, string assignedAgentId, IEnumerable<long> categoryIds,
                               bool categoriesGiven, int expectedVersion,
                               IReadOnlyCollection<string> knownAgents, string actor, string via) =>
            UpdateCard(id, title, description, dueDate, engineId, assignedAgentId, null, false, categoryIds,
                       categoriesGiven, expectedVersion, knownAgents, actor, via);

        /// <summary>
        /// `tierGiven` is separate from the value on purpose, like categoryIds: an edit that does not mention
        /// the tier must not clear a label somebody set (the console's card form sends every field, the CLI
        /// sends only what it was asked to change).
        /// </summary>
        public Card UpdateCard(long id, string title, string description, string dueDate,
                               string engineId, string assignedAgentId, string tier, bool tierGiven,
                               IEnumerable<long> categoryIds,
                               bool categoriesGiven, int expectedVersion,
                               IReadOnlyCollection<string> knownAgents, string actor, string via) => Lock(() =>
        {
            Card card = _db.Find<Card>(id) ?? throw Refusal.NotFound($"no card with id {id}");

            RequireVersion(card.Version, expectedVersion, $"card [{card.Title}]");

            RequireAssignable(card.BoardId, engineId, assignedAgentId, knownAgents);

            string before = Json(card);

            card.Title = Normalize(title, "title");
            card.Description = description ?? string.Empty;
            card.DueDate = Blank(dueDate);
            card.AssignedAgentId = Blank(assignedAgentId);
            card.EngineId = Blank(engineId);

            if (tierGiven)
                card.Tier = TierRules.Normalize(tier);

            card.UpdatedAt = Now();
            card.Version++;

            _db.Update(card);

            if (categoriesGiven)
                SetCardCategories(card.Id, card.BoardId, categoryIds);

            Append(card.BoardId, card.Id, actor, "card.update", before, Json(card), via);

            return card;
        });

        public Card MoveCard(long id, long columnId, int? position, int expectedVersion,
                             string actor, string via) => Lock(() =>
        {
            Card card = _db.Find<Card>(id) ?? throw Refusal.NotFound($"no card with id {id}");

            RequireVersion(card.Version, expectedVersion, $"card [{card.Title}]");

            Column column = _db.Find<Column>(columnId) ?? throw Refusal.NotFound($"no column with id {columnId}");

            if (column.BoardId != card.BoardId)
                throw Refusal.Bad($"column [{column.Name}] is not on this card's board");

            RequireLive(column.ArchivedAt, $"column [{column.Name}]");

            // A move that changes nothing is REFUSED, not reported as success. A 200 here would bump the
            // version and log a card.move for a card that did not move — and the bump invalidates every
            // other caller's held version, so the next person to write gets a 409 for a change that never
            // happened. "It worked" and "it did nothing" must not look the same.
            if (columnId == card.ColumnId)
            {
                bool alreadyThere = position.HasValue
                    ? position.Value == card.Position
                    : IsLastInColumn(card);

                if (alreadyThere)
                    throw Refusal.Conflict(
                        $"card [{card.Title}] is already in column [{column.Name}] at position {card.Position}; "
                        + "there is nothing to move.");
            }

            long from = card.ColumnId;

            card.ColumnId = columnId;
            card.Position = position ?? int.MaxValue / 2;
            card.UpdatedAt = Now();
            card.Version++;

            _db.Update(card);

            NormalizeCardPositions(columnId);
            Append(card.BoardId, card.Id, actor, "card.move",
                  $"column {from}", $"column {columnId}, position {card.Position}", via);

            return _db.Find<Card>(id);
        });

        public Card ArchiveCard(long id, int expectedVersion, string actor, string via) => Lock(() =>
        {
            Card card = _db.Find<Card>(id) ?? throw Refusal.NotFound($"no card with id {id}");

            RequireVersion(card.Version, expectedVersion, $"card [{card.Title}]");

            if (card.ArchivedAt != null)
                throw Refusal.Conflict($"card [{card.Title}] is already archived");

            card.ArchivedAt = Now();
            card.UpdatedAt = Now();
            card.Version++;
            _db.Update(card);

            Append(card.BoardId, card.Id, actor, "card.archive", null, null, via);

            return card;
        });

        public Card RestoreCard(long id, int expectedVersion, string actor, string via) => Lock(() =>
        {
            Card card = _db.Find<Card>(id) ?? throw Refusal.NotFound($"no card with id {id}");

            RequireVersion(card.Version, expectedVersion, $"card [{card.Title}]");

            if (card.ArchivedAt == null)
                throw Refusal.Conflict($"card [{card.Title}] is not archived");

            card.ArchivedAt = null;
            card.UpdatedAt = Now();
            card.Version++;
            _db.Update(card);

            Append(card.BoardId, card.Id, actor, "card.restore", null, null, via);

            return card;
        });

        /// <summary>
        /// A note is an EVENT, not a column on the card: the card's history already exists, is ordered and
        /// is append-only, and a second place to keep text would be a second thing to keep honest.
        /// </summary>
        public Event AddNote(long id, string text, string actor, string via) => Lock(() =>
        {
            Card card = _db.Find<Card>(id) ?? throw Refusal.NotFound($"no card with id {id}");

            return Append(card.BoardId, card.Id, actor, "card.note", null, Normalize(text, "note"), via);
        });

        #endregion

        #region Links

        public Link AddLink(long id, string kind, string target, string actor, string via) => Lock(() =>
        {
            Card card = _db.Find<Card>(id) ?? throw Refusal.NotFound($"no card with id {id}");

            kind = Normalize(kind, "kind");
            target = Normalize(target, "target");

            if (kind != "kb" && kind != "repo" && kind != "session" && kind != "url")
                throw Refusal.Bad($"link kind [{kind}] is not one of kb, repo, session, url");

            Link link = new Link { CardId = card.Id, Kind = kind, Target = target, CreatedAt = Now() };

            _db.Insert(link);
            Append(card.BoardId, card.Id, actor, "link.create", null, $"{kind}:{target}", via);

            return link;
        });

        public Link ArchiveLink(long id, string actor, string via) => Lock(() =>
        {
            Link link = _db.Find<Link>(id) ?? throw Refusal.NotFound($"no link with id {id}");

            link.ArchivedAt = Now();
            _db.Update(link);

            Append(null, link.CardId, actor, "link.archive", null, $"{link.Kind}:{link.Target}", via);

            return link;
        });

        #endregion

        #region Attachments

        public List<Attachment> AttachmentsOf(long cardId) => Lock(() =>
            _db.Table<Attachment>().Where(a => a.CardId == cardId && a.ArchivedAt == null)
              .ToList().OrderBy(a => a.Id).ToList());

        public Attachment GetAttachment(long id) => Lock(() =>
            _db.Find<Attachment>(id) ?? throw Refusal.NotFound($"no attachment with id {id}"));

        /// <summary>
        /// Take a file onto a card. The type is read from the BYTES, never from the name: a name is a
        /// claim, and the claim is the one thing an uploader fully controls. The bytes go to disk,
        /// content-addressed by sha256 (the same file twice costs one copy), and the ROW keeps a
        /// reference — so a card never carries base64, and a model never receives a file it did not
        /// ask for. That is the whole reason the design stores references.
        /// </summary>
        public Attachment AddAttachment(long cardId, string filename, byte[] bytes, string actor, string via) => Lock(() =>
        {
            Card card = _db.Find<Card>(cardId) ?? throw Refusal.NotFound($"no card with id {cardId}");

            RequireLive(card.ArchivedAt, $"card [{card.Title}]");

            if (bytes == null || bytes.Length == 0)
                throw Refusal.Bad("the file is empty; nothing was stored");

            if (bytes.Length > MaxAttachmentBytes)
                throw Refusal.Bad(
                    $"the file is {bytes.Length:N0} bytes and the cap is {MaxAttachmentBytes:N0} "
                    + $"({MaxAttachmentBytes / (1024 * 1024)} MiB). Nothing was stored.");

            string mime = SniffType(bytes);

            if (mime == null)
                throw Refusal.Bad(
                    $"those bytes are not a kind the board takes, whatever [{Sanitize(filename)}] says they are. "
                    + "Attach an image (png, jpeg, gif, webp) or a text file.");

            string sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            string relative = Path.Combine(sha.Substring(0, 2), sha + ExtensionFor(mime));
            string absolute = Path.Combine(_attachmentRoot, relative);

            Directory.CreateDirectory(Path.GetDirectoryName(absolute));

            if (!File.Exists(absolute))
                File.WriteAllBytes(absolute, bytes);

            Attachment attachment = new Attachment
            {
                CardId = cardId,
                Filename = Sanitize(filename),
                Mime = mime,
                Size = bytes.Length,
                Sha256 = sha,
                StoredPath = relative,
                UploadedBy = string.IsNullOrWhiteSpace(actor) ? "unknown" : actor,
                UploadedAt = Now()
            };

            _db.Insert(attachment);
            Append(card.BoardId, card.Id, actor, "attachment.add", null,
                   $"{attachment.Filename} — {mime}, {bytes.Length:N0} bytes, sha256 {sha.Substring(0, 12)}…", via);

            return attachment;
        });

        public byte[] ReadAttachment(long id) => Lock(() =>
        {
            Attachment attachment = _db.Find<Attachment>(id) ?? throw Refusal.NotFound($"no attachment with id {id}");
            string absolute = Path.Combine(_attachmentRoot, attachment.StoredPath);

            if (!File.Exists(absolute))
                throw Refusal.NotFound($"the bytes for attachment {id} are no longer on disk ({attachment.StoredPath})");

            return File.ReadAllBytes(absolute);
        });

        public Attachment ArchiveAttachment(long id, string actor, string via) => Lock(() =>
        {
            Attachment attachment = _db.Find<Attachment>(id) ?? throw Refusal.NotFound($"no attachment with id {id}");

            if (attachment.ArchivedAt != null)
                throw Refusal.Conflict($"[{attachment.Filename}] is already archived");

            attachment.ArchivedAt = Now();
            _db.Update(attachment);

            Append(null, attachment.CardId, actor, "attachment.archive", null, attachment.Filename, via);

            return attachment;
        });

        /// <summary>
        /// The type, read from the bytes. Deliberately small: the board takes images and text, and a
        /// short allow-list with a refusal that names the thing beats a sprawling detector that is
        /// wrong at the edges. A text file is text only if it decodes as strict UTF-8 with no NUL and
        /// no control bytes — which is also what keeps a disguised binary out.
        /// </summary>
        static string SniffType(byte[] bytes)
        {
            if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                return "image/png";

            if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
                return "image/jpeg";

            if (bytes.Length >= 6 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46
                && bytes[3] == 0x38 && (bytes[4] == 0x37 || bytes[4] == 0x39) && bytes[5] == 0x61)
                return "image/gif";

            if (bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
                && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
                return "image/webp";

            return LooksLikeText(bytes) ? "text/plain" : null;
        }

        static bool LooksLikeText(byte[] bytes)
        {
            try
            {
                new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                return false;
            }

            foreach (byte value in bytes)
            {
                if (value == 0x00 || (value < 0x20 && value != 0x09 && value != 0x0A && value != 0x0D))
                    return false;
            }

            return true;
        }

        static string ExtensionFor(string mime) => mime switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            _ => ".txt"
        };

        /// <summary>A name is only ever a label here, but it is shown, so strip anything path-ish.</summary>
        static string Sanitize(string filename)
        {
            string name = Path.GetFileName((filename ?? string.Empty).Trim());

            if (string.IsNullOrWhiteSpace(name))
                return "file";

            return name.Length > 200 ? name.Substring(0, 200) : name;
        }

        #endregion

        #region Internals

        Event Append(long? boardId, long? cardId, string actor, string action,
                    string before, string after, string via) => Lock(() =>
        {
            Event row = new Event
            {
                BoardId = boardId,
                CardId = cardId,
                At = Now(),
                Actor = string.IsNullOrWhiteSpace(actor) ? "unknown" : actor,
                Action = action,
                Before = before,
                After = after,
                ArrivedVia = via == "edge" ? "edge" : "lan"
            };

            _db.Insert(row);

            return row;
        });

        void SetCardCategories(long cardId, long boardId, IEnumerable<long> categoryIds)
        {
            _db.Execute("DELETE FROM CardCategory WHERE CardId = ?", cardId);

            if (categoryIds == null)
                return;

            foreach (long categoryId in categoryIds.Distinct())
            {
                Category category = _db.Find<Category>(categoryId)
                    ?? throw Refusal.NotFound($"no category with id {categoryId}");

                if (category.BoardId != boardId)
                    throw Refusal.Bad($"category [{category.Name}] is not on this card's board");

                _db.Insert(new CardCategory { CardId = cardId, CategoryId = categoryId });
            }
        }

        void NormalizeColumnPositions(long boardId)
        {
            List<Column> columns = _db.Table<Column>().Where(c => c.BoardId == boardId).ToList()
                                       .OrderBy(c => c.Position).ThenBy(c => c.Id).ToList();

            for (int i = 0; i < columns.Count; i++)
            {
                if (columns[i].Position == i)
                    continue;

                columns[i].Position = i;
                _db.Update(columns[i]);
            }
        }

        void NormalizeCardPositions(long columnId)
        {
            List<Card> cards = _db.Table<Card>().Where(c => c.ColumnId == columnId).ToList()
                                   .OrderBy(c => c.Position).ThenBy(c => c.Id).ToList();

            for (int i = 0; i < cards.Count; i++)
            {
                if (cards[i].Position == i)
                    continue;

                cards[i].Position = i;
                _db.Update(cards[i]);
            }
        }

        /// <summary>Whether the card is last in its column — which is where a move with no position puts it.</summary>
        bool IsLastInColumn(Card card)
        {
            List<Card> cards = _db.Table<Card>().Where(c => c.ColumnId == card.ColumnId).ToList()
                                   .OrderBy(c => c.Position).ThenBy(c => c.Id).ToList();

            return cards.Count > 0 && cards[^1].Id == card.Id;
        }

        static void RequireLive(string archivedAt, string what)
        {
            if (archivedAt != null)
                throw Refusal.Conflict($"{what} is archived");
        }

        static void RequireVersion(int actual, int expected, string what)
        {
            if (expected <= 0)
                throw Refusal.Bad($"an update of {what} must state If-Match: <version>");

            if (actual != expected)
                throw Refusal.Conflict($"{what} is at version {actual}; you sent {expected}. "
                                       + "Read it again and retry.");
        }

        /// <summary>
        /// The agents a board MAY assign on an engine. Empty means "any agent that engine has" — the
        /// behaviour before this list existed.
        /// </summary>
        public List<string> AssignableAgents(long boardId, string engineId) => Lock(() =>
        {
            // ⚠️ The key is computed OUTSIDE the lambda: sqlite-net translates the expression tree into
            // SQL, and a helper call inside it becomes `no such function: enginekey` at run time.
            string key = EngineKey(engineId);

            return _db.Table<BoardAgent>()
                      .Where(a => a.BoardId == boardId && a.EngineId == key)
                      .ToList()
                      .Select(a => a.AgentId)
                      .OrderBy(a => a, StringComparer.OrdinalIgnoreCase)
                      .ToList();
        });

        /// <summary>
        /// Replace a board's list of assignable agents for ONE engine. An empty list clears the restriction.
        ///
        /// ⚠️ Every id is checked against that engine's LIVE roster before anything is written: a list naming
        /// an agent the engine does not have is a picker that offers something no run can honour, and the
        /// failure would land at launch time instead of here.
        /// </summary>
        public List<string> SetAssignableAgents(long boardId, string engineId, IEnumerable<string> agentIds,
                                                IReadOnlyCollection<string> knownAgents, string actor, string via) => Lock(() =>
        {
            Board board = _db.Find<Board>(boardId) ?? throw Refusal.NotFound($"no board with id {boardId}");
            string key = EngineKey(engineId);

            List<string> wanted = (agentIds ?? Enumerable.Empty<string>())
                                  .Select(a => (a ?? "").Trim())
                                  .Where(a => a.Length > 0)
                                  .Distinct(StringComparer.OrdinalIgnoreCase)
                                  .OrderBy(a => a, StringComparer.OrdinalIgnoreCase)
                                  .ToList();

            if (wanted.Count > 0)
            {
                if (knownAgents == null)
                    throw Refusal.Conflict(
                        $"engine [{key}] could not be asked for its roster, so this list cannot be checked. "
                        + "Nothing was recorded — retry.");

                foreach (string agent in wanted.Where(a => !knownAgents.Contains(a)))
                    throw Refusal.Bad($"engine [{key}] has no agent [{agent}]");
            }

            List<BoardAgent> before = _db.Table<BoardAgent>()
                                         .Where(a => a.BoardId == boardId && a.EngineId == key).ToList();

            foreach (BoardAgent row in before)
                _db.Delete(row);

            foreach (string agent in wanted)
                _db.Insert(new BoardAgent { BoardId = boardId, EngineId = key, AgentId = agent });

            Append(boardId, null, actor, "board.agents", Json(before.Select(b => b.AgentId).ToList()),
                   Json(wanted), via);

            return wanted;
        });

        /// <summary>
        /// Live cards per agent, across every board — what the tier router means by "least loaded".
        ///
        /// ⚠️ Every board, not just this one: an agent is estate-wide, and a card on another board is
        /// work it is already doing.
        /// </summary>
        public Dictionary<string, int> LiveCardsByAgent()
        {
            lock (_sync)
            {
                return _db.Table<Card>()
                          .Where(c => c.ArchivedAt == null)
                          .ToList()
                          .Where(c => !string.IsNullOrWhiteSpace(c.AssignedAgentId))
                          .GroupBy(c => c.AssignedAgentId.Trim(), StringComparer.OrdinalIgnoreCase)
                          .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            }
        }

        /// <summary>How many cards and burns name an engine — the answer a removal has to give.</summary>
        public (int Cards, int Burns) EngineUsage(string engineId)
        {
            string key = EngineKey(engineId);

            return Lock(() => (
                _db.Table<Card>().Where(c => c.EngineId == key).ToList().Count,
                _db.Table<Burn>().Where(b => b.EngineId == key).ToList().Count));
        }

        static string EngineKey(string engineId) =>
            string.IsNullOrWhiteSpace(engineId) ? EngineDirectory.DefaultId : engineId.Trim().ToLowerInvariant();

        /// <summary>
        /// An assignment is legal when the engine has that agent, and when the board has not restricted
        /// itself to a set that excludes it. The two refusals say different things on purpose: one is a
        /// mistake about the engine, the other about this board's own rule.
        /// </summary>
        void RequireAssignable(long boardId, string engineId, string agentId, IReadOnlyCollection<string> knownAgents)
        {
            if (string.IsNullOrWhiteSpace(agentId))
                return;

            if (knownAgents == null)
                throw Refusal.Conflict(
                    $"the engine's agent roster is unavailable, so [{agentId}] cannot be checked. "
                    + "Nothing was recorded — retry, or assign later.");

            if (!knownAgents.Contains(agentId))
                throw Refusal.Bad($"the engine has no agent [{agentId}]");

            List<string> allowed = AssignableAgents(boardId, engineId);

            if (allowed.Count > 0 && !allowed.Contains(agentId, StringComparer.OrdinalIgnoreCase))
                throw Refusal.Bad(
                    $"[{agentId}] is not one of the agents this board may assign on engine "
                    + $"[{EngineKey(engineId)}] — add it under Agents, or pick another");
        }

        static string Normalize(string value, string what)
        {
            string trimmed = (value ?? string.Empty).Trim();

            if (trimmed.Length == 0)
                throw Refusal.Bad($"{what} must not be empty");

            return trimmed;
        }

        static string Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        static string Now() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

        static string Today() => DateTime.UtcNow.ToString("yyyy-MM-dd");

        static string Json(object value) => JsonSerializer.Serialize(value);

        T Lock<T>(Func<T> work)
        {
            lock (_sync)
                return work();
        }

        #endregion
    }
}
