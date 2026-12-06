using Fe.Core;
using Fe.Core.Interfaces.NeuralNets;
using System;
using System.Collections.Generic;
using System.Text;

namespace ES.TensorFlow
{
    public static class TensorFlowFactory
    {
        #region Constants

        #endregion

        #region Members

        #endregion

        #region Properties

        #endregion

        #region Methods
        public static bool TryCreateNetwork(NetworkSettings settings, out INetwork network)
        {
            network = null;

            try
            {
                network = new TensorFlowNetwork(settings);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to create tensor flow network", exc);

                return false;
            }

            return true;
        }
        #endregion
    }
}
