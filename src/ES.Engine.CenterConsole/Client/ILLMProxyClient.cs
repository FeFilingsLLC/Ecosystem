using ES.Proto.Agents;
using ES.Proto.Chat;
using ES.Proto.LLM;
using Fe.Proto.Clients;
using Fe.Proto.Config;
using System.Collections.Generic;

namespace ES.Engine.CenterConsole.Client
{
    public interface ILLMProxyClient
    {
        #region Properties

        #endregion

        #region Methods
        PingReply Ping();
        MCPInfo GetMCPInfo(string mcpId);
        IList<string> GetMCPList();
        bool AddMCPInfo(string url, string name, IEnumerable<Tool> tools);
        bool RemoveMCPInfo(string mcpId);
        bool CallMCP(string mcpId, string mcpToolName, Configuration config, out string output);

        LLMConnection GetLLMConnection(string connectionId);
        bool AddLLMConnection(string url, string model, string apiKey, Configuration config);
        bool RemoveLLMConnection(string connectionId);
        IList<string> GetLLMConnectionList();

        // Chat methods
        ChatReply Chat(Prompt prompt, string llmConnectionId);
        ChatReply Chat(ChatHistory primer, string llmConnectionId, Prompt prompt);

        // Image generation uses the connection selected for that purpose, never the chat fallback.
        GenerateImageReply GenerateImage(string prompt, string size, int n, string imageConnectionId);
        #endregion
    }
}
