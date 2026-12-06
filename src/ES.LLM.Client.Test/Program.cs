using Corvus.Json;
using ES.LLM.RpcWrapper;
using ES.LLM.RpcWrapper.Service;
using Fe.Attributes;
using Fe.Core;
using Fe.Core.Registry;
using Fe.Linux;

namespace ES.LLM.Client.Test
{
    internal class Program
    {
        #region Members

        #endregion

        #region EntryPoint
        static void Main(string[] args)
        {
            // Linux components
            ClassRegistration.RegisterLinuxComponents();

            if (!GlobalRegistry.TryGetValue(AttributeIDs.LLM_PROXY_SERVICE_IP, out string rpcAddress))
            {
                Logging.Error("LLM RPC address not found in registry.");
                return;
            }

            if (!GlobalRegistry.TryGetValue(AttributeIDs.LLM_PROXY_SERVICE_PORT, out string rpcPortString))
            {
                Logging.Error("LLM RPC port not found in registry.");
                return;
            }

            // Run Tests
            RunTests();
        }
        #endregion

        #region Methods

        private static void RunTests()
        {
            // Test 1: Add Model
            if (!TestAddModel())
                return;

            // Test 2: List Model
            if (!TestListModels())
                return;

            // Test 3: Add MCP
            if (!TestAddMCP())
                return;

            // Test 4: List MCPs
            if (!TestListMCPs())
                return;

            // Test 1: Chat completion
            if (!TestChatCompletion())
                return;

            // Test 2: Test tool usage
            if (!TestToolUsage())
                return;
        }

        #region Tests
        private static bool TestAddModel()
        {
            try
            {

            }
            catch (Exception exc)
            {
                Logging.Error("TestAddModel failed.", exc);

                return false;
            }

            return true;
        }

        private static bool TestListModels()
        {
            try
            {

            }
            catch (Exception exc)
            {
                Logging.Error("TestListModels failed.", exc);

                return false;
            }

            return true;
        }

        private static bool TestAddMCP()
        {
            try
            {

            }
            catch (Exception exc)
            {
                Logging.Error("TestAddMCP failed.", exc);

                return false;
            }

            return true;
        }

        private static bool TestListMCPs()
        {
            try
            {

            }
            catch (Exception exc)
            {
                Logging.Error("TestListMCPs failed.", exc);

                return false;
            }

            return true;
        }

        private static bool TestChatCompletion()
        {
            try
            {

            }
            catch (Exception exc)
            {
                Logging.Error("TestChatCompletion failed.", exc);

                return false;
            }

            return true;
        }

        private static bool TestToolUsage()
        {
            try
            {

            }
            catch (Exception exc)
            {
                Logging.Error("TestToolUsage failed.", exc);

                return false;
            }

            return true;
        }
        #endregion

        #endregion
    }
}
