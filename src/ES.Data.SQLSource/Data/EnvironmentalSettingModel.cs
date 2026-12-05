using Fe.Core.Interfaces;
using Fe.Core.Serialization;
using ES.Data.SQLSource.Data.SQLTypes;
using System;

namespace ES.Data.SQLSource.Data
{
    public class EnvironmentalSettingModel : SQLDataObject, IEnvironmentalSetting
    {
        #region Properties
        public string SettingID { get; private set; }

        public string Platform { get; private set; }

        public object Value { get; private set; }
        #endregion

        #region Constructor
        internal EnvironmentalSettingModel(EnvironmentalSetting sqlObj)
        {
            SettingID = sqlObj.SettingID;
            Platform = sqlObj.Platform;

            // Try to deserialize
            if (CrossPlatSerializer.TryDeserialize(sqlObj.Value, out object res))
                Value = res;
            else
                Value = sqlObj.Value;
        }
        #endregion

        #region Abstract Overrides
        protected override Type _getDataType() => typeof(IEnvironmentalSetting);

        protected override bool _getSerializedOutput(out string output)
        {
            throw new NotImplementedException();
        }

        protected override bool _deserialize(string input)
        {
            throw new NotImplementedException();
        }
        #endregion
    }
}
