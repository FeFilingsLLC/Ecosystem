using ES.LLM.Client;
using ES.Proto.Agents;
using ES.Proto.Engine;
using ES.Proto.LLM;
using ES.Proto.Skills;
using ES.Proto.Tools;
using Fe.Core;
using Fe.LLM.Shared.Interfaces;
using Grpc.Core;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FPC = Fe.Proto.Clients;

namespace ES.Engine.Service
{
    /// <summary>
    /// Tool inventory for the engine service.
    ///
    /// Two sources, and they are not equivalent. The engine's own tools it knows
    /// exactly. MCP tools belong to whichever LLM proxy the AGENT is connected to,
    /// so the answer is read from that agent's own connection rather than from some
    /// global list — what comes back is what that agent would really be handed.
    ///
    /// An agent with no connection gets the engine's own tools only. That is the
    /// truthful answer, not a failure, and the status says so.
    ///
    /// This exists so a client can offer a real list to choose from instead of
    /// asking the operator to type tool names from memory, where a typo is silent.
    /// </summary>
    public partial class ESEngineImpl
    {
        /// <summary>
        /// The tools an agent could be given: the engine's own, plus the MCP tools
        /// reachable through that agent's proxy connection.
        /// </summary>
        public override Task<ToolListReply> GetToolList(ToolListRequest request, ServerCallContext context)
        {
            try
            {
                string agentId = request?.Agentid ?? string.Empty;

                Agent agent = null;

                lock (_agents)
                {
                    if (!string.IsNullOrEmpty(agentId))
                    {
                        _agents.TryGetValue(agentId, out agent);
                    }
                    else
                    {
                        foreach (Agent candidate in _agents.Values)
                        {
                            agent = candidate;

                            break;
                        }
                    }
                }

                ToolListReply reply = new ToolListReply()
                {
                    Status = new FPC.Status() { Success = true }
                };

                // The engine's own tools. Present only when there are skills to act
                // on, which is the same condition the worker uses to decide.
                bool anySkills = false;
                bool anyScripts = false;

                if (_skills != null)
                {
                    List<SkillSummary> summaries = _skills.List();

                    anySkills = summaries.Count > 0;
                    anyScripts = summaries.Exists(s => s.Scriptcount > 0);
                }

                foreach (KeyValuePair<string, AgentWorkerThread.ToolBinding> pair in
                    AgentWorkerThread.LocalToolBindings(anySkills, anyScripts))
                {
                    reply.Tools.Add(new AgentTool()
                    {
                        Name = pair.Value.Tool.Name,
                        Description = pair.Value.Tool.Description,
                        Source = AgentWorkerThread.LOCAL_TOOL_HOST
                    });
                }

                // The GRANTS, offered as rows of their own. A grant is not a tool — `file_read` covers two
                // tools, `file_edit` two more, and `terminal_push_main` is a permission no tool answers to —
                // but the console ticks from THIS list, so a grant that is not here can be withheld and
                // never given. They used to surface only once already set, as "set but not currently
                // offered", which is exactly where a new permission would have been invisible.
                foreach (Tool grant in AgentWorkerThread.GrantChecklist())
                {
                    if (ContainsTool(reply, grant.Name))
                        continue;

                    reply.Tools.Add(new AgentTool()
                    {
                        Name = grant.Name,
                        Description = grant.Description,
                        Source = AgentWorkerThread.LOCAL_TOOL_HOST
                    });
                }

                // MCP tools, from this agent's own proxy connection.
                if (agent != null && agent.LlmProxy.Count > 0)
                {
                    // ⚠️ Resolve through the engine's own catalog (ProxyClients), never the stored selection: that
                    // selection carries no URL, so building the client from it raw addressed "http://" and every
                    // tool-list refresh logged "Failed to get MCP list ... The hostname could not be parsed" — a
                    // stack trace per console poll, for an MCP list that comes back empty either way.
                    ILLMProxyClient proxy = ProxyClients.ForAgent(agent.LlmProxy[0]);

                    IList<string> mcpIds = proxy == null ? null : proxy.GetMCPList();

                    if (mcpIds != null)
                    {
                        foreach (string mcpId in mcpIds)
                        {
                            MCPInfo mcpInfo = proxy.GetMCPInfo(mcpId);

                            if (mcpInfo == null)
                                continue;

                            foreach (Tool tool in mcpInfo.Tools)
                            {
                                if (tool == null || string.IsNullOrEmpty(tool.Name))
                                    continue;

                                if (ContainsTool(reply, tool.Name))
                                    continue;

                                reply.Tools.Add(new AgentTool()
                                {
                                    Name = tool.Name,
                                    Description = tool.Description,
                                    Source = mcpId
                                });
                            }
                        }
                    }
                }
                else if (agent == null)
                {
                    reply.Status.Messages.Add(string.IsNullOrEmpty(agentId)
                        ? "No agents defined: listing the engine's own tools only"
                        : $"No agent named '{agentId}': listing the engine's own tools only");
                }
                else
                {
                    reply.Status.Messages.Add(
                        $"Agent '{agent.Id}' has no LLM proxy connection: listing the engine's own tools only");
                }

                reply.Status.Messages.Add($"Found {reply.Tools.Count} tool(s)");

                return Task.FromResult(reply);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to list tools", exc);

                return Task.FromResult(new ToolListReply()
                {
                    Status = new FPC.Status()
                    {
                        Success = false,
                        Messages = { $"Failed to list tools: {exc.Message}" }
                    }
                });
            }
        }

        /// <summary>
        /// Whether a tool name is already in the reply. Names are matched the way the
        /// worker matches them, so the list cannot show a duplicate the tool table
        /// would treat as one entry.
        /// </summary>
        private static bool ContainsTool(ToolListReply reply, string name)
        {
            foreach (AgentTool tool in reply.Tools)
            {
                if (string.Equals(tool.Name, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }
}
