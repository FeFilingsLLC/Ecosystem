using ES.Engine.Client;
using ES.Engine.Interfaces.Client;
using System;
using System.Collections.Generic;
using System.Text;

namespace ES.Engine
{
    public static class Factory
    {
        #region Methods
        /// <summary>
        /// Get the current active client
        /// </summary>
        public static IESEngineClient GetClient(string rpcAddress, int port)
        {
            return ESEngineClient.GetActiveClient(rpcAddress, port);
        }
        #endregion
    }
}
