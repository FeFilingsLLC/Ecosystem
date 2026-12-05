using ES.Engine.CenterConsole.ViewModels.Base;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels.Routines
{
    public class TaskParameterViewModel : RoutineManagerAPIAccess
    {
        #region Members
        private ConfigPair _configPair;

        private string _key;
        private string _value;
        #endregion

        #region Properties
        public ConfigPair ConfigPair
        {
            get => _configPair;
        }
        public string Key
        {
            get => _key;
            set => SetProperty(ref _key, value);
        }

        public string Value
        {
            get => _value;
            set => SetProperty(ref _value, value);
        }
        #endregion

        #region Constructor
        public TaskParameterViewModel(BaseViewModel parent, ConfigPair configPair) : base(parent)
        {
            _configPair = configPair;

            _key = configPair.Key;
            _value = configPair.Value;
        }
        #endregion

        #region Methods
        public override bool SaveChanges()
        {
            if (string.IsNullOrWhiteSpace(Key))
                return false;

            _configPair.Key = Key;
            _configPair.Value = Value;

            return true;
        }

        public override bool UndoChanges()
        {
            Key = _configPair.Key;
            Value = _configPair.Value;

            return true;
        }
        #endregion
    }
}
