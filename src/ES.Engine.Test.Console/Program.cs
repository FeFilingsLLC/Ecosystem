// A test project for the ES.Engine harness
using ES.Engine.Service;
using ES.Proto.Agents;
using ES.Proto.Engine;
using ES.Proto.LLM;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.Interfaces.Logging;
using Fe.Core.Interfaces.Registry;
using Fe.Proto.Clients;
using Fe.Proto.Config;
using Fe.Proto.TimeKeeping;
using OpenAI.Batch;
using System;
using System.IO;
using static ES.Engine.Test.Console.Utils;

namespace ES.Engine.Test.Console
{
    public class Program
    {
        #region Members
        static Dictionary<string, string> _configuration;
        static ESEngineImpl _impl;

        #region TestParameters
        static ToolList _tools = new ToolList()
        {
            Tools =
            {
                new Tool()
                {
                   Id = "repeater",
                    Name = "Repeater Tool",
                    Inputs = new Configuration()
                    {
                        Pairs =
                        {
                            new ConfigPair() { Key = "input", Value = "string" }
                        }
                    },
                    Description = "Echo your input",
                }
            }
        };
        #endregion

        #region TestParams
        static Agent? _pulledDefinition = null;
        static LLMProxyConnection? _pulledConn = null;
        #endregion

        #endregion

        #region Entry
        public static void Main(string[] args)
        {
            // File system impl
            ClassRegistry.RegisterSingleton<IFileSystem>(typeof(TestConsoleFileSystem));
            
            // Logger impl
            ClassRegistry.RegisterSingleton<ILogger>(typeof(TestConsoleLogger));

            // Registry impl
            ClassRegistry.RegisterSingleton<IRegistry>(typeof(TestConsoleRegistry));

            // Load Configuration for the test console
            if (!LoadConfiguration())
                return;

            // Create mock ES Engine Configuration file
            if (!CreateESEngineConfig())
                return;

            // Create LLM Proxy Connections file
            if (!CreateESEngineLLMProxyConnectionsFile())
                return;

            // Create ES Engine Tools file
            if (!CreateESEngineToolsFile())
                return;

            // Create ES Engine Agents file
            if (!CreateESEngineAgentsFile())
                return;

            // Set up the engine
            _impl = new ESEngineImpl();

            // We can get agent info
            if(!TestAgentExists())
                return;

            // The agent can connect to the LLM Proxy
            if (!TestLLMProxyIsAvailable())
                return;

            // The agent can run a loop and process requests
            if (!TestAgentLoop())
                return;
        }
        #endregion

        #region Methods

        #region Setup

        #region TestConsole Configuration
        /// <summary>
        /// Test console configuration
        /// </summary>
        /// <returns></returns>
        static bool LoadConfiguration()
        {
            try
            {
                if (!File.Exists(CONFIG_FILE_NAME))
                    BuildAndSaveDefaultConfiguration();

                Configuration cfg = Configuration.Parser.ParseJson(File.ReadAllText(CONFIG_FILE_NAME));

                foreach (var pair in cfg.Pairs)
                {
                    if (_configuration.ContainsKey(pair.Key))
                        Logging.Warn($"Duplicate configuration key found: {pair.Key}. Overwriting previous value.");

                    _configuration.Add(pair.Key, pair.Value);
                }

            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to load config", exc);

                return false;
            }

            return true;
        }

        /// <summary>
        /// Create the test console configuration
        /// file with default values
        /// </summary>
        static void BuildAndSaveDefaultConfiguration()
        {
            try
            {
                Configuration defaultCfg = new Configuration();

                // Local host by default
                defaultCfg.Pairs.Add(new ConfigPair()
                {
                    Key = LLM_PROXY_URL,
                    Value = "127.0.0.1:11434"
                });

                // No API key by default
                defaultCfg.Pairs.Add(new ConfigPair()
                {
                    Key = LLM_API_KEY,
                    Value = ""
                });

                // Model name is default_model
                defaultCfg.Pairs.Add(new ConfigPair()
                {
                    Key = MODEL_NAME,
                    Value = "default_model"
                });

                File.WriteAllText(CONFIG_FILE_NAME, defaultCfg.ToString());
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to build and save default configuration file", exc);
            }
        }
        #endregion

        #region ES Engine Configuration
        static bool CreateESEngineConfig()
        {
            try
            {
                // File system
                IFileSystem fileSystem = ClassRegistry.GetStaticInstance<IFileSystem>();

                // Create a mock ES Engine configuration file in the local app data folder
                string fullPath = Path.Combine(fileSystem.LocalAppData, CONFIG_FILE_NAME);

                Configuration mockCofg = new Configuration();
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to create mock ES Engine configuration file", exc);

                return false;
            }
            return true;
        }
        #endregion

        #region ESEngine Agents
        static bool CreateESEngineAgentsFile()
        {
            try
            {
                // File system
                IFileSystem fileSystem = ClassRegistry.GetStaticInstance<IFileSystem>();

                // Create a mock ES Engine agents file in the local app data folder
                string fullPath = Path.Combine(fileSystem.LocalAppData, ESEngineImpl.AGENTS_LIST_FILE);

                // Get the tool ids
                List<string> allTools = new List<string>();
                foreach (var tool in _tools.Tools)
                    allTools.Add(tool.Id);

                // Default agent with all tools and a default system prompt
                Agent defaultAgent = new Agent()
                {
                    SystemPrompt = new Prompt()
                    {
                        Id = "defaultSysPrompt",
                        Tag = "Assistant",
                        Text = "You are a helpful assistant."
                    },
                    Description = "Default agent for the engine",
                    Id = "defaultAgent",
                    LlmProxy =
                    {
                        new LLMProxyConnection()
                        {
                            Id = "defaultLLMProxy",
                            Url = "http://127.0.0.1:11434",
                            Model = "defaultModel",
                            Tag = "defaults"
                        }
                    },
                    Name = "Default Agent",
                    ToolIds = { allTools }
                };

                var agentList = new AgentList();

                agentList.Agents.Add(defaultAgent);

                File.WriteAllText(fullPath, agentList.ToString());
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to create mock ES Engine agents file", exc);

                return false;
            }
            return true;
        }
        #endregion

        #region ESEngine LLMProxy Connections
        static bool CreateESEngineLLMProxyConnectionsFile()
        {
            try
            {
                // File system
                IFileSystem fileSystem = ClassRegistry.GetStaticInstance<IFileSystem>();

                // Create a mock ES Engine LLMProxy connections file in the local app data folder
                string fullPath = Path.Combine(fileSystem.LocalAppData, ESEngineImpl.LLM_PROXYS);
                var llmProxyList = new LLMProxyConnectionList();
                llmProxyList.Connections.Add(new LLMProxyConnection()
                {
                    Id = "defaultLLMProxy",
                    Url = "http://127.0.0.1:11434",
                    Model = "defaultModel",
                    Tag = "defaults"
                });
                File.WriteAllText(fullPath, llmProxyList.ToString());
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to create mock ES Engine LLMProxy connections file", exc);

                return false;
            }

            return true;

        }
        #endregion

        #region ESEngine Tools
        static bool CreateESEngineToolsFile()
        {
            try
            {
                // File system
                IFileSystem fileSystem = ClassRegistry.GetStaticInstance<IFileSystem>();

                // Create a mock ES Engine tools file in the local app data folder
                string fullPath = Path.Combine(fileSystem.LocalAppData, ESEngineImpl.TOOLS_LIST_FILE);

                File.WriteAllText(fullPath, _tools.ToString());
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to create mock ES Engine tools file", exc);

                return false;
            }
            return true;
        }
        #endregion

        #endregion

        #region Tests
        static bool TestAgentExists()
        {
            try
            {
                // Request
                AgentRequest request = new AgentRequest()
                {
                    Clientid = new ClientId() { Id = "testClient" },
                    Agentid = "defaultAgent",
                    Timestamp = new TimeStamp() { Unixtime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() }
                };

                // Simulate an RPC call coming in
                var agentInfo = _impl.GetAgentInfo(request, null).Result;

                if (agentInfo == null || agentInfo.Info == null)
                {
                    Logging.Error("Agent info is null or agent is null");

                    return false;
                }

                // Should match the id
                if (!agentInfo.Info.AgentDefinition.Id.Equals("defaultAgent"))
                {
                    Logging.Error($"Agent id mismatch. Expected: defaultAgent, Got: {agentInfo.Info.AgentDefinition.Id}");

                    return false;
                }

                if (!agentInfo.Info.AgentDefinition.Name.Equals("Default Agent"))
                {
                    Logging.Error($"Agent name mismatch. Expected: Default Agent, Got: {agentInfo.Info.AgentDefinition.Name}");

                    return false;
                }

                if (!agentInfo.Info.AgentDefinition.Description.Equals("Default agent for the engine"))
                {
                    Logging.Error($"Agent description mismatch. Expected: Default agent for the engine, Got: {agentInfo.Info.AgentDefinition.Description}");
                    return false;
                }

                if (agentInfo.Info.AgentDefinition.ToolIds.Count != _tools.Tools.Count)
                {
                    Logging.Error($"Agent tool count mismatch. Expected: {_tools.Tools.Count}, Got: {agentInfo.Info.AgentDefinition.ToolIds.Count}");
                    return false;
                }

                if (agentInfo.Info.AgentDefinition.LlmProxy.Count != 1)
                {
                    Logging.Error($"Agent LLMProxy count mismatch. Expected: 1, Got: {agentInfo.Info.AgentDefinition.LlmProxy.Count}");
                    return false;
                }

                _pulledConn = agentInfo.Info.AgentDefinition.LlmProxy[0];

                if (!_pulledConn.Id.Equals("defaultLLMProxy"))
                {
                    Logging.Error($"Agent LLMProxy id mismatch. Expected: defaultLLMProxy, Got: {_pulledConn.Id}");
                    return false;
                }

                if (!_pulledConn.Url.Equals(@"http://127.0.0.1:11434"))
                {
                    Logging.Error($"Agent LLMProxy url mismatch. Expected: http://127.0.0.1:11434 Recieved: {_pulledConn.Url}");
                    return false;
                }

                if (!_pulledConn.Model.Equals("defaultModel"))
                {
                    Logging.Error($"Agent LLMProxy model mismatch. Expected: defaultModel Recieved: {_pulledConn.Model}");
                    return false;
                }

                if (!_pulledConn.Tag.Equals("defaults"))
                {
                    Logging.Error($"Agent LLMProxy tag mismatch. Expected: defaults Recieved: {_pulledConn.Tag}");
                    return false;
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to test agent existence", exc);

                return false;
            }

            return true;
        }

        static bool TestLLMProxyIsAvailable()
        {
            try
            {

            }
            catch (Exception exc)
            {
                Logging.Error("Failed to test LLMProxy availability", exc);

                return false;
            }

            return true;
        }

        static bool TestAgentLoop()
        {
            try
            {
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to test agent loop", exc);

                return false;
            }

            return true;
        }
        #endregion

        #endregion
    }
}