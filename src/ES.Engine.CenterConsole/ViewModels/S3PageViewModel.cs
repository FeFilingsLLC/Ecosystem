using Fe.Core;
using Fe.Core.Interfaces.S3;
using ES.Engine.CenterConsole.ViewModels.Base;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Input;

namespace ES.Engine.CenterConsole.ViewModels
{
    internal class S3PageViewModel : S3APIAccessBase
    {
        #region Members

        #endregion

        #region Properties

        #region Commands
        public ICommand ReconnectClientCommand => new Command(() => ReconnectClient());

        #endregion

        #endregion

        #region Constructor
        /// <summary>
        /// Create a view model
        /// </summary>
        public S3PageViewModel(BaseViewModel parent) : base(parent)
        {

        }
        #endregion

        #region Methods
        private void ReconnectClient()
        {
            try
            {

            }
            catch (Exception exc)
            {
                Logging.Error("Failed to reconnect client", exc);
            }
        }
        #endregion

    }
}
