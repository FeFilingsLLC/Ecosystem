using ES.Engine.CenterConsole.ViewModels.Base;
using SQLitePCL;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels
{
    internal class AvailableKeyViewModel : BaseViewModel
    {
        #region Members
        private string _key;
        private string _value;
        #endregion

        #region Properties
        public string Key => _key;
        public string Value
        {
            get => _value;
            set
            {
                if (_value.Equals(value))
                    return;

                _value = value;

                SetProperty(ref _value, value);
            }
        }
        #endregion

        #region Commands

        #endregion

        #region Constructor
        public AvailableKeyViewModel(BaseViewModel parent, string key, string value) : base(parent)
        {
            _key = key;
            _value = value;
        }
        #endregion
    }
}
