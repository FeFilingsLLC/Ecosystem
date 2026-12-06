using Fe.Attributes;
using Fe.Core;
using Fe.Core.Interfaces.NeuralNets;
using ES.Engine;
using ES.Engine.Interfaces.Client;
using ES.Linux.TestSuite.Tests.Attributes;
using ES.MockNetworkHandler.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using static ES.Proto.Engine.esengine;

namespace ES.Linux.TestSuite.Tests
{
    [ESTestContainer("esengineTests")]
    internal class esengineTests : TestBaseModel
    {
        #region Members

        #endregion

        #region Properties

        private static INetworkManager MockHandler { get; } = new NetworkManager();
        #endregion

        [ESTestCase("HelloWorld", "Just say hello world")]
        public static bool HelloWorldTest()
        {
            Logging.Info("Hello World");

            return true;
        }

        [ESTestCase("esengineConnectionTest", "Test ability to connect")]
        public static bool esengineConnectionTest()
        {
            try
            {
                if (Client == null)
                    throw new Exception("Client is null");

                var res = Client.Ping();

                if (res == false)
                    throw new Exception("Ping failed");
            }
            catch (Exception exc)
            {
                Logging.Error("Failed esengineConnectionTest", exc);

                return false;
            }

            return true;
        }
    }
}
