using System;
using System.Collections.Generic;
using System.Text;

namespace ES.TensorFlow
{
    public class NetworkSettings : ICloneable
    {
        #region Properties
        public int LSTMLayerCount { get; set; }
        public int ReLULayerCount { get; set; }
        public int EmbeddingLayerCount { get; set; }
        public int AttentionLayerCount { get; set; }
        public int ConvolutionLayerCount { get; set; }
        #endregion

        #region Constructor
        public NetworkSettings()
        {

        }

        public object Clone()
        {
            throw new NotImplementedException();
        }
        #endregion
    }
}
