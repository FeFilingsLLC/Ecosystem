using Fe.Core.Interfaces;
using Fe.Core.Serialization;
using Fe.Data.Interfaces;
using ES.Data.SQLSource;
using ES.Engine.Interfaces;
using SQLite;
using System;

namespace ES.Data.SQLSource.Data.SQLTypes
{
    public class EnvironmentalSetting
    {
        #region Constants
        public const string TABLE_NAME = "EnvironmentalSetting";
        #endregion

        #region Properties
        [PrimaryKey]
        public string SettingID { get; set; }

        public string Platform { get; set; }

        public string Value { get; set; }
        #endregion

        #region Constructor
        public EnvironmentalSetting()
        {

        }

        public EnvironmentalSetting(IEnvironmentalSetting environmentalSetting)
        {
            SettingID = environmentalSetting.SettingID;
            Platform = environmentalSetting.Platform;

            if (CrossPlatSerializer.TrySerialize(environmentalSetting.Value, out string serializedText))
                Value = serializedText;
        }
        #endregion
    }
}
