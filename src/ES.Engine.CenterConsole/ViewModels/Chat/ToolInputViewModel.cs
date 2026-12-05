using ES.Engine.CenterConsole.ViewModels.Base;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels.Chat
{
    public class ToolInputViewModel : LLMProxyAccessBase
    {
        #region Members
        ConfigPair _toolInput;
        #endregion

        #region Properties
        public string InputKey => _toolInput.Key;
        public string InputValue => _toolInput.Value;
        #endregion

        #region Constructor
        public ToolInputViewModel(BaseViewModel parent, ConfigPair toolInput) : base(parent)
        {
            _toolInput = toolInput;
        }
        #endregion

        #region Methods

        #endregion
    }
}
