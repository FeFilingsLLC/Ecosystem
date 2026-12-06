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
    public class EditMCPInfosPageViewModel : LLMProxyAccessBase
    {
        #region Members
        string _editorName;
        string _editorUrl;
        #endregion

        #region Properties
        public ObservableCollection<MCPInfoViewModel> MCPInfos { get; set; } = new ObservableCollection<MCPInfoViewModel>();

        public string EditorName
        {
            get => _editorName;
            set => SetProperty(ref _editorName, value);
        }
        public string EditorUrl
        {
            get => _editorUrl;
            set => SetProperty(ref _editorUrl, value);
        }
        #endregion

        #region Constructor
        public EditMCPInfosPageViewModel(BaseViewModel parent) : base(parent)
        {
            PopulateMCPInfos();
        }
        #endregion

        #region Methods
        void PopulateMCPInfos()
        {
            MCPInfos.Clear();
            var infoIds = ProxyClient.GetMCPList();
            if (infoIds != null)
                foreach (var infoId in infoIds)
                {
                    MCPInfo info = ProxyClient.GetMCPInfo(infoId);

                    MCPInfos.Add(new MCPInfoViewModel(this, info));
                }
        }
        #endregion
    }
}
