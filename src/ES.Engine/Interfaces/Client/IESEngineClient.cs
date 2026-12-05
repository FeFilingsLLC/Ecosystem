using ES.Proto.Agents;
using ES.Proto.Engine;
using Fe.Core.Interfaces;
using Fe.Core.Interfaces.NeuralNets;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.Interfaces.Client
{
    public interface IESEngineClient
    {
        #region Properties

        #endregion

        #region Methods
        /// <summary>
        /// Send a ping to the service
        /// </summary>
        bool Ping();

        Configuration GetConfiguration(Configuration query);

        Configuration SetConfiguration(Configuration config);

        Agent GetAgent(string agentId);

        Task<bool> StartAgentOperation(string agentId, string prompt);

        OperationInfo StopAgentOperation(string operationId);

        OperationInfo OperationStatus(string operationId);
        #endregion
    }
}
