using Fe.Core.Interfaces.Registry;
using Microsoft.Win32;
using Fe.Core;
using System;
using System.Collections.Generic;

namespace esengineWindowsService.Platform
{
    public class WindowsRegistry : IRegistry
    {
        #region Constants
        const string PARENT_KEY_PATH = @"HKEY_CURRENT_USER\Software\Ecosystem\";
        #endregion

        #region Events
        public event RegValueChangedHandler RegValueChanged;

        public IList<string> GetChildren(string parentKey)
        {
            throw new NotImplementedException();
        }
        #endregion

        #region Methods
        public bool HasKey(string key)
        {
            return Registry.GetValue(PARENT_KEY_PATH, key, null) != null;
        }

        public bool TryGetValue(string key, out string value)
        {
            value = null;

            try
            {
                object res = Registry.GetValue(PARENT_KEY_PATH, key, null);

                if (res != null)
                    value = res.ToString();

            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to retrieve value for key: {key}", exc);
            }

            return value != null;
        }

        public bool TrySetValue(string key, string value)
        {
            try
            {
                Registry.SetValue(PARENT_KEY_PATH, key, value);

                if (RegValueChanged != null)
                    RegValueChanged.Invoke(this, new RegValueChangedEventArgs(key, value, RegValueChangeType.Update));
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to set value for key: {key}", exc);

                return false;
            }

            return true;
        }

        public bool Delete(string key)
        {
            try
            {
                Registry.CurrentUser.OpenSubKey(@"Software\Ecosystem", true)?.DeleteValue(key);

                if (RegValueChanged != null)
                    RegValueChanged.Invoke(this, new RegValueChangedEventArgs(key, string.Empty, RegValueChangeType.Remove));
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to delete key: {key}", exc);

                return false;
            }

            return true;
        }
        #endregion
    }
}
