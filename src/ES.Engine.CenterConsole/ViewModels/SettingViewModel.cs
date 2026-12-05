using Fe.Core;
using Fe.Core.Interfaces;
using Fe.Core.Serialization;
using Fe.Data.Interfaces;
using ES.Engine.CenterConsole.ViewModels.Base;
using ES.Engine.CenterConsole.Client;
using FPC = Fe.Proto.Config;

namespace ES.Engine.CenterConsole.ViewModels
{
    public class SettingViewModel : EngineAPIAccessBase
    {
        #region Members
        private object _key = "";
        private string _value = null;
        private DateTime _creationDate = DateTime.Now;
        #endregion

        #region Properties
        public string Key
        {
            get => (string)_key;
            set => SetProperty(ref _key, value);
        }

        public string ValueRep
        {
            get => _value.ToString();
            set
            {
                try
                {
                    // Get client instance
                    IEngineClient client = ESengineClient;

                    // Set configuration
                    FPC.Configuration toSet = new FPC.Configuration();
                    toSet.Pairs.Add(new FPC.ConfigPair() { Key = (string)_key, Value = _value.ToString() });
                    client.SetConfiguration(toSet);

                    // Send property changed event
                    OnPropertyChanged();
                }
                catch (Exception exc)
                {
                    Logging.Warn($"Error setting value to service: {exc.Message}\n{exc.StackTrace}");
                }
            }
        }

        public string SettingID => (string)_key;

        public string Platform => "Any";

        public string Value => _value;

        public Type DataType => _value.GetType();

        public object DataValue => _value;

        public string SerializedOutput
        {
            get
            {
                string output = string.Empty;

                try
                {
                    if (!CrossPlatSerializer.TrySerialize(this, out output))
                        throw new Exception("Serializer returned failure");
                }
                catch (Exception exc)
                {
                    Logging.Error($"Failed to create serialzed output: {exc.Message}");
                }

                return output;
            }
        }

        public object ResolvedBase => DataValue;

        public DateTime CreationDate => _creationDate;
        #endregion

        #region Constructor
        public SettingViewModel(string key, string value, BaseViewModel parent) : base(parent)
        {
            _key = key;
            _value = value;
        }
        #endregion

        #region Methods

        #endregion
    }
}
