using Amazon.EC2.Model;
using ES.Engine.CenterConsole.ViewModels.Base;
using Fe.Core;
using Fe.Core.Interfaces;
using System.Collections.ObjectModel;
using FPC = Fe.Proto.Config; 

namespace ES.Engine.CenterConsole.ViewModels
{
    public class OptionsViewModel : EngineAPIAccessBase
    {
        #region Members

        #endregion

        #region Properties
        public ObservableCollection<SettingViewModel> ConfigItems { get; set; } = new ObservableCollection<SettingViewModel>();
        #endregion

        #region Constructor
        public OptionsViewModel(BaseViewModel mainPageViewModel) : base(mainPageViewModel) 
        {
            GetSettings();
        }
        #endregion

        #region Methods
        private void GetSettings()
        {
            try
            {
                FPC.Configuration configs = ESengineClient.GetConfiguration(new FPC.Configuration());

                foreach (var config in configs.Pairs)
                    ConfigItems.Add(new SettingViewModel(config.Key, config.Value, this));

            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to get esengine settings: {exc.Message}\n{exc.StackTrace}");
            }
        }
        #endregion
    }
}
