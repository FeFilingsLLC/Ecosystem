using ES.Proto.Agents;
using ES.Proto.Engine;
using ES.Proto.LLM;
using Fe.Core;
using Grpc.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FPC = Fe.Proto.Clients;

namespace ES.Engine.Service
{
    /// <summary>
    /// The engine's list of LLM proxy services, over RPC.
    ///
    /// An agent does not name an endpoint. It selects entries from this list by
    /// id, so what an engine can reach is decided in one place, and a change to
    /// where a proxy lives is one edit rather than one per agent.
    /// </summary>
    public partial class ESEngineImpl
    {
        #region Members

        private static ProxyCatalog _proxies = null;

        #endregion

        #region Properties

        /// <summary>The catalog, or null if it could not be created.</summary>
        internal static ProxyCatalog Proxies => _proxies;

        #endregion

        #region Initialization

        /// <summary>
        /// Read the stored list and report anything an agent references that is
        /// no longer in it. That mismatch would otherwise surface as a puzzling
        /// failure at the start of a run instead of at startup.
        /// </summary>
        private void InitializeProxies()
        {
            try
            {
                _proxies = ProxyCatalog.CreateDefault();

                int count = _proxies.Load();

                Logging.Info($"LLM proxy services available to this engine: {count} ({_proxies.FilePath})");

                foreach (KeyValuePair<string, Agent> entry in _agents)
                {
                    // Logged at ERROR, not Warning: the engine service runs at
                    // LoggingLevel.Error in Release, so a Warning here would never be
                    // seen — and this is not incidental, it is an agent that cannot run.
                    foreach (string missing in MissingProxies(entry.Value))
                    {
                        Logging.Error($"Agent [{entry.Key}] selects LLM proxy [{missing}], which is not in this engine's list. "
                                      + "Runs for that agent will fail until it is added or the agent is changed.");
                    }

                    // A selection with no connection id names a service but no model
                    // on it, and the proxy asks the CONNECTION's model — so the run
                    // has nothing to call. Silent otherwise, and confusing: the agent
                    // looks configured.
                    foreach (LLMProxyConnection connection in entry.Value?.LlmProxy ?? Enumerable.Empty<LLMProxyConnection>())
                    {
                        if (string.IsNullOrWhiteSpace(connection.Proxyconnectionid))
                        {
                            Logging.Error($"Agent [{entry.Key}] selects LLM proxy [{connection.Id}] but no model on it "
                                          + "(no proxy connection id). Runs for that agent will fail until a model is ticked.");
                        }
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to initialize the LLM proxy list", exc);
            }
        }

        #endregion

        #region Helpers

        /// <summary>
        /// The proxy ids an agent selects that this engine does not have.
        /// </summary>
        private static List<string> MissingProxies(Agent agent)
        {
            List<string> missing = new List<string>();

            if (agent == null || agent.LlmProxy == null || _proxies == null)
                return missing;

            foreach (LLMProxyConnection connection in agent.LlmProxy)
            {
                if (string.IsNullOrWhiteSpace(connection.Id))
                {
                    missing.Add("(no id)");

                    continue;
                }

                if (!_proxies.Contains(connection.Id))
                    missing.Add(connection.Id);
            }

            return missing;
        }

        /// <summary>
        /// Agents that still select an entry. Used to refuse a delete rather than
        /// silently leaving agents that cannot run.
        /// </summary>
        private List<string> AgentsUsingProxy(string id)
        {
            List<string> users = new List<string>();

            if (string.IsNullOrWhiteSpace(id))
                return users;

            foreach (KeyValuePair<string, Agent> entry in _agents)
            {
                if (entry.Value?.LlmProxy == null)
                    continue;

                if (entry.Value.LlmProxy.Any(c => string.Equals(c.Id, id.Trim(), StringComparison.OrdinalIgnoreCase)))
                    users.Add(entry.Key);
            }

            return users;
        }

        private static FPC.Status FailedStatus(string message) =>
            new FPC.Status() { Success = false, Messages = { message } };

        #endregion

        #region RPC

        /// <summary>
        /// The proxy services this engine is allowed to use.
        /// </summary>
        public override Task<LLMProxyListReply> GetLLMProxyList(LLMProxyListRequest request, ServerCallContext context)
        {
            try
            {
                if (_proxies == null)
                {
                    return Task.FromResult(new LLMProxyListReply()
                    {
                        Status = FailedStatus("This engine has no LLM proxy list")
                    });
                }

                LLMProxyListReply reply = new LLMProxyListReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = true,
                        Messages = { $"Found {_proxies.List().Count} LLM proxy service(s)" }
                    }
                };

                reply.Proxies.AddRange(_proxies.List());

                return Task.FromResult(reply);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to list the engine's LLM proxy services", exc);

                return Task.FromResult(new LLMProxyListReply()
                {
                    Status = FailedStatus($"Failed to list LLM proxy services: {exc.Message}")
                });
            }
        }

        /// <summary>
        /// Add an entry. Refused when the id is taken, so an add can never quietly
        /// replace the endpoint of something agents are already using.
        /// </summary>
        public override Task<LLMProxyReply> AddLLMProxy(SaveLLMProxyRequest request, ServerCallContext context)
        {
            try
            {
                if (_proxies == null)
                    return Task.FromResult(new LLMProxyReply() { Status = FailedStatus("This engine has no LLM proxy list") });

                if (request == null || request.Proxy == null)
                    return Task.FromResult(new LLMProxyReply() { Status = FailedStatus("No proxy entry was supplied") });

                LLMConnection entry = request.Proxy.Clone();

                if (!_proxies.TryAdd(entry, out string error))
                {
                    return Task.FromResult(new LLMProxyReply()
                    {
                        Status = FailedStatus($"Could not add LLM proxy [{entry.Id}]: {error}")
                    });
                }

                Logging.Info($"Added LLM proxy service [{entry.Id}] -> {entry.Url}");

                return Task.FromResult(new LLMProxyReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = true,
                        Messages = { $"Added LLM proxy [{entry.Id}]" }
                    },
                    Id = entry.Id
                });
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to add an LLM proxy service", exc);

                return Task.FromResult(new LLMProxyReply() { Status = FailedStatus($"Failed to add LLM proxy: {exc.Message}") });
            }
        }

        /// <summary>
        /// Change an entry in place. The id is the key an agent stores, so this
        /// cannot rename: agents selecting it keep working, and now talk to the
        /// new address.
        /// </summary>
        public override Task<LLMProxyReply> UpdateLLMProxy(SaveLLMProxyRequest request, ServerCallContext context)
        {
            try
            {
                if (_proxies == null)
                    return Task.FromResult(new LLMProxyReply() { Status = FailedStatus("This engine has no LLM proxy list") });

                if (request == null || request.Proxy == null)
                    return Task.FromResult(new LLMProxyReply() { Status = FailedStatus("No proxy entry was supplied") });

                LLMConnection entry = request.Proxy.Clone();

                if (!_proxies.TryUpdate(entry, out string error))
                {
                    return Task.FromResult(new LLMProxyReply()
                    {
                        Status = FailedStatus($"Could not update LLM proxy [{entry.Id}]: {error}")
                    });
                }

                Logging.Info($"Updated LLM proxy service [{entry.Id}] -> {entry.Url}");

                return Task.FromResult(new LLMProxyReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = true,
                        Messages = { $"Updated LLM proxy [{entry.Id}]" }
                    },
                    Id = entry.Id
                });
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to update an LLM proxy service", exc);

                return Task.FromResult(new LLMProxyReply() { Status = FailedStatus($"Failed to update LLM proxy: {exc.Message}") });
            }
        }

        /// <summary>
        /// Remove an entry. Refused while an agent still selects it: deleting it
        /// would leave that agent unable to run at all, and the caller is told
        /// which agents are in the way rather than just "no".
        /// </summary>
        public override Task<LLMProxyReply> DeleteLLMProxy(DeleteLLMProxyRequest request, ServerCallContext context)
        {
            try
            {
                if (_proxies == null)
                    return Task.FromResult(new LLMProxyReply() { Status = FailedStatus("This engine has no LLM proxy list") });

                string id = request == null ? null : request.Id;

                if (string.IsNullOrWhiteSpace(id))
                    return Task.FromResult(new LLMProxyReply() { Status = FailedStatus("An id is required") });

                List<string> users = AgentsUsingProxy(id);

                if (users.Count > 0)
                {
                    LLMProxyReply refusal = new LLMProxyReply()
                    {
                        Status = FailedStatus(
                            $"LLM proxy [{id}] is still selected by {users.Count} agent(s): {string.Join(", ", users)}. "
                            + "Remove it from those agents first."),
                        Id = id
                    };

                    refusal.Usedbyagents.AddRange(users);

                    return Task.FromResult(refusal);
                }

                if (!_proxies.TryDelete(id, out string error))
                {
                    return Task.FromResult(new LLMProxyReply()
                    {
                        Status = FailedStatus($"Could not remove LLM proxy [{id}]: {error}"),
                        Id = id
                    });
                }

                Logging.Info($"Removed LLM proxy service [{id}]");

                return Task.FromResult(new LLMProxyReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = true,
                        Messages = { $"Removed LLM proxy [{id}]" }
                    },
                    Id = id
                });
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to remove LLM proxy [{request?.Id}]", exc);

                return Task.FromResult(new LLMProxyReply() { Status = FailedStatus($"Failed to remove LLM proxy: {exc.Message}") });
            }
        }

        #endregion
    }
}