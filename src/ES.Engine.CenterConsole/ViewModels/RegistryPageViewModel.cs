using Amazon.Runtime.Internal.Util;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.Registry;
using ES.Engine.CenterConsole.ViewModels.Base;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Input;

namespace ES.Engine.CenterConsole.ViewModels
{
    internal class RegistryPageViewModel : BaseViewModel
    {
        #region Members
        static IRegistry _registry = null;
        private AvailableKeyViewModel _selectedKey;
        private string _pendingKeyName;
        private string _pendingKeyValue;
        #endregion

        #region Properties
        public string PendingKeyName
        {
            get => _pendingKeyName;
            set => SetProperty(ref _pendingKeyName, value);
        }

        public string PendingKeyValue
        {
            get => _pendingKeyValue;
            set => SetProperty(ref _pendingKeyValue, value);
        }
        /// <summary>
        /// Device registry
        /// </summary>
        public IRegistry Registry
        {
            get
            {
                if (_registry == null)
                    _registry = OpenRegistry();

                return _registry;
            }

            private set => _registry = value;
        }

        public ObservableCollection<AvailableKeyViewModel> AvailableKeys
        {

            get; set;

        } = new ObservableCollection<AvailableKeyViewModel>();

        public AvailableKeyViewModel SelectedKey
        {
            get => _selectedKey;
            set
            {
                SetProperty(ref _selectedKey, value);
                OnPropertyChanged(nameof(IsKeySelected));
            }
        }
        public bool IsKeySelected
        {
            get => SelectedKey != null;
        }
        #endregion

        #region Commands
        public ICommand DeleteKeyCommand => new Command((x) =>
        {
            if (SelectedKey == null)
                return;

            if (!Registry.Delete(SelectedKey.Key))
            {
                Logging.Warn($"Failed to delete registry key {SelectedKey.Key}");
                return;
            }
            AvailableKeys.Remove(SelectedKey);

            SelectedKey = null;
        });

        public ICommand AddKeyCommand => new Command((x) =>
        {
            if (string.IsNullOrEmpty(PendingKeyName))
            {
                Logging.Warn("Cannot add registry key with empty name");
                return;
            }
            if (string.IsNullOrEmpty(PendingKeyValue))
            {
                Logging.Warn("Cannot add registry key with empty value");
                return;
            }

            if (!Registry.TrySetValue(PendingKeyName, PendingKeyValue))
            {
                Logging.Warn($"Failed to set registry value for key {PendingKeyName}");
                return;
            }

            AvailableKeys.Add(new AvailableKeyViewModel(this, PendingKeyName, PendingKeyValue));

            PendingKeyName = string.Empty;
            PendingKeyValue = string.Empty;
        });
        #endregion

        #region Constructor
        public RegistryPageViewModel(BaseViewModel parent) : base(parent)
        {
            try
            {
                var children = Registry.GetChildren("");
                if (children == null)
                {
                    Logging.Warn("Failed to get registry children for root key");

                    return;
                }
                foreach (string key in children)
                {
                    if (!Registry.TryGetValue(key, out var value))
                        Logging.Warn($"Failed to get registry value for key {key}");

                    AvailableKeys.Add(new AvailableKeyViewModel(this, key, value));
                }
            }
            catch (Exception ex)
            {
                Logging.Error($"Failed to initialize registry page: {ex.Message}");
            }
        }
        #endregion

        #region Methods
        private IRegistry OpenRegistry() => ClassRegistry.GetStaticInstance<IRegistry>();

        public void SetRegValues()
        {
            foreach (var key in AvailableKeys)
            {
                if (!Registry.TrySetValue(key.Key, key.Value))
                    Logging.Warn($"Failed to set registry value for key {key.Key}");
            }
        }
        #endregion
    }
}
