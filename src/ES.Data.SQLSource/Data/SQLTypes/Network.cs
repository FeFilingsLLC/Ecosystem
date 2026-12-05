using Fe.Core.Interfaces.NeuralNets;
using Fe.Core.Serialization;
using SQLite;
using System;

namespace ES.Data.SQLSource.Data.SQLTypes
{
    public class Network
    {
        #region Properties
        [PrimaryKey]
        public string NetworkID { get; set; }
        public string Description { get; set; }
        public string MemberID { get; set; }
        public string Blob { get; set; }
        #endregion

        #region Constructor
        public Network(INetwork network)
        {
            NetworkID = network.Identifier;
            Description = network.Description;
            MemberID = network.MemberId;

            if (CrossPlatSerializer.TrySerialize(network, out string serializedOutput))
                Blob = serializedOutput;
        }

        public Network()
        {
        }
        #endregion
    }
}
