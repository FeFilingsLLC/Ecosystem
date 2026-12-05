using ES.Engine.CenterConsole.ViewModels.Base;
using ES.Proto.LLM;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels.Chat
{
    public class MCPInfoViewModel : LLMProxyAccessBase
    {
        #region Members
        MCPInfo _info;
        #endregion

        #region Properties
        public ObservableCollection<ToolViewModel> Tools { get; set; } = new ObservableCollection<ToolViewModel>();

        public string Name => _info.Name;
        public string Url => _info.Url;
        public string Id => _info.Id;
        #endregion

        #region Constructor
        public MCPInfoViewModel(BaseViewModel parent, MCPInfo mcpInfo) : base(parent)
        {
            _info = mcpInfo;

            foreach (var tool in _info.Tools)
                Tools.Add(new ToolViewModel(this, tool));
        }
        #endregion

        #region Methods

        #endregion
    }
}
