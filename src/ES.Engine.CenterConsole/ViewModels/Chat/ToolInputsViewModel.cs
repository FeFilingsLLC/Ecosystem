using ES.Engine.CenterConsole.ViewModels.Base;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels.Chat
{
    public class ToolInputsViewModel : LLMProxyAccessBase
    {
        #region Members
        Configuration _toolInputs;
        #endregion

        #region Properties
        public ObservableCollection<ToolInputViewModel> Inputs { get; set; } = new ObservableCollection<ToolInputViewModel>();
        #endregion

        #region Constructor
        public ToolInputsViewModel(BaseViewModel parent, Configuration toolInputs) : base(parent)
        {
            _toolInputs = toolInputs;

            foreach (ConfigPair pair in _toolInputs.Pairs)
                Inputs.Add(new ToolInputViewModel(this, pair));
        }
        #endregion

        #region Methods

        #endregion
    }
}
