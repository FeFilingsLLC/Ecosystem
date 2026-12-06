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
    public class EngineAPIAccessBase : BaseViewModel
    {
        #region Constants
        private const string NO_CONNECTION_MSG = "No Connection";
        #endregion

        #region Members
        /// <summary>
        /// Ping result display text
        /// </summary>
        private static string _pingResultText = "";

        /// <summary>
        /// Application connected status
        /// </summary>
        private static bool _isConnected = false;

        /// <summary>
        /// ES Engine Client
        /// </summary>
        private static IEngineClient _client;
        #endregion

        #region Properties
        /// <summary>
        /// RPC address
        /// </summary>
        public string RPCAddressText
        {
            get
            {
                GlobalRegistry.TryGetValue(Constants.ENGINE_RPC_ADDRESS_KEY, out string rpcAdd);
                GlobalRegistry.TryGetValue(Constants.ENGINE_RPC_PORT_KEY, out string rpcPort);

                return $"{rpcAdd}:{rpcPort}";
            }

            set
            {
                string[] parts = value.Split(":");

                if (parts.Length != 2)
                    return;

                GlobalRegistry.TrySetValue(Constants.ENGINE_RPC_ADDRESS_KEY, parts[0]);
                GlobalRegistry.TrySetValue(Constants.ENGINE_RPC_PORT_KEY, parts[1]);

                OnPropertyChanged();
            }
        }

        /// <summary>
        /// Current display text
        ///  for ping result
        /// </summary>
        public string PingResultText
        {
            get => _pingResultText;
            set
            {
                if (_pingResultText == value)
                    return;

                _pingResultText = value;

                OnPropertyChanged();
            }
        }

        /// <summary>
        /// Connected to esengine
        ///  service flag
        /// </summary>
        public bool IsConnected
        {
            get => _isConnected;
            set
            {
                SetProperty(ref _isConnected, value);
            }
        }

        /// <summary>
        /// Get the esengine Client
        /// </summary>
        protected IEngineClient ESengineClient
        {
            get
            {
                if (!GetClient())
                    throw new Exception("No esengine Client available");

                return _client;
            }
        }
        #endregion

        #region Constructor
        public EngineAPIAccessBase(BaseViewModel parent) : base(parent)
        {

        }
        #endregion

        #region Methods
        /// <summary>
        /// Get client safely
        /// </summary>
        /// <returns></returns>
        private bool GetClient()
        {
            if (_client != null)
                return true;

            try
            {
                if (!GlobalRegistry.TryGetValue(Constants.ENGINE_RPC_ADDRESS_KEY, out string rpcAddress))
                    throw new Exception("No RPC address found in registry");

                if (!GlobalRegistry.TryGetValue(Constants.ENGINE_RPC_PORT_KEY, out string rpcPort))
                    throw new Exception("No RPC port found in registry");

                _client = EngineClient.GetActiveClient(rpcAddress, int.Parse(rpcPort));

                if (_client == null)
                    throw new Exception("Factory returned null client");

                ApplicationStatusColor = Colors.ENGINE_CLIENT_MINUS_PING;

            }
            catch (Exception exc)
            {
                Logging.Error(exc);

                return false;
            }

            return true;
        }

        /// <summary>
        /// Ping the esengine Server
        ///  and update the connection
        ///  status
        /// </summary>
        protected async void PingServer()
        {
            PingResultText = "Pinging...";

            string resMsg = "Yay!!!";

            try
            {
                if (ESengineClient == null)
                    throw new Exception("No ES engine client");

                if (!ESengineClient.Ping())
                    throw new Exception("Client returned failed ping");

                IsConnected = true;

                ApplicationStatusColor = Colors.POSITIVE_STATUS;
            }
            catch (Exception exc)
            {
                resMsg = NO_CONNECTION_MSG;

                ApplicationStatusColor = Colors.NEGATIVE_STATUS;

                IsConnected = false;

                Logging.Error($"Exception during ping to client: {exc.Message}");

                Logging.Error(resMsg);
            }

            PingResultText = resMsg;
        }

        protected void TryConnect(object state)
        {
            if (_isConnected)
                return;

            PingServer();
        }
        #endregion
    }
}
