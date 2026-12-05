using ES.Engine;
using ES.Engine.Interfaces.Client;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Linux.TestSuite
{
    internal class TestBaseModel
    {
        #region Members
        private static IESEngineClient? _client;
        #endregion

        #region Properties
        protected static IESEngineClient Client
        {
            get
            {
                if (_client == null)
                    _client = Factory.GetClient("127.0.0.1", 59898);

                return _client;
            }
        }
        #endregion
    }
}
