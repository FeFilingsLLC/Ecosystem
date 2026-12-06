using ES.Proto.Agents;
using ES.Proto.LLM;
using Fe.Core;
using Fe.Proto.Config;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;

namespace ES.LLM.RpcWrapper.Service
{
    internal class McpWrapperClient
    {
        #region Members
        MCPInfo _mcpInfo;

        McpClient _mcpClient = null;
        #endregion

        #region Properties

        #endregion

        #region Constructor
        public McpWrapperClient(MCPInfo info)
        {
            _mcpInfo = info;

            try
            {
                HttpClientTransportOptions transportOptions = new HttpClientTransportOptions()
                {
                    Endpoint = new Uri(_mcpInfo.Url),
                };
                IClientTransport clientTransport = new HttpClientTransport(transportOptions);

                McpClientOptions clientOptions = new McpClientOptions()
                {
                    ClientInfo = new Implementation()
                    {
                        Name = "ES.LLM.RpcWrapper",
                        Version = "1.0.0"
                    }
                };

                _mcpClient = McpClient.CreateAsync(clientTransport, clientOptions).Result;
            }
            catch (Exception exc)
            {
                // Log error
                Logging.Error($"Error initializing MCP client: {info.Name} @ {info.Url}", exc);
            }
        }
        #endregion

        #region Methods
        public static async Task<MCPInfo> QueryMCPTool(string url)
        {
            try
            {
                HttpClientTransportOptions transportOptions = new HttpClientTransportOptions()
                {
                    Endpoint = new Uri(url),
                };
                IClientTransport clientTransport = new HttpClientTransport(transportOptions);

                McpClientOptions clientOptions = new McpClientOptions()
                {
                    ClientInfo = new Implementation()
                    {
                        Name = "ES.LLM.RpcWrapper",
                        Version = "1.0.0"
                    }
                };

                var client = McpClient.CreateAsync(clientTransport, clientOptions).Result;

                var name = client.ServerInfo.Name;
                var tools = await client.ListToolsAsync();

                MCPInfo info = new MCPInfo()
                {
                    Name = name,
                    Url = url
                };

                foreach (var tool in tools)
                {
                    Proto.Agents.Tool newTool = new Proto.Agents.Tool()
                    {
                        Description = tool.Description,
                        Id = Guid.NewGuid().ToString(),
                        //Inputs = tool.JsonSchema,
                        Name = tool.Name
                    };

                    info.Tools.Add(newTool);
                }

                return info;
            }
            catch (Exception exc)
            {
                // Log error
                Logging.Error($"Error grabbing mcp info from url {url}", exc);

                return null;
            }
        }

        public bool Call(string toolName, Configuration inputs, out string toolCallResponse)
        {
            if (_mcpClient == null)
            {
                toolCallResponse = "MCP client not initialized.";

                return false;
            }

            try
            {
                var dictInputs = new Dictionary<string, object>();

                foreach (var input in inputs.Pairs)
                    dictInputs[input.Key] = input.Value;

                var res = _mcpClient.CallToolAsync(toolName, dictInputs).Result;

                toolCallResponse = res.StructuredContent.ToString();
            }
            catch (Exception exc)
            {
                // Log error
                Logging.Error($"Error calling MCP: {toolName} @ {_mcpInfo.Name}", exc);

                toolCallResponse = $"Error calling MCP: {exc.Message}";

                return false;
            }

            return true;
        }
        #endregion
    }
}
