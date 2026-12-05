using Fe.Core.Registry;
using Fe.S3Client;
using ES.Engine.CenterConsole.ViewModels.Base;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels
{
    internal class S3ConfigViewModel : BaseViewModel
    {
        #region Members
        private static string _apiKey = null;
        private static string _serviceURL = null;
        private static string _serviceName = null;
        private static string _gatewaySecret = null;

        private static S3Config _config = null;
        #endregion

        #region Properties
        public string APIKey
        {
            get
            {
                if (string.IsNullOrEmpty(_apiKey))
                    if (!GlobalRegistry.TryGetValue(Constants.S3_API_KEY_KEY, out _apiKey))
                        throw new Exception("Failed to get api key from registry");

                return _apiKey;
            }

            set
            {
                if (value.Equals(_apiKey))
                    return;

                if (!GlobalRegistry.TrySetValue(Constants.S3_API_KEY_KEY, value))
                    throw new Exception("Failed to set api key in registry");

                SetProperty<string>(ref _apiKey, value);
            }
        }

        public string ServiceURL
        {
            get
            {
                if (string.IsNullOrEmpty(_serviceURL))
                    if (!GlobalRegistry.TryGetValue(Constants.S3_SERVICE_URL, out _serviceURL))
                        throw new Exception("Failed to get service url from registry");

                return _apiKey;
            }

            set
            {
                if (value.Equals(_apiKey))
                    return;

                if (!GlobalRegistry.TrySetValue(Constants.S3_SERVICE_URL, value))
                    throw new Exception("Failed to set service url in registry");

                SetProperty<string>(ref _serviceURL, value);
            }
        }

        public string ServiceName
        {
            get
            {
                if (string.IsNullOrEmpty(_serviceName))
                    if (!GlobalRegistry.TryGetValue(Constants.S3_SERVICE_NAME, out _serviceName))
                        throw new Exception("Failed to get service name from registry");

                return _apiKey;
            }

            set
            {
                if (value.Equals(_serviceName))
                    return;

                if (!GlobalRegistry.TrySetValue(Constants.S3_SERVICE_NAME, value))
                    throw new Exception("Failed to set service name in registry");

                SetProperty<string>(ref _serviceName, value);
            }
        }

        public string GatewaySecret
        {
            get
            {
                if (string.IsNullOrEmpty(_gatewaySecret))
                    if (!GlobalRegistry.TryGetValue(Constants.S3_GATEWAY_SECRET, out _gatewaySecret))
                        throw new Exception("Failed to get gateway secret from registry");

                return _apiKey;
            }

            set
            {
                if (value.Equals(_gatewaySecret))
                    return;

                if (!GlobalRegistry.TrySetValue(Constants.S3_GATEWAY_SECRET, value))
                    throw new Exception("Failed to set gateway secret in registry");

                SetProperty<string>(ref _gatewaySecret, value);
            }
        }

        public S3Config Config => _config;
        #region Commands

        #endregion

        #endregion

        #region Constructor
        public S3ConfigViewModel(BaseViewModel parent) : base(parent)
        {
            _config = new S3Config()
            {
                ServiceName = ServiceName,
                ServiceURL = ServiceURL,
                APIKey = APIKey,
                GatewaySecret = GatewaySecret
            };
        }
        #endregion

        #region Methods

        #endregion
    }
}
