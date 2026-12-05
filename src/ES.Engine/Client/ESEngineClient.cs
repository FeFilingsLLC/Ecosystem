using ES.Engine.Interfaces.Client;
using ES.Proto.Agents;
using ES.Proto.Engine;
using ES.Proto.LLM;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces;
using Fe.Core.Interfaces.NeuralNets;
using Fe.Core.Platform;
using Fe.Core.Registry;
using Fe.Core.Serialization;
using Fe.Data.Interfaces;
using Fe.Proto.Attributes;
using Fe.Proto.Clients;
using Fe.Proto.Config;
using Fe.Proto.TimeKeeping;
using Grpc.Core;
using Grpc.Core.Logging;
using Grpc.Net.Client;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ES.Engine.Client
{
    /// <summary>
    /// Client wrapper class
    /// </summary>
    internal class ESEngineClient : IdentifiableBase, IESEngineClient
    {
        #region Constant
#if DEBUG
        private const int REQUEST_TIME_LIMIT_IN_SEC = 5;
#else
        private const int REQUEST_TIME_LIMIT_IN_SEC = 3;
#endif

        #endregion

        #region Members
        string _rpcAddress = string.Empty;
        int _rpcPort = 0;

        private static IDataSource _activeDataSource = null;

        /// <summary>
        /// Only one instance is allowed
        /// </summary>
        private static IESEngineClient _clientSingleton;

        /// <summary>
        /// The open rpc client
        /// </summary>
        private static esengine.esengineClient _rpcClient;

        private static ClientId _clientId = new ClientId() { Id = $"ESEngineClient_{Guid.NewGuid().ToString()}"};
        #endregion

        #region Properties
        esengine.esengineClient OpenClient
        {
            get
            {
                if (_rpcClient == null)
                    Connect();

                return _rpcClient;
            }
        }
        #endregion

        #region Constructor
        private ESEngineClient(string rpcAddress, int port) : base()
        {
            _rpcAddress = rpcAddress;
            _rpcPort = port;

            Connect();
        }

        bool Connect()
        {
            if (!string.IsNullOrEmpty(_rpcAddress) && _rpcPort != 0)
            {
                try
                {
                    // Log
                    Logging.Verbose($"Attempting to create client: {_rpcAddress}:{_rpcPort}");

                    // RPC channel
                    // 32 MB, matching the services: an 8 KB ceiling truncated any
                    // real chat history or tool payload.
                    string address = $"http://{_rpcAddress}:{_rpcPort}";
                    GrpcChannel rpcChannel = GrpcChannel.ForAddress(address, new GrpcChannelOptions()
                    {
                        MaxReceiveMessageSize = 32 * 1024 * 1024,
                        MaxSendMessageSize = 32 * 1024 * 1024
                    });

                    // Create rpc client
                    _rpcClient = new esengine.esengineClient(rpcChannel);

                    // Create the client id
                    _clientId = new ClientId() { Id = Identifier };
                }
                catch (Exception exc)
                {
                    throw new Exception($"Unable to build rpc channel: {exc.Message}\n{exc.StackTrace}");
                }
            }
            else
            {
                Logging.Warn("No rpc address or port found in registry. Unable to connect to engine.");
                return false;
            }

            return true;
        }
        #endregion

        #region Methods
        /// <summary>
        /// Retrieve the active client
        ///  Create one if one does not exist
        /// </summary>
        internal static IESEngineClient GetActiveClient(string rpcAddress, int port)
        {
            if (_clientSingleton == null)
                _clientSingleton = new ESEngineClient(rpcAddress, port);

            return _clientSingleton;
        }

        public bool Ping()
        {
            if (OpenClient == null)
                return false;

            try
            {
                PingReply reply = _rpcClient.Ping(new PingRequest() { Clientid = _clientId });
                return reply != null;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to ping service: {exc.Message}");
            }
            return false;
        }

        public Configuration GetConfiguration(Configuration query)
        {
            try
            {
                ConfigRequest request = new ConfigRequest() {
                    Clientid = _clientId,
                    Config = query,
                    Timestamp = new TimeStamp() { Unixtime = (ulong)DateTime.UtcNow.Ticks }
                };

                ConfigReply reply = OpenClient.GetConfig(request, deadline: DateTime.UtcNow.AddSeconds(REQUEST_TIME_LIMIT_IN_SEC));
                
                if (reply.Status.Success)
                    return reply.Config;

                return new Configuration();
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to get configuration: {exc.Message}");

                _rpcClient = null;
            }
            return null;
        }

        public Configuration SetConfiguration(Configuration config)
        {
            try
            {
                ConfigRequest request = new ConfigRequest()
                {
                    Clientid = _clientId,
                    Config = config,
                    Timestamp = new TimeStamp() { Unixtime = (ulong)DateTime.UtcNow.Ticks }
                };

                ConfigReply reply = OpenClient.SetConfig(request, deadline: DateTime.UtcNow.AddSeconds(REQUEST_TIME_LIMIT_IN_SEC));
                
                if (reply.Status.Success)
                    return reply.Config;

                return new Configuration();
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to set configuration: {exc.Message}");

                _rpcClient = null;
            }

            return new Configuration();
        }

        public Agent GetAgent(string agentId)
        {
            try
            {
                AgentRequest request = new AgentRequest()
                {
                    Clientid = _clientId,
                    Agentid = agentId,
                    Timestamp = new TimeStamp() { Unixtime = (ulong)DateTime.UtcNow.Ticks }
                };

                AgentResponse reply = OpenClient.GetAgentInfo(request, deadline: DateTime.UtcNow.AddSeconds(REQUEST_TIME_LIMIT_IN_SEC));
                
                if (reply.Status.Success)
                    return reply.Info.AgentDefinition;

                return null;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to get agent: {exc.Message}");
                _rpcClient = null;
            }
            return null;
        }

        public async Task<bool> StartAgentOperation(string agentId, string prompt)
        {
            try
            {
                StartAgentRequest request = new StartAgentRequest()
                {
                    Clientid = _clientId,
                    Agentid = agentId,
                    Prompt = new Prompt() { Id = Guid.NewGuid().ToString(), Tag = "user", Text = prompt},
                    Timestamp = new TimeStamp() { Unixtime = (ulong)DateTime.UtcNow.Ticks }
                };
                // No deadline: StartAgent is a server-streaming call that stays open
                // for the whole agent run. The previous 3-5 second deadline aborted
                // the stream almost immediately.
                using (var serverStream = OpenClient.StartAgent(request))
                {
                    while (await serverStream.ResponseStream.MoveNext())
                    {
                        var reply = serverStream.ResponseStream.Current;

                        // Log the operation update
                        if (reply.Status.Success)
                            Logging.Verbose($"Received operation update for operation {reply.Progress.Info.Operationid}");
                        else
                            Logging.Warn($"Received failed operation update for operation {reply.Progress.Info.Operationid}");
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to start agent operation: {exc.Message}");

                _rpcClient = null;
                return false;
            }

            return true;
        }

        public OperationInfo StopAgentOperation(string operationId)
        {
            try
            {
                StopOperationRequest request = new StopOperationRequest()
                {
                    Clientid = _clientId,
                    Operationid = operationId,
                    Timestamp = new TimeStamp() { Unixtime = (ulong)DateTime.UtcNow.Ticks }
                };
                StopOperationReply reply = OpenClient.StopOperation(request, deadline: DateTime.UtcNow.AddSeconds(REQUEST_TIME_LIMIT_IN_SEC));
                
                if (reply.Status.Success)
                    return reply.OperationInfo;
                
                return null;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to stop agent operation: {exc.Message}");
                _rpcClient = null;
            }
            return null;
        }

        public OperationInfo OperationStatus(string operationId)
        {
            try
            {
                StatusRequest request = new StatusRequest()
                {
                    Clientid = _clientId,
                    Operationid = operationId,
                    Timestamp = new TimeStamp() { Unixtime = (ulong)DateTime.UtcNow.Ticks }
                };
                StatusReply reply = OpenClient.OperationStatus(request, deadline: DateTime.UtcNow.AddSeconds(REQUEST_TIME_LIMIT_IN_SEC));
                
                if (reply.Status.Success)
                    return reply.OperationInfo;
                
                return null;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to get agent operation status: {exc.Message}");
                _rpcClient = null;
            }
            return null;
        }
        #endregion
    }
}
