using System;
using System.Collections.Generic;
using Fe.Core.Interfaces.NeuralNets;
using ES.Data.SQLSource.Data.SQLTypes;
using Fe.Core.Interfaces.Attributes;
using Fe.Core;
using Fe.Core.Serialization;
using Fe.Core.Interfaces;

namespace ES.Data.SQLSource.Data
{
    public class NetworkModel : SQLDataObject, INetwork
    {
        #region Properties
        public string MemberId { get; set; }

        public string Description { get; set; }
        public string Blob { get; private set; }

        public IDictionary<string, ISBAttribute> AttMap => throw new Exception("Can not get attribute map for SQLite object");
        #endregion

        #region Constructor
        public NetworkModel() { }

        public NetworkModel(Network sql)
        {
            // Save properties
            Identifier = sql.NetworkID;
            MemberId = sql.MemberID;
            Description = sql.Description;
            Blob = sql.Blob;
        }

        public event AttributeChangedEventHandler AttributeChanged;

        protected override object _getResolvedBase()
        {
            try
            {
                if (!CrossPlatSerializer.TryDeserialize(Blob, out object res))
                    throw new Exception("Failed to deserialize data blob");

                if (res == null)
                    throw new Exception($"Deserialized to null when resolving base - source text: {Blob}");

                ((IIdentifiable)res).Identifier = Identifier;
                ((INetwork)res).MemberId = MemberId;

                return res;
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to get underlying INetwork implementation for SQLNetworkModel", exc);

                return null;
            }
        }

        /// <summary>
        /// This implements the INetwork interface
        /// </summary>
        protected override Type _getDataType() => typeof(INetwork);

        /// <summary>
        /// Get the serialized output for this network
        /// </summary>
        protected override bool _getSerializedOutput(out string output)
        {
            output = null;

            try
            {
                Proto.MachineLearning.Network protoNetwork = new Proto.MachineLearning.Network();

                protoNetwork.Networkid = Identifier;
                protoNetwork.Memberid = MemberId;
                protoNetwork.Networkdata = Blob;

                output = protoNetwork.ToString();

            }
            catch (Exception exc)
            {
                Logging.Error("Failed to serialize SQL Network using protobuf", exc);

                return false;
            }

            return true;
            
        }

        /// <summary>
        /// Deserialize into this instance
        /// </summary>
        protected override bool _deserialize(string input)
        {
            try
            {
                if (string.IsNullOrEmpty(input))
                    throw new Exception("Empty input");

                Proto.MachineLearning.Network fromProto = Proto.MachineLearning.Network.Parser.ParseJson(input);

                Identifier = fromProto.Networkid;
                MemberId = fromProto.Memberid;
                Blob = fromProto.Networkdata;

            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to deserialize SQL Network using protobuf\n{input}", exc);

                return false;
            }

            return true;
        }

        /// <summary>
        /// Not supported
        /// </summary>
        public bool TrySetAttribute(string attId, ISBAttribute value)
        {
            throw new Exception("SQLite Network does not support setting/getting attributes");
        }

        /// <summary>
        /// Not supported
        /// </summary>
        public bool TryGetAttribute(string attId, out ISBAttribute value)
        {
            throw new Exception("SQLite Network does not support setting/getting attributes");
        }
        #endregion
    }
}
