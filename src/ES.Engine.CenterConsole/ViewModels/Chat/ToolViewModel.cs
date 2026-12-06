using ES.Engine.CenterConsole.ViewModels.Base;
using ES.Proto.Agents;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels.Chat
{
    public class ToolViewModel : LLMProxyAccessBase
    {
        #region Members
        Tool _tool;
        ToolInputsViewModel _inputs;
        #endregion

        #region Properties
        public string Name => _tool.Name;
        public string Description => _tool.Description;
        public string ID => _tool.Id;
        public ToolInputsViewModel Inputs
        {
            get => _inputs;
            set => SetProperty(ref _inputs, value);
        }
        #endregion

        #region Constructor
        public ToolViewModel(BaseViewModel parent, Tool tool) : base(parent)
        {
            _tool = tool;
            _inputs = new ToolInputsViewModel(this, tool.Inputs);
        }
        #endregion

        #region Methods

        #endregion
    }
}
