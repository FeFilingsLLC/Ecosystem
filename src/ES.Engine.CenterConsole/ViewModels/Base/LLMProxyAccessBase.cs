using Fe.Core;
using Fe.Core.Registry;
using ES.Engine.CenterConsole.Client;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels.Base
{
    public class LLMProxyAccessBase : EngineAPIAccessBase
    {
        #region Members
        ILLMProxyClient _proxyClient;
        #endregion

        #region Properties

        /// <summary>
        /// RPC address
        /// </summary>
        public string LLMProxyRPCAddress
        {
            get
            {
                GlobalRegistry.TryGetValue(Constants.LLM_PROXY_ADDRESS_KEY, out string rpcAdd);

                return rpcAdd;
            }

            set
            {
                GlobalRegistry.TrySetValue(Constants.LLM_PROXY_ADDRESS_KEY, value);

                OnPropertyChanged();
            }
        }

        public int LLMProxyRPCPort
        {
            get
            {
                GlobalRegistry.TryGetValue(Constants.LLM_PROXY_PORT_KEY, out string rpcPort);
                if (int.TryParse(rpcPort, out int port))
                    return port;
                return 0;
            }
            set
            {
                GlobalRegistry.TrySetValue(Constants.LLM_PROXY_PORT_KEY, value.ToString());

                OnPropertyChanged();
            }
        }

        public ILLMProxyClient ProxyClient
        {
            get
            {
                if (_proxyClient == null)
                    OpenClient();

                return _proxyClient;
            }
        }
        #endregion

        #region Constructor
        public LLMProxyAccessBase(BaseViewModel parent) : base(parent)
        {

        }
        #endregion

        #region Methods
        bool OpenClient()
        {
            try
            {
                _proxyClient = new LLMRpcClient(LLMProxyRPCAddress, LLMProxyRPCPort);

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to connect to the LLM Proxy server", exc);

                return false;
            }
        }
        #endregion
    }
}
