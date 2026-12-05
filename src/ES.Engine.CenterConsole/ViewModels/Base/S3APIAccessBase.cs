using Amazon.EC2.Model;
using Fe.Core;
using Fe.Core.Interfaces.S3;
using Fe.S3Client;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels.Base
{
    internal class S3APIAccessBase : BaseViewModel
    {
        #region Members
        private static IS3Client _client = null;
        private static S3ConfigViewModel _config;
        #endregion

        #region Properties
        public S3ConfigViewModel S3Config
        {
            get
            {
                if (_config == null)
                    CreateConfig();

                return _config;
            }
        }

        public static IS3Client Client
        {
            get
            {
                if (_client != null)
                    return _client;

                _client = S3ClientFactory.GetClient(_config.Config);

                return _client;
            }
            private set
            {
                if (value != null)
                    return;

                _client = value;
            }
        }
        #endregion

        #region Events

        #endregion

        #region Constructor
        public S3APIAccessBase(BaseViewModel parent) : base(parent)
        {

        }
        #endregion

        #region Methods
        private void CreateConfig()
        {
            try
            {
                _config = new S3ConfigViewModel(this);

                _config.PropertyChanged += _config_PropertyChanged;
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to create configuration", exc);
            }
        }

        private void _config_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            _client = null;
        }
        #endregion
    }
}
