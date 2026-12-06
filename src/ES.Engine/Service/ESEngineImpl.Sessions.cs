using ES.Proto.Agents;
using ES.Proto.Engine;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Grpc.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FPC = Fe.Proto.Clients;

namespace ES.Engine.Service
{
    /// <summary>
    /// Session (agent thread log) support for the engine service.
    ///
    /// A session is one recorded StartAgent run. Every thread — whether or not
    /// a client is watching — is stored on disk and can be listed, re-opened and
    /// deleted over the same RPC surface used to start it. The session id is the
    /// operation id, so one identifier stops, lists and re-opens a thread.
    /// </summary>
    public partial class ESEngineImpl
    {
        #region Members

        private static SessionStore _sessions = null;

        #endregion

        #region Properties

        /// <summary>
        /// The session store, or null if it could not be created.
        /// </summary>
        internal static SessionStore Sessions
        {
            get { return _sessions; }
        }

        #endregion

        #region Initialization

        /// <summary>
        /// Open the session store and reconcile it with reality: a session still
        /// marked Running belongs to a process that is gone, and the oldest are
        /// dropped past the retention limit.
        /// </summary>
        private void InitializeSessions()
        {
            try
            {
                _sessions = SessionStore.CreateDefault();

                int recovered = _sessions.RecoverStale();
                if (recovered > 0)
                    Logging.Info($"Marked {recovered} interrupted session(s) at [{_sessions.Directory}]");

                int retention = ConfigurationValue(SESSION_RETENTION, SessionStore.DEFAULT_RETENTION);
                int pruned = _sessions.Prune(retention);
                if (pruned > 0)
                    Logging.Info($"Pruned {pruned} session(s) past the retention limit of {retention}");

                Logging.Info($"Sessions are stored in [{_sessions.Directory}]");
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to initialize the session store", exc);
            }
        }

        /// <summary>
        /// Read an integer config value, falling back when it is missing or junk.
        /// Internal so the agent loop can read its own settings from the same place.
        /// </summary>
        internal static int ConfigurationValue(string key, int fallback)
        {
            try
            {
                if (_configuration != null && _configuration.ContainsKey(key))
                {
                    int parsed;
                    if (int.TryParse(_configuration[key], out parsed))
                        return parsed;
                }
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to read configuration value [{key}]", exc);
            }

            return fallback;
        }

        /// <summary>
        /// How many threads may run at once.
        /// </summary>
        private static int MaxConcurrentOperations()
        {
            int configured = ConfigurationValue(MAX_CONCURRENT_OPERATIONS, DEFAULT_MAX_CONCURRENT_OPERATIONS);

            return configured <= 0 ? DEFAULT_MAX_CONCURRENT_OPERATIONS : configured;
        }

        /// <summary>
        /// Map how a worker ended onto how the session is recorded.
        ///
        /// ⚠️ A run that ended on a CEILING is <c>Capped</c>, not <c>Failed</c>: the limit did its job, the
        /// agent did nothing wrong, and reading that as a fault sends a person hunting for a defect. The cap
        /// says WHICH ceiling (<see cref="RunCap"/>), so "Capped · step limit" is legible on its own.
        /// </summary>
        private static string FinalSessionState(AgentWorkerThreadState state, RunCap cap)
        {
            if (cap != RunCap.None)
                return SessionStore.STATE_CAPPED;

            switch (state)
            {
                case AgentWorkerThreadState.Success:
                    return SessionStore.STATE_COMPLETED;

                case AgentWorkerThreadState.Cancelled:
                    return SessionStore.STATE_STOPPED;

                default:
                    return SessionStore.STATE_FAILED;
            }
        }

        /// <summary>
        /// Write the agent list back to agents.json.
        ///
        /// Without this an edit lives only in memory: the service would come back
        /// with the old definition after a restart, which is exactly what a
        /// system-prompt edit must not do.
        /// </summary>
        private void SaveAgents()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();
                string fullPath = Path.Combine(fs.LocalAppData, AGENTS_LIST_FILE);

                AgentList list = new AgentList();

                // Memory is never written here. It lives in its own file per agent, and a second copy in
                // agents.json would be a copy that drifts — the file is what a run loads, so a stale
                // roster copy would be invisible. UpdateAgentInfo already strips it before it stores;
                // this is the belt to that pair of braces, because agents.json is written from several
                // paths and only one of them knows about memory.
                lock (_agents)
                {
                    foreach (Agent agent in _agents.Values)
                    {
                        Agent stored = agent.Clone();
                        stored.Memory = string.Empty;
                        list.Agents.Add(stored);
                    }
                }

                // agents.json is a file a person reads and edits, so write it
                // indented. (Session files stay compact: they are logs, rewritten
                // after every event.)
                AtomicFile.Write(fullPath, PrettyJson(list.ToString()));

                Logging.Info($"Saved {list.Agents.Count} agent(s) to [{fullPath}]");
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to save agents", exc);
            }
        }

        #endregion

        #region Helpers

        /// <summary>
        /// Re-indent protobuf's compact JSON. Protobuf's ToString() emits one long
        /// line, which is fine for the wire and unpleasant for a config file.
        /// </summary>
        private static string PrettyJson(string compact)
        {
            try
            {
                using (JsonDocument document = JsonDocument.Parse(compact))
                    return JsonSerializer.Serialize(document, new JsonSerializerOptions() { WriteIndented = true })
                        + Environment.NewLine;
            }
            catch (Exception exc)
            {
                Logging.Warn("Failed to re-indent JSON; writing it as-is", exc);

                return compact;
            }
        }

        #endregion

        #region RPC

        /// <summary>
        /// List stored sessions, newest first. request.Agentid filters when set.
        /// </summary>
        public override Task<SessionListReply> GetSessionList(SessionListRequest request, ServerCallContext context)
        {
            try
            {
                if (_sessions == null)
                    return Task.FromResult(new SessionListReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { "Sessions are not available on this engine" }
                        }
                    });

                List<SessionSummary> summaries = _sessions.List(
                    request == null ? null : request.Agentid,
                    request == null ? null : request.Tags,
                    request != null && request.Includehidden);

                SessionListReply reply = new SessionListReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = true,
                        Messages = { $"Found {summaries.Count} session(s)" }
                    },
                    Sessiondirectory = _sessions.Directory
                };

                reply.Sessions.AddRange(summaries);

                return Task.FromResult(reply);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to list sessions", exc);

                return Task.FromResult(new SessionListReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to list sessions: {exc.Message}" }
                    }
                });
            }
        }

        /// <summary>
        /// Get one session with its full event log.
        /// </summary>
        public override Task<SessionReply> GetSession(SessionRequest request, ServerCallContext context)
        {
            try
            {
                if (_sessions == null)
                    return Task.FromResult(new SessionReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { "Sessions are not available on this engine" }
                        }
                    });

                string sessionId = request == null ? null : request.Sessionid;

                // Validated before it is ever used to build a path.
                if (!SessionStore.IsValidId(sessionId))
                    return Task.FromResult(new SessionReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"Invalid session id [{sessionId}]" }
                        }
                    });

                Session session = _sessions.Get(sessionId);

                if (session == null)
                    return Task.FromResult(new SessionReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"No session found with id {sessionId}" }
                        }
                    });

                return Task.FromResult(new SessionReply()
                {
                    Status = new FPC.Status() { Success = true },
                    Session = session
                });
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to get session [{request?.Sessionid}]", exc);

                return Task.FromResult(new SessionReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to get session: {exc.Message}" }
                    }
                });
            }
        }

        /// <summary>
        /// Delete a stored session. Refused while the thread is still running —
        /// stop it first.
        /// </summary>
        public override Task<SessionReply> DeleteSession(SessionRequest request, ServerCallContext context)
        {
            try
            {
                if (_sessions == null)
                    return Task.FromResult(new SessionReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { "Sessions are not available on this engine" }
                        }
                    });

                string sessionId = request == null ? null : request.Sessionid;

                if (!SessionStore.IsValidId(sessionId))
                    return Task.FromResult(new SessionReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"Invalid session id [{sessionId}]" }
                        }
                    });

                bool running = false;
                lock (_agentWorkerThreads)
                    running = _agentWorkerThreads.ContainsKey(sessionId);

                if (running)
                    return Task.FromResult(new SessionReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"Session {sessionId} is still running; stop it before deleting it" }
                        }
                    });

                if (!_sessions.Delete(sessionId))
                    return Task.FromResult(new SessionReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"No session found with id {sessionId}" }
                        }
                    });

                return Task.FromResult(new SessionReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = true,
                        Messages = { $"Session {sessionId} deleted" }
                    }
                });
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to delete session [{request?.Sessionid}]", exc);

                return Task.FromResult(new SessionReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to delete session: {exc.Message}" }
                    }
                });
            }
        }

        /// <summary>
        /// Replace a session's tags. The reserved "hidden" tag keeps a thread out
        /// of the default list; "keep" protects it from retention pruning.
        /// </summary>
        public override Task<SessionReply> SetSessionTags(SessionTagsRequest request, ServerCallContext context)
        {
            try
            {
                if (_sessions == null)
                    return Task.FromResult(new SessionReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { "Sessions are not available on this engine" }
                        }
                    });

                string sessionId = request == null ? null : request.Sessionid;

                if (!SessionStore.IsValidId(sessionId))
                    return Task.FromResult(new SessionReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"Invalid session id [{sessionId}]" }
                        }
                    });

                List<string> tags = SessionStore.NormalizeTags(request == null ? null : request.Tags);
                Session session = _sessions.SetTags(sessionId, tags);

                if (session == null)
                    return Task.FromResult(new SessionReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { $"No session found with id {sessionId}" }
                        }
                    });

                return Task.FromResult(new SessionReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = true,
                        Messages = { tags.Count == 0
                            ? $"Session {sessionId} has no tags"
                            : $"Session {sessionId} tagged: {string.Join(", ", tags)}" }
                    },
                    Session = session
                });
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to set tags on session [{request?.Sessionid}]", exc);

                return Task.FromResult(new SessionReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to set tags: {exc.Message}" }
                    }
                });
            }
        }

        /// <summary>
        /// Delete every stored session carrying a tag. A running thread is left
        /// alone and reported, so a caller can tell a partial delete from a
        /// complete one instead of assuming.
        /// </summary>
        public override Task<TagDeleteReply> DeleteSessionsByTag(TagRequest request, ServerCallContext context)
        {
            try
            {
                if (_sessions == null)
                    return Task.FromResult(new TagDeleteReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { "Sessions are not available on this engine" }
                        }
                    });

                string tag = request == null ? null : request.Tag;

                TagDeleteReply reply = _sessions.DeleteByTag(tag);

                if (reply.Status != null && reply.Status.Success)
                    reply.Status.Messages.Add(
                        reply.Skipped.Count == 0
                            ? $"Deleted {reply.Deleted} session(s) tagged '{tag}'"
                            : $"Deleted {reply.Deleted} session(s) tagged '{tag}'; {reply.Skipped.Count} still running and left alone");

                return Task.FromResult(reply);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to delete sessions by tag [{request?.Tag}]", exc);

                return Task.FromResult(new TagDeleteReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to delete by tag: {exc.Message}" }
                    }
                });
            }
        }

        /// <summary>
        /// The tags in use with a count each, so a client can offer a filter
        /// without reading every session itself.
        /// </summary>
        public override Task<SessionTagsReply> GetSessionTags(SessionListRequest request, ServerCallContext context)
        {
            try
            {
                if (_sessions == null)
                    return Task.FromResult(new SessionTagsReply()
                    {
                        Status = new FPC.Status()
                        {
                            Success = false,
                            Messages = { "Sessions are not available on this engine" }
                        }
                    });

                SessionTagsReply reply = new SessionTagsReply()
                {
                    Status = new FPC.Status() { Success = true }
                };

                foreach (KeyValuePair<string, int> pair in _sessions.TagCounts()
                             .OrderByDescending(p => p.Value)
                             .ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                {
                    reply.Tags.Add(new TagCount() { Tag = pair.Key, Count = pair.Value });
                }

                reply.Total = reply.Tags.Count;

                return Task.FromResult(reply);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to list session tags", exc);

                return Task.FromResult(new SessionTagsReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to list session tags: {exc.Message}" }
                    }
                });
            }
        }

        #endregion
    }
}
