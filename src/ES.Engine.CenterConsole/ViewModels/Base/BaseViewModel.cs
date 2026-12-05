using Fe.Core;
using Fe.Core.Registry;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels.Base
{
    public abstract class BaseViewModel : PropertyChangeBase
    {
        #region Members
        /// <summary>
        /// Dictionary of base view model
        ///  instances
        /// </summary>
        private static IDictionary<string, BaseViewModel> _instances = new Dictionary<string, BaseViewModel>();

        /// <summary>
        /// Application status color
        /// </summary>
        private static Color _applicationStatusColor = new Color(150, 150, 150);

        /// <summary>
        /// AWS status color
        /// </summary>
        private static Color _awsStatusColor = new Color(150, 150, 150);

        /// <summary>
        /// Parent view model
        /// </summary>
        private BaseViewModel _parent;
        #endregion

        #region Properties
        /// <summary>
        /// Indicates status of the Engine
        ///  service connection
        /// </summary>
        public Color ApplicationStatusColor
        {
            get => _applicationStatusColor;
            set => SetProperty(ref _applicationStatusColor, value);
        }

        /// <summary>
        /// Indicates status of AWS
        ///  client services
        /// </summary>
        public Color AWSStatusColor
        {
            get => _awsStatusColor;
            set => SetProperty(ref _awsStatusColor, value);
        }

        /// <summary>
        /// Parent of this view model
        /// </summary>
        protected BaseViewModel Parent => _parent;
        #endregion

        #region Events
        public event PropertyChangedEventHandler PropertyChanged;
        #endregion

        #region Constructor
        public BaseViewModel(BaseViewModel parent)
        {
            _parent = parent;

            lock (_instances)
                _instances[LLID] = this;
        }

        ~BaseViewModel()
        {
            PropertyChanged = null;

            lock (_instances)
                _instances.Remove(LLID);
        }
        #endregion

        #region Methods
        protected void OnPropertyChanged([CallerMemberName] string propertyName = "")
        {
            try
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            }
            catch (Exception exc)
            {
                Logging.Warn($"Failed to invoke property changed event for property {propertyName}", exc);
            }
        }
        #endregion
    }
}
