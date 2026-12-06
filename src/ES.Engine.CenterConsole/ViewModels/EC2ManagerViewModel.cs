using Fe.Core;
using Fe.EC2Manager.Interfaces;
using ES.Engine.CenterConsole.ViewModels.Base;
using ES.Engine.CenterConsole.Views;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Colors = ES.Engine.CenterConsole.ViewModels.Base.Colors;

namespace ES.Engine.CenterConsole.ViewModels
{
    internal class EC2ManagerViewModel : BaseViewModel
    {
        #region Members
        IEC2Manager _ec2Manager;
        private ContentView _displayPane = null;
        private Color _statusColor = Colors.TURQUOISE_WAVE;
        private string _usrMsg = "";
        private EC2ViewModel _selectedInstance = null;
        //private EC2InstancePage _instancePage = null;
        #endregion

        #region Properties
        public ObservableCollection<EC2ViewModel> Instances { get; set; } = new ObservableCollection<EC2ViewModel>();
        public IEC2Manager Manager => _ec2Manager;
        public Color EC2StatusColor
        {
            get => _statusColor;
            set => SetProperty(ref _statusColor, value);
        }
        public string UsrMsg
        {
            get => _usrMsg;
            set => SetProperty(ref _usrMsg, value);
        }

        public EC2ViewModel SelectedInstance
        {
            get => _selectedInstance;
            set
            {
                DisplayEC2DetailsPane(value).ConfigureAwait(false);

                SetProperty(ref _selectedInstance, value);
            }
        }
        #endregion

        #region Constructor
        public EC2ManagerViewModel(BaseViewModel parent, ContentView ec2DisplayPane) : base(parent)
        {
            try
            {
                _ec2Manager = ((MainPageViewModel)parent).EC2Manager;

                _displayPane = ec2DisplayPane;

                foreach (var instance in _ec2Manager.Instances)
                    Instances.Add(new EC2ViewModel(this, instance));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to initialize ec2 manager view model", exc);
                EC2StatusColor = Colors.CORAL_REEF;
                UsrMsg = $"Failed to initialize ec2 manager view model: {exc.Message}";
            }
        }
        #endregion

        #region Methods
        private async Task DisplayEC2DetailsPane(EC2ViewModel instanceViewModel)
        {
            try
            {
                if (_displayPane == null)
                    return;

                _displayPane.BindingContext = instanceViewModel;
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to navigate to network page", exc);
            }
        }
        #endregion
    }
}
