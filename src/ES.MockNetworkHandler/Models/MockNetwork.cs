using Fe.Core;
using Fe.Core.Interfaces.NeuralNets;
using Fe.Proto.Attributes;
using Fe.Attributes;
using System;
using Fe.Core.Interfaces.Logging;

using esProto = ES.Proto;

namespace ES.MockNetworkHandler.Models
{
    internal class MockNetwork : LocalAttributeMap, INetwork
    {
        #region Members
        private string _memberId = Guid.NewGuid().ToString();
        private string _description = $"TestDescription: {Guid.NewGuid()}";
        #endregion

        #region Properties
        public string MemberId { get => _memberId; set => _memberId = value; }

        public string Description { get => _description; set => _description = value; }
        #endregion

        #region Constructor
        public MockNetwork() { }
        #endregion

        #region Methods
        public override int GetHashCode()
        {
            return Identifier.GetHashCode();
        }

        public override bool Equals(object obj)
        {
            if (obj == null) return false;
            if (!(obj is INetwork)) return false;
            var other = obj as INetwork;

            if (other == null)
            {
                Logging.Error($"Other is null when cast to INetwork");
                return false;
            }

            if (!(other.Description?.Equals(Description) ?? false))
            {
                Logging.Error($"Descriptions do not match: {Description} | {other.Description ?? "null"}");
                return false;
            }

            if (!(other.MemberId?.Equals(MemberId) ?? false))
            {
                Logging.Error($"MemberIds do not match: {MemberId} | {other.MemberId ?? "null"}");
                return false;
            }

            if (!(other.Identifier?.Equals(Identifier) ?? false))
            {
                Logging.Error($"Identifiers do not match: {Identifier}  |  {other.Identifier ?? "null"}");
                return false;
            }

            foreach (var pair in AttMap)
            {
                if (!other.AttMap.ContainsKey(pair.Key))
                {
                    Logging.Error($"Other Attribute Map is missing entry for {pair.Key}");
                    return false;
                }

                if (!pair.Value.Value?.Equals(other.AttMap[pair.Key].Value) ?? other.AttMap[pair.Key].Value != null)
                {
                    Logging.Error($"Attributes do not match for {pair.Key}");
                    return false;
                }
            }

            return true;
        }
        #endregion

        #region Abstract
        /// <summary>
        /// Input string format -> "<PART_OF_SQL_SERIALIZATION>[AttributeMapData]"
        /// </summary>
        protected override bool _deserialize(string input)
        {
            try
            {
                Logging.Debug($"MockNetwork::_deserialize - {input}");
                var map = esProto.MockNetworkHandler.MockNetwork.Parser.ParseJson(input);

                if (!BuildFromProto(map.Attributes))
                    return false;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to deserialize mock options: ", exc);

                return false;
            }

            return true;
        }

        protected override bool _getSerializedOutput(out string output)
        {
            output = string.Empty;

            try
            {
                esProto.MockNetworkHandler.MockNetwork mockNetworkProto = new esProto.MockNetworkHandler.MockNetwork();

                if (!BuildProto(out AttributeMap map))
                    return false;

                mockNetworkProto.Attributes = map;

                output = mockNetworkProto.ToString();
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to serialize mock network: ", exc);

                return false;
            }

            return true;
        }
        #endregion
    }
}
