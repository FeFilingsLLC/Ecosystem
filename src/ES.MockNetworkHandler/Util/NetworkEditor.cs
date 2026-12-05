using ES.MockNetworkHandler.Models;
using Fe.Core;
using Fe.Core.Interfaces.NeuralNets;
using System;
using System.Collections.Generic;
using System.Text;

namespace ES.MockNetworkHandler.Models
{
    public partial class NetworkManager
    {
        #region Members

        #endregion

        #region Properties

        #endregion

        #region Methods
        private bool CreateDefaultNetwork(out INetwork newNetwork)
        {
            newNetwork = null;

            try
            {
                newNetwork = new MockNetwork();
            }
            catch (Exception exc)
            {
                Logging.Error("Exception while creating default mock network", exc);

                return false;
            }

            return true;
        }
        #endregion
    }
}
