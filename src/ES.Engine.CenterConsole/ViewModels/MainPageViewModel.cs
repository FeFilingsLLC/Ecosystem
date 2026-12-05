using Microsoft.Maui.Controls;
using Fe.Core;
using Fe.Core.Registry;
using ES.Engine.CenterConsole.ViewModels.Base;
using ES.Engine.CenterConsole.Views;
using System.Windows.Input;
using Colors = ES.Engine.CenterConsole.ViewModels.Base.Colors;

using Fe.EC2Manager.Interfaces;

namespace ES.Engine.CenterConsole
{
    public class MainPageViewModel : EngineAPIAccessBase
    {
        #region Constants

        #endregion

        #region Members
        Timer _connectionAttemptTimer;
        IEC2Manager _ec2Manager;
        #endregion

        #region Commands
        public ICommand PingServerCommand => new Command(() => PingServer());
        public ICommand OpenOptionsPageCommand => new Command(() => OpenOptionsPage());
        public ICommand OpenEC2PageCommand => new Command(() => OpenEC2Page());
        public ICommand OpenS3PageCommand => new Command(() => OpenS3Page());
        public ICommand OpenSmsAutoReplayPageCommand => new Command(() => OpenSmsAutoReplayPage());
        public ICommand OpenRegistryPageCommand => new Command(() => OpenRegistryPage());
        public ICommand OpenRoutinesPageCommand => new Command(() => OpenRoutinesPage());
        public ICommand OpenChatPageCommand => new Command(() => OpenChatPage());
        #endregion

        #region Properties
        public IEC2Manager EC2Manager => _ec2Manager;
        #endregion

        #region Constructor
        public MainPageViewModel() : base(null)
        {
            _connectionAttemptTimer = new Timer(TryConnect, null, new TimeSpan(0, 5, 0), new TimeSpan(0, 0, 5));

            // Credentials come from this device's settings (the Options page), not from source. With none set the
            // manager is created with empty keys and AWS refuses the call — a visible auth failure on the EC2 page
            // rather than a key compiled into every copy of the app.
            _ec2Manager = new Fe.EC2Manager.EC2Manager(
                SettingOrDefault(Constants.AWS_ACCESS_KEY_KEY),
                SettingOrDefault(Constants.AWS_SECRET_KEY_KEY));
        }
        #endregion

        #region Methods
        /// <summary>
        /// A device-local setting, or an empty string. Used for credentials so that "not configured" fails at AWS
        /// with a readable error instead of inside a null check.
        /// </summary>
        private static string SettingOrDefault(string key)
            => GlobalRegistry.TryGetValue(key, out string value) ? value : string.Empty;

        public async void OpenRoutinesPage()
        {
            try
            {
                await Shell.Current.Navigation.PushAsync(new RoutineManagerPage(this));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to navigate to routines page", exc);
            }
        }

        public async void OpenChatPage()
        {
            try
            {
                await Shell.Current.Navigation.PushAsync(new ChatPage(this));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to navigate to chat page", exc);
            }
        }

        public async void OpenOptionsPage()
        {
            try
            {
                await Shell.Current.Navigation.PushAsync(new OptionsPage(this));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to navigate to options page", exc);
            }
        }

        private async void OpenEC2Page()
        {
            try
            {
                await Shell.Current.Navigation.PushAsync(new EC2ManagerPage(this));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to navigate to options page", exc);
            }
        }

        private async void OpenS3Page()
        {
            try
            {
                await Shell.Current.Navigation.PushAsync(new S3ManagerPage(this));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to navigate to S3 page", exc);
            }
        }

        private async void OpenSmsAutoReplayPage()
        {
            try
            {
                await Shell.Current.Navigation.PushAsync(new SmsAutoReplyPage(this));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to navigate to SmsAutoReplay page", exc);
            }
        }

        private async void OpenRegistryPage()
        {
            try
            {
                await Shell.Current.Navigation.PushAsync(new RegistryPage(this));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to navigate to Hospital page", exc);
            }
        }
        #endregion
    }
}