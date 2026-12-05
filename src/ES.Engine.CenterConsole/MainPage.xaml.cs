using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.Registry;
using Fe.Core.Registry;
using ES.Engine.CenterConsole.ViewModels;
using ES.Engine.CenterConsole.Views;
using Microsoft.Maui.Controls.PlatformConfiguration;

namespace ES.Engine.CenterConsole
{
    public partial class MainPage : ContentPage
    {
        #region Members
        private MainPageViewModel _viewModel;
        private LogViewModel _logViewModel;
        #endregion

        #region Constructor
        public MainPage()
        {
            InitializeComponent();

            _viewModel = new MainPageViewModel();
            _logViewModel = new LogViewModel(_viewModel);

            BindingContext = _viewModel;

            logOutputEntry.BindingContext = _logViewModel;
        }
        #endregion

        protected override async void OnAppearing()
        {
            base.OnAppearing();

            // Get Permissions
            if (!await RequestPermissions())
                Logging.Warn($"Error requesting permissions");

        }

        private async Task<bool> RequestPermissions()
        {
            try
            {
                if (await Permissions.CheckStatusAsync<Permissions.Sms>() != PermissionStatus.Granted)
                    if (await Permissions.RequestAsync<Permissions.Sms>() != PermissionStatus.Granted)
                        throw new Exception("Need SMS permissions");

                // Continuous location
                if (await Permissions.CheckStatusAsync<Permissions.LocationAlways>() != PermissionStatus.Granted)
                    await Permissions.RequestAsync<Permissions.LocationAlways>();

                // Microphone access
                if (await Permissions.CheckStatusAsync<Permissions.Microphone>() != PermissionStatus.Granted)
                    await Permissions.RequestAsync<Permissions.Microphone>();

                // Phone
                if (await Permissions.CheckStatusAsync<Permissions.Phone>() != PermissionStatus.Granted)
                    await Permissions.RequestAsync<Permissions.Phone>();

                // Storage Read
                if (await Permissions.CheckStatusAsync<Permissions.StorageRead>() != PermissionStatus.Granted)
                    if (await Permissions.RequestAsync<Permissions.StorageRead>() != PermissionStatus.Granted)
                        throw new Exception("Need storage read permissions");

                // Storage Write
                if (await Permissions.CheckStatusAsync<Permissions.StorageWrite>() != PermissionStatus.Granted)
                    if (await Permissions.RequestAsync<Permissions.StorageWrite>() != PermissionStatus.Granted)
                        throw new Exception("Need storage write permissions");

                // Camera
                if (await Permissions.CheckStatusAsync<Permissions.Camera>() != PermissionStatus.Granted)
                    if (await Permissions.RequestAsync<Permissions.Camera>() != PermissionStatus.Granted)
                        throw new Exception("Need camera permissions");

                // Network State
                if (await Permissions.CheckStatusAsync<Permissions.NetworkState>() != PermissionStatus.Granted)
                    if (await Permissions.RequestAsync<Permissions.NetworkState>() != PermissionStatus.Granted)
                        throw new Exception("Need network state permissions");

                // Vibration
                if (await Permissions.CheckStatusAsync<Permissions.Vibrate>() != PermissionStatus.Granted)
                    if (await Permissions.RequestAsync<Permissions.Vibrate>() != PermissionStatus.Granted)
                        throw new Exception("Need vibration permissions");

            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to request permissions", exc);

                return false;
            }

            return true;
        }
    }
}