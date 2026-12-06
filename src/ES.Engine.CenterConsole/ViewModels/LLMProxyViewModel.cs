using ES.Engine.CenterConsole.ViewModels.Base;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels
{
    internal class LLMProxyViewModel : BaseViewModel
    {
        #region Members

        #endregion

        #region Properties

        public ObservableCollection<object> LLMProxyClients { get; set; } = new ObservableCollection<object>();
        public ObservableCollection<object> MCPClients { get; set; } = new ObservableCollection<object>();
        public ObservableCollection<object> LLMInferenceClients { get; set; } = new ObservableCollection<object>();


        #region Commands

        #endregion

        #endregion

        #region Constructor
        public LLMProxyViewModel(BaseViewModel parent) : base(parent)
        {

        }
        #endregion

        #region Methods

        #endregion
    }
}
