using ES.Proto.Agents;
using ES.Proto.Chat;
using ES.Proto.Engine;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Proto.TimeKeeping;
using FPC = Fe.Proto.Clients;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ES.Engine.Service
{
    /// <summary>
    /// Stores agent thread logs as "sessions".
    ///
    /// One session per StartAgent run, written as a single JSON file under
    /// &lt;LocalAppData&gt;/sessions/&lt;sessionid&gt;.json.  The file is rewritten
    /// after every recorded event, so a run that is still in flight is readable
    /// from another client (the web console) while it runs.
    ///
    /// The session id is the same value as the operation id: one identifier
    /// starts, stops, lists and re-opens a thread.
    ///
    /// Sessions are written from worker threads, so every entry point locks.
    /// Writes go to a temporary file and are then swapped in, so a crash can
    /// never leave a half-written session behind.
    /// </summary>
    internal class SessionStore
    {
        #region Constants

        public const string SESSION_DIRECTORY_NAME = "sessions";

        public const string STATE_RUNNING = "Running";
        public const string STATE_COMPLETED = "Completed";
        public const string STATE_CAPPED = "Capped";
        public const string STATE_FAILED = "Failed";
        public const string STATE_STOPPED = "Stopped";
        public const string STATE_INTERRUPTED = "Interrupted";

        public const string ROLE_USER = "user";
        public const string ROLE_AGENT = "agent";
        public const string ROLE_TOOL = "tool";
        public const string ROLE_PLAN = "plan";
        public const string ROLE_SYSTEM = "system";

        /// <summary>
        /// Sessions kept before the oldest are removed. Overridable with the
        /// SESSION_RETENTION config key.
        /// </summary>
        public const int DEFAULT_RETENTION = 500;

        private const int TITLE_LENGTH = 80;

        /// <summary>
        /// Reserved tag: the session is kept out of the default list. Hiding is a
        /// tag rather than a flag so there is one mechanism for grouping and one
        /// for the list filter, and a thread can be hidden or shown by editing
        /// its tags like any other label.
        /// </summary>
        public const string TAG_HIDDEN = "hidden";

        /// <summary>
        /// Reserved tag: retention pruning never removes this session, whatever
        /// its age. Nothing else protects a thread from the 500-session limit.
        /// </summary>
        public const string TAG_KEEP = "keep";

        /// <summary>
        /// Longest a stored conversation may get. Oldest non-system messages are
        /// dropped first when it is exceeded, so a much-continued thread does not
        /// grow without bound on disk.
        /// </summary>
        public const int MAX_CONVERSATION_MESSAGES = 400;

        /// <summary>
        /// Per-message cap applied when persisting. A tool result can be a whole
        /// document; the stored copy only has to be enough to resume from.
        /// </summary>
        public const int MAX_STORED_MESSAGE_CHARS = 16000;

        /// <summary>
        /// Session ids come from clients (GetSession/DeleteSession), so they are
        /// validated before ever being used to build a path — otherwise
        /// "../../etc/passwd" would be a working request.
        /// </summary>
        private static readonly Regex VALID_SESSION_ID =
            new Regex(@"^[A-Za-z0-9\-]{1,64}$", RegexOptions.Compiled);

        /// <summary>
        /// Tags reach the session list filter, so they are validated too — and a
        /// tag is a label, not somewhere to put a novel.
        /// </summary>
        private static readonly Regex VALID_TAG =
            new Regex(@"^[A-Za-z0-9_\-\.]{1,32}$", RegexOptions.Compiled);

        #endregion

        #region Members

        private readonly object _sync = new object();
        private readonly Dictionary<string, Session> _active = new Dictionary<string, Session>();
        private readonly string _directory;

        #endregion

        #region Properties

        public string Directory
        {
            get { return _directory; }
        }

        #endregion

        #region Constructor

        public SessionStore(string directory)
        {
            _directory = directory;

            try
            {
                if (!System.IO.Directory.Exists(_directory))
                    System.IO.Directory.CreateDirectory(_directory);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to create the session directory [{_directory}]", exc);
            }
        }

        /// <summary>
        /// Build a store rooted at LocalAppData/sessions, next to agents.json.
        /// </summary>
        public static SessionStore CreateDefault()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();
                return new SessionStore(Path.Combine(fs.LocalAppData, SESSION_DIRECTORY_NAME));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to resolve the local app data folder for sessions", exc);

                return new SessionStore(Path.Combine(Path.GetTempPath(), SESSION_DIRECTORY_NAME));
            }
        }

        #endregion

        #region Lifecycle

        /// <summary>
        /// Begin a session. The original prompt is the first recorded event, so
        /// a stored thread always reads user -> agent.
        /// </summary>
        public Session Start(string sessionId, string agentId, string agentName, Prompt prompt,
                             IEnumerable<string> tags = null)
        {
            Session session = new Session()
            {
                Sessionid = sessionId,
                Agentid = agentId ?? string.Empty,
                Agentname = agentName ?? string.Empty,
                Starttime = Proto.Utilities.Now(),
                State = STATE_RUNNING,
                Title = BuildTitle(prompt),
                Originalprompt = prompt,
                Turns = 1,
            };

            foreach (string tag in NormalizeTags(tags))
                session.Tags.Add(tag);

            if (prompt != null)
            {
                session.Events.Add(new SessionEvent()
                {
                    Timestamp = session.Starttime,
                    State = "Prompt received",
                    Role = ROLE_USER,
                    Context = string.Empty,
                    Message = prompt.Text ?? string.Empty,
                    Success = true,
                    Turn = 1,
                    Kind = EventKind.Prompt,
                });
            }

            lock (_sync)
            {
                _active[sessionId] = session;
                Persist(session);
            }

            return session;
        }

        /// <summary>
        /// Re-open a stored thread and append a new prompt to it, so the agent
        /// resumes with everything already said rather than starting over.
        ///
        /// Returns null when the id is unknown, invalid, or already running —
        /// two turns of one thread must never write to the same conversation.
        /// </summary>
        public Session Resume(string sessionId, Prompt prompt)
        {
            if (!IsValidId(sessionId))
                return null;

            lock (_sync)
            {
                if (_active.ContainsKey(sessionId))
                {
                    Logging.Warn($"Refusing to resume session [{sessionId}]: it is already running");

                    return null;
                }

                string file = PathFor(sessionId);

                if (!File.Exists(file))
                    return null;

                Session session = Read(file);

                if (session == null)
                    return null;

                session.State = STATE_RUNNING;
                session.Endtime = null;
                session.Turns = session.Turns + 1;

                if (prompt != null)
                {
                    session.Events.Add(new SessionEvent()
                    {
                        Timestamp = Proto.Utilities.Now(),
                        State = "Prompt received",
                        Role = ROLE_USER,
                        Context = string.Empty,
                        Message = prompt.Text ?? string.Empty,
                        Success = true,
                        Turn = session.Turns,
                        Kind = EventKind.Prompt,
                    });
                }

                _active[sessionId] = session;
                Persist(session);

                return session;
            }
        }

        /// <summary>
        /// Append one event to a session and flush it to disk.
        /// Never throws: recording must not be able to abort a run.
        /// </summary>
        public void Record(string sessionId, string state, string context, string message, bool success, int step = 0,
                           EventKind kind = EventKind.Unspecified, string toolName = null,
                           int promptTokens = 0, int cachedTokens = 0)
        {
            if (string.IsNullOrEmpty(sessionId))
                return;

            try
            {
                lock (_sync)
                {
                    Session session;
                    if (!_active.TryGetValue(sessionId, out session))
                        return;

                    // The latest prompt size, written every time an event is recorded, so a console
                    // polling this record shows a live number rather than whatever the run started with.
                    if (promptTokens > 0)
                    {
                        session.Prompttokens = promptTokens;
                        session.Cachedtokens = cachedTokens;
                    }

                    session.Events.Add(new SessionEvent()
                    {
                        Timestamp = Proto.Utilities.Now(),
                        State = state ?? string.Empty,
                        Role = RoleFor(kind, state, message),
                        Context = context ?? string.Empty,
                        Message = message ?? string.Empty,
                        Success = success,
                        Turn = session.Turns,
                        Step = step,
                        Kind = kind,
                        Toolname = toolName ?? string.Empty,
                    });

                    if (!string.IsNullOrWhiteSpace(message))
                        session.Lastmessage = message;

                    Persist(session);
                }
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to record a session event for session [{sessionId}]", exc);
            }
        }

        /// <summary>
        /// Close a session. A session already marked Stopped keeps that state —
        /// the user stopped it, and that is what the log should say.
        /// </summary>
        /// <param name="runCap">
        /// WHICH ceiling ended a capped run (see RunCap), stored on the session so the console can say
        /// "Capped · step limit". <see cref="RunCap.None"/> for every other end.
        /// </param>
        public void Complete(string sessionId, string finalState, string lastMessage, RunCap runCap = RunCap.None)
        {
            if (string.IsNullOrEmpty(sessionId))
                return;

            try
            {
                lock (_sync)
                {
                    Session session;
                    if (!_active.TryGetValue(sessionId, out session))
                        return;

                    if (session.State != STATE_STOPPED)
                        session.State = finalState ?? STATE_COMPLETED;

                    session.RunCap = runCap;

                    session.Endtime = Proto.Utilities.Now();

                    if (!string.IsNullOrWhiteSpace(lastMessage))
                        session.Lastmessage = lastMessage;

                    Persist(session);

                    // Done with it: further reads come from disk. Bounds memory
                    // no matter how many threads have been run.
                    _active.Remove(sessionId);
                }
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to complete session [{sessionId}]", exc);
            }
        }

        /// <summary>
        /// Mark a running session as stopped by the caller.
        /// </summary>
        public void MarkStopped(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId))
                return;

            try
            {
                lock (_sync)
                {
                    Session session;
                    if (!_active.TryGetValue(sessionId, out session))
                        return;

                    session.State = STATE_STOPPED;
                    session.Endtime = Proto.Utilities.Now();

                    session.Events.Add(new SessionEvent()
                    {
                        Timestamp = session.Endtime,
                        State = "Stopped by request",
                        Role = ROLE_SYSTEM,
                        Message = string.Empty,
                        Success = true,
                    });

                    Persist(session);
                    _active.Remove(sessionId);
                }
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to mark session [{sessionId}] stopped", exc);
            }
        }

        /// <summary>
        /// Any session still marked Running when the service starts belongs to a
        /// process that is gone. Say so, rather than leaving a thread that looks
        /// alive forever.
        /// </summary>
        public int RecoverStale()
        {
            int recovered = 0;

            try
            {
                foreach (string file in Files())
                {
                    try
                    {
                        Session session = Read(file);

                        if (session == null || session.State != STATE_RUNNING)
                            continue;

                        session.State = STATE_INTERRUPTED;
                        session.Endtime = Proto.Utilities.Now();
                        session.Events.Add(new SessionEvent()
                        {
                            Timestamp = session.Endtime,
                            State = "Interrupted by service restart",
                            Role = ROLE_SYSTEM,
                            Message = string.Empty,
                            Success = false,
                        });

                        AtomicFile.Write(file, session.ToString());
                        recovered++;
                    }
                    catch (Exception exc)
                    {
                        Logging.Warn($"Failed to recover stale session file [{file}]", exc);
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to scan for stale sessions", exc);
            }

            return recovered;
        }

        /// <summary>
        /// Remove the oldest sessions beyond the retention limit.
        /// </summary>
        public int Prune(int retention)
        {
            if (retention <= 0)
                return 0;

            int removed = 0;

            try
            {
                List<Session> sessions = new List<Session>();

                foreach (string file in Files())
                {
                    try
                    {
                        Session session = Read(file);

                        if (session == null)
                            continue;

                        // A session tagged "keep" is never a pruning candidate and
                        // does not count towards the limit, so keeping one does not
                        // silently evict an ordinary thread instead.
                        if (HasTag(session, TAG_KEEP))
                            continue;

                        sessions.Add(session);
                    }
                    catch (Exception exc)
                    {
                        Logging.Warn($"Failed to read session file [{file}] while pruning", exc);
                    }
                }

                if (sessions.Count <= retention)
                    return 0;

                IEnumerable<Session> doomed = sessions
                    .OrderByDescending(s => s.Starttime == null ? 0UL : s.Starttime.Unixtime)
                    .Skip(retention);

                foreach (Session session in doomed)
                {
                    // Never prune a thread that is still running.
                    lock (_sync)
                        if (_active.ContainsKey(session.Sessionid))
                            continue;

                    if (Delete(session.Sessionid))
                        removed++;
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to prune sessions", exc);
            }

            return removed;
        }

        #endregion

        #region Threads and tags

        /// <summary>
        /// Store the agent's message list, which is what a later turn resumes
        /// from. Trimming here rather than at load keeps the file bounded: a
        /// thread continued for months must not grow without limit on disk.
        /// </summary>
        public void SaveConversation(string sessionId, ChatHistory history)
        {
            if (string.IsNullOrEmpty(sessionId) || history == null)
                return;

            // ⚠️ THE STORAGE STRIP, at the one place a conversation is written. A resolved file's bytes live
            // on a part only for the duration of a model call; THIS is where the record must keep the
            // reference and drop the bytes, or a session becomes megabytes a turn and a console drags base64
            // to a browser.
            //
            // ⚠️ Why here and not at the call site: the engine's own strip (AgentWorkerThread, after each
            // call) runs on the REQUEST it built. What is stored is not that object — the proxy echoes the
            // conversation back (`ChatResponse = request.ChatInput`) with the resolved bytes still in it, and
            // the worker adopts that as its conversation. So a strip applied to the request proved nothing
            // about the record: the session JSON carried the image as base64 while every request-side log
            // looked clean. Every writer inherits the rule from this one place.
            ES.LLM.Shared.WireFormat.StripPartBytes(history);

            try
            {
                lock (_sync)
                {
                    Session session;
                    if (!_active.TryGetValue(sessionId, out session))
                        return;

                    session.Conversation.Clear();

                    List<ChatMessage> messages = history.Messages.ToList();

                    // Keep the system messages (agent prompt + pinned skills) and
                    // the most recent exchanges. Dropping from the middle would
                    // break the user/assistant alternation the model expects.
                    if (messages.Count > MAX_CONVERSATION_MESSAGES)
                    {
                        List<ChatMessage> system = messages
                            .Where(m => string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase))
                            .ToList();

                        List<ChatMessage> rest = messages
                            .Where(m => !string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase))
                            .ToList();

                        int keep = Math.Max(0, MAX_CONVERSATION_MESSAGES - system.Count);

                        messages = system.Concat(rest.Skip(Math.Max(0, rest.Count - keep))).ToList();
                    }

                    foreach (ChatMessage message in messages)
                        session.Conversation.Add(Trim(message));

                    Persist(session);
                }
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to store the conversation for session [{sessionId}]", exc);
            }
        }

        /// <summary>
        /// Replace a session's tags. Works on a running session or a stored one.
        ///
        /// A stored session is edited and written back WITHOUT being put in the
        /// in-memory set: that set means "running", and caching a session here
        /// would make it look like a live thread forever — including to the
        /// delete-by-tag path, which then refuses to remove it.
        /// </summary>
        public Session SetTags(string sessionId, IEnumerable<string> tags)
        {
            if (!IsValidId(sessionId))
                return null;

            try
            {
                lock (_sync)
                {
                    Session session;

                    bool running = _active.TryGetValue(sessionId, out session);

                    if (!running)
                    {
                        string file = PathFor(sessionId);

                        if (!File.Exists(file))
                            return null;

                        session = Read(file);

                        if (session == null)
                            return null;
                    }

                    session.Tags.Clear();

                    foreach (string tag in NormalizeTags(tags))
                        session.Tags.Add(tag);

                    Persist(session);

                    return session;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to set tags on session [{sessionId}]", exc);

                return null;
            }
        }

        /// <summary>
        /// Delete every session carrying a tag. Refuses to touch a running
        /// thread, and reports those it refused so the caller can say so rather
        /// than believing a delete was complete.
        /// </summary>
        public TagDeleteReply DeleteByTag(string tag)
        {
            TagDeleteReply reply = new TagDeleteReply();

            if (!IsValidTag(tag))
            {
                reply.Status = new FPC.Status() { Success = false, Messages = { "A tag must be 1-32 characters of letters, digits, dot, dash or underscore" } };

                return reply;
            }

            try
            {
                foreach (string file in Files())
                {
                    try
                    {
                        Session session = Read(file);

                        if (session == null || !HasTag(session, tag))
                            continue;

                        // Only a genuinely running thread is spared. "In memory" is not the
                        // same question: the file's own state is the second check,
                        // so a thread left Running by a crash cannot block a delete.
                        lock (_sync)
                        {
                            if (_active.ContainsKey(session.Sessionid) || session.State == STATE_RUNNING)
                            {
                                reply.Skipped.Add(session.Sessionid);

                                continue;
                            }
                        }

                        if (Delete(session.Sessionid))
                            reply.Deleted++;
                    }
                    catch (Exception exc)
                    {
                        Logging.Warn($"Failed to consider session file [{file}] for tag deletion", exc);
                    }
                }

                reply.Status = new FPC.Status() { Success = true };
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to delete sessions by tag [{tag}]", exc);

                reply.Status = new FPC.Status() { Success = false, Messages = { $"Exception: {exc.Message}" } };
            }

            return reply;
        }

        /// <summary>
        /// Every tag in use with the number of sessions carrying it, so a client
        /// can offer a filter without walking the whole list itself.
        /// </summary>
        public Dictionary<string, int> TagCounts()
        {
            Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            try
            {
                // ⚠️ Same cache as List(): this used to re-read every session file a second time on the
                // SAME page load (the list plus the tag filter), which is what kept the Sessions page at
                // ~5.8 s even after the list itself was cached.
                foreach (string file in Files())
                {
                    try
                    {
                        SessionSummary summary = SummaryFor(file);

                        if (summary == null)
                            continue;

                        foreach (string tag in summary.Tags)
                            counts[tag] = (counts.TryGetValue(tag, out int n) ? n : 0) + 1;
                    }
                    catch (Exception exc)
                    {
                        Logging.Warn($"Skipping unreadable session file [{file}] while counting tags", exc);
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to count session tags", exc);
            }

            return counts;
        }

        /// <summary>
        /// Tags are labels: trimmed, de-duplicated case-insensitively, and
        /// refused when they are not a safe short token.
        /// </summary>
        public static List<string> NormalizeTags(IEnumerable<string> tags)
        {
            List<string> clean = new List<string>();

            if (tags == null)
                return clean;

            foreach (string raw in tags)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                string tag = raw.Trim();

                if (!IsValidTag(tag))
                    continue;

                if (!clean.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)))
                    clean.Add(tag);
            }

            return clean;
        }

        public static bool IsValidTag(string tag)
        {
            return !string.IsNullOrEmpty(tag) && VALID_TAG.IsMatch(tag);
        }

        public static bool HasTag(Session session, string tag)
        {
            return session != null && session.Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
        }

        private static ChatMessage Trim(ChatMessage message)
        {
            if (message == null || message.Content == null || message.Content.Length <= MAX_STORED_MESSAGE_CHARS)
                return message;

            // ⚠️ CLONE, then change the one field that is being stored short. The old version listed the fields
            // it meant to keep — Role, Content, ReasoningContent, ToolCalls — and that list was written
            // before `ToolCallId` existed, so every tool result longer than 16 000 characters was stored
            // WITHOUT the id of the call it answers. Nothing failed at save time and nothing failed while
            // the conversation was live, because the in-memory history still had the id; it failed the
            // moment somebody resumed the session and the engine replayed the stored copy, and then the
            // provider answered
            //   HTTP 400 — "messages with role 'tool' must have a 'tool_call_id'"
            // Measured on this box before the fix: 21 of 1 387 stored tool messages, every one of them
            // exactly 16 045 characters long, which is MAX_STORED_MESSAGE_CHARS plus the suffix.
            // A field-by-field rebuild will drop the next field too; a clone cannot.
            ChatMessage trimmed = message.Clone();

            trimmed.Content = message.Content.Substring(0, MAX_STORED_MESSAGE_CHARS)
                              + $"... [truncated when stored, {message.Content.Length} characters]";

            return trimmed;
        }

        #endregion

        #region Queries

        private sealed class CachedSummary
        {
            public long Length;
            public DateTime ModifiedUtc;
            public SessionSummary Summary;
        }

        // Keyed by file path; one entry per session file on disk, replaced when the file changes.
        private readonly Dictionary<string, CachedSummary> _summaryCache = new Dictionary<string, CachedSummary>(StringComparer.OrdinalIgnoreCase);
        private readonly object _summaryGate = new object();

        /// <summary>
        /// One file's summary, re-read only when the file changed.
        ///
        /// ⚠️ The list used to deserialise EVERY session file on every call — 238 files, 132 MB on the engine host —
        /// which is what made the Sessions page slow to open and slow again on every refresh. A summary is
        /// a pure function of the file, so the file's length and write time are enough to know whether the
        /// cached one is still true. A RUNNING session is rewritten on every event, so its timestamp moves
        /// and it is re-read; nothing else is touched.
        /// </summary>
        private SessionSummary SummaryFor(string file)
        {
            FileInfo info = new FileInfo(file);

            if (!info.Exists)
                return null;

            long length = info.Length;
            DateTime modified = info.LastWriteTimeUtc;

            lock (_summaryGate)
            {
                if (_summaryCache.TryGetValue(file, out CachedSummary cached)
                    && cached.Length == length
                    && cached.ModifiedUtc == modified)
                {
                    return cached.Summary;
                }
            }

            Session session = Read(file);

            if (session == null)
                return null;

            SessionSummary summary = Summarize(session);

            lock (_summaryGate)
            {
                _summaryCache[file] = new CachedSummary
                {
                    Length = length,
                    ModifiedUtc = modified,
                    Summary = summary
                };
            }

            return summary;
        }

        /// <summary>Does this summary carry the tag? Case-insensitive, the same rule <see cref="HasTag"/> uses.</summary>
        private static bool Tagged(SessionSummary summary, string tag) =>
            summary != null && summary.Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Session summaries, newest first. agentId filters when it is not empty;
        /// tags keep sessions carrying any of them. Sessions tagged "hidden" are
        /// left out unless includeHidden is set.
        /// </summary>
        public List<SessionSummary> List(string agentId, IEnumerable<string> tags = null, bool includeHidden = false)
        {
            List<SessionSummary> summaries = new List<SessionSummary>();
            List<string> wanted = NormalizeTags(tags);
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                // Running sessions live in memory as well as on disk; they are
                // read from disk like everything else so there is one source of
                // truth for the list.
                foreach (string file in Files())
                {
                    try
                    {
                        SessionSummary summary = SummaryFor(file);

                        if (summary == null)
                            continue;

                        if (!string.IsNullOrEmpty(agentId) &&
                            !string.Equals(summary.Agentid, agentId, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (!includeHidden && Tagged(summary, TAG_HIDDEN))
                            continue;

                        if (wanted.Count > 0 && !wanted.Any(t => Tagged(summary, t)))
                            continue;

                        summaries.Add(summary);
                    }
                    catch (Exception exc)
                    {
                        Logging.Warn($"Skipping unreadable session file [{file}]", exc);
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to list sessions", exc);
            }

            // A cold scan of every session file is the slow case (238 files took 2.8 s on the engine host's SD card);
            // a warm one is milliseconds, so it stays out of the log.
            if (clock.ElapsedMilliseconds > 50)
                Logging.Info($"Listed {summaries.Count} session(s) in {clock.ElapsedMilliseconds} ms (cold summary cache)");

            return summaries
                .OrderByDescending(s => s.Starttime == null ? 0UL : s.Starttime.Unixtime)
                .ToList();
        }

        /// <summary>
        /// One session with its full event log, or null when it does not exist.
        /// </summary>
        public Session Get(string sessionId)
        {
            if (!IsValidId(sessionId))
                return null;

            try
            {
                string file = PathFor(sessionId);

                if (!File.Exists(file))
                    return null;

                return Read(file);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to read session [{sessionId}]", exc);

                return null;
            }
        }

        /// <summary>
        /// Remove a session. Refuses while it is still running.
        /// </summary>
        public bool Delete(string sessionId)
        {
            if (!IsValidId(sessionId))
                return false;

            try
            {
                lock (_sync)
                {
                    if (_active.ContainsKey(sessionId))
                        return false;
                }

                string file = PathFor(sessionId);

                if (!File.Exists(file))
                    return false;

                File.Delete(file);

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to delete session [{sessionId}]", exc);

                return false;
            }
        }

        /// <summary>
        /// True when the id is safe to use as a file name.
        /// </summary>
        public static bool IsValidId(string sessionId)
        {
            return !string.IsNullOrEmpty(sessionId) && VALID_SESSION_ID.IsMatch(sessionId);
        }

        #endregion

        #region Helpers

        private static SessionSummary Summarize(Session session)
        {
            SessionSummary summary = new SessionSummary()
            {
                Sessionid = session.Sessionid,
                Agentid = session.Agentid,
                Agentname = session.Agentname,
                Starttime = session.Starttime,
                Endtime = session.Endtime,
                State = session.State,
                Title = session.Title,
                Eventcount = session.Events.Count,
                Lastmessage = session.Lastmessage,
                Turns = session.Turns,
                RunCap = session.RunCap,
            };

            foreach (string tag in session.Tags)
                summary.Tags.Add(tag);

            return summary;
        }

        /// <summary>
        /// Give the event a role, so the console can render a thread rather than a flat list of log lines.
        ///
        /// ⚠️ The KIND decides first and the WORDING is only the fallback. The kind is what the engine actually
        /// knew at the moment it wrote the event; the wording is prose a later change can quietly invalidate —
        /// which is exactly what happened when the tool channel went native and these prefixes stopped matching,
        /// in this class and in the console's SessionTree both.
        /// </summary>
        private static string RoleFor(EventKind kind, string state, string message)
        {
            switch (kind)
            {
                case EventKind.Prompt: return ROLE_USER;
                case EventKind.System: return ROLE_SYSTEM;
                case EventKind.Agent: return ROLE_AGENT;
                case EventKind.Plan: return ROLE_PLAN;
                case EventKind.ToolCall:
                case EventKind.ToolResult:
                case EventKind.ToolRefusal: return ROLE_TOOL;
            }

            return ClassifyRole(state, message);
        }

        /// <summary>
        /// The wording fallback: an event that does not say what it is — every event recorded before EventKind
        /// existed, and any site that has not been taught to set it.
        /// </summary>
        private static string ClassifyRole(string state, string message)
        {
            string text = state ?? string.Empty;

            if (text.StartsWith("Tool call detected", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("Tool result", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("Native tool call", StringComparison.OrdinalIgnoreCase) ||
                // The step loop reports a tool's output as "Result of tool '<name>': ..." — and, since the tool
                // channel went native, as "Result of native tool '<name>': ..." or "Refusal of native tool ...".
                text.StartsWith("Result of tool", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("Result of native tool", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("Refusal of native tool", StringComparison.OrdinalIgnoreCase))
                return ROLE_TOOL;

            if (text.StartsWith("Plan generated", StringComparison.OrdinalIgnoreCase))
                return ROLE_PLAN;

            if (string.IsNullOrWhiteSpace(message))
                return ROLE_SYSTEM;

            return ROLE_AGENT;
        }

        private static string BuildTitle(Prompt prompt)
        {
            string text = prompt == null ? string.Empty : (prompt.Text ?? string.Empty);
            text = text.Replace("\r", " ").Replace("\n", " ").Trim();

            if (text.Length <= TITLE_LENGTH)
                return text;

            return text.Substring(0, TITLE_LENGTH) + "...";
        }

        private string PathFor(string sessionId)
        {
            return Path.Combine(_directory, sessionId + ".json");
        }

        private IEnumerable<string> Files()
        {
            if (!System.IO.Directory.Exists(_directory))
                return new string[0];

            return System.IO.Directory
                .GetFiles(_directory, "*.json")
                .Where(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f);
        }

        private static Session Read(string file)
        {
            string json = File.ReadAllText(file);

            if (string.IsNullOrWhiteSpace(json))
                return null;

            return Session.Parser.ParseJson(json);
        }

        private void Persist(Session session)
        {
            try
            {
                AtomicFile.Write(PathFor(session.Sessionid), session.ToString());
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to persist session [{session.Sessionid}]", exc);
            }
        }

        #endregion
    }
}
