using Fe.Core;
using Fe.Core.Interfaces;
using Fe.Data.Interfaces;

namespace ES.Engine.UnitTests.TestEnv
{
    internal class XUnitEnvSetting : IEnvironmentalSetting, ISerializable
    {
        public XUnitEnvSetting(object value, string key)
        {
            Value = value;
            SettingID = key;
        }

        public string SettingID { get; private set; }

        public string Platform => "XUnit";

        public object Value { get; private set; }

        public string SerializedOutput => throw new NotImplementedException();

        public bool Deserialize(string input)
        {
            throw new NotImplementedException();
        }
    }
    internal class XUnitDataObject : IdentifiableBase, IDataObject
    {
        public Type DataType { get; private set; }

        public ISerializable Value { get; private set; }

        public DateTime CreationDate { get; private set; } = DateTime.Now;

        public XUnitDataObject(Type type, ISerializable dataValue)
        {
            Value = dataValue;
            DataType = type;
        }
        public string SerializedOutput => "";

        public object ResolvedBase => throw new NotImplementedException();

        public bool Deserialize(string input)
        {
            throw new NotImplementedException();
        }
    }
    public class XUnitDataSource : IdentifiableBase, IDataSource
    {
        #region Constants

        #endregion

        #region Members
        private IDictionary<string, IDataObject> _cachedEnvSettings = new Dictionary<string, IDataObject>()
        {
            // Genetic algorithm population size
            { EnvironmentalSettingIDs.GEN_ALG_POP_SIZE, 
                new XUnitDataObject(typeof(IEnvironmentalSetting), 
                    new XUnitEnvSetting(100, 
                        EnvironmentalSettingIDs.GEN_ALG_POP_SIZE)) }
        };
        #endregion

        #region Properties
        public string SourceName => "XUnitDataSource";
        #endregion

        #region Methods
        public bool TryDeleteDataObjectById(Type dataObjectType, string id)
        {
            throw new NotImplementedException();
        }

        public bool TryGetDataObject(Type type, string id, out IDataObject? result)
        {
            result = null;

            try
            {
                switch (type.Name)
                {
                    case "IEnvironmentalSetting":
                        result = GetEnvSetting(id);
                        break;
                    default:
                        break;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"XUnit data source failed to get type: {type.FullName}", exc);

                return false;
            }
            
            return true;
        }

        public bool TryGetDataObjects(Type type, IDictionary<string, string> criteria, out IList<IDataObject> results)
        {
            throw new NotImplementedException();
        }

        public bool TryGetDataObjects(Type type, out IList<IDataObject> res)
        {
            throw new NotImplementedException();
        }

        public bool TryGetDataObjects(Type type, IDictionary<string, Func<object, bool>> criteria, out IEnumerable<IDataObject> results)
        {
            throw new NotImplementedException();
        }

        public bool TryResolveDataObject(IDataObject source, out object result)
        {
            throw new NotImplementedException();
        }

        public bool TrySaveDataObject(IDataObject newObject)
        {
            throw new NotImplementedException();
        }

        private IDataObject GetEnvSetting(string id)
        {
            if (_cachedEnvSettings.ContainsKey(id))
                return _cachedEnvSettings[id];

            throw new Exception($"XUnit env settings does not contain setting for id {id}");
        }
        #endregion
    }
}
