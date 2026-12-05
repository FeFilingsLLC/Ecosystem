using Fe.Core.Interfaces.Attributes;
using Fe.Core.Interfaces.NeuralNets;
using Fe.Attributes;
using System;
using System.Collections.Generic;
using Tensorflow;

namespace ES.TensorFlow
{
    internal class TensorFlowNetwork : LocalAttributeMap, INetwork
    {
        #region Members
        private NetworkSettings _networkSettings;
        private Tensorflow.Graph _tfGraph;
        private Tensorflow.Keras.Layers.Attention[] _attentionLayers;
        private Tensorflow.Keras.Layers.ReLu6[] _linearLayers;
        private Tensorflow.Keras.Layers.LSTM[] _lstmLayers;
        private Tensorflow.Keras.Layers.Conv2D[] _conv2DLayers;
        private Tensorflow.Keras.Layers.Embedding _embeddingLayer;
        private Tensorflow.Keras.Layers.Softmax _softmaxLayer;
        #endregion

        #region Properties
        public string MemberId { get; set; }

        public string Description { get; set; }

        public NetworkSettings Settings => _networkSettings;
        #endregion

        #region Events
        public event AttributeChangedEventHandler AttributeChanged;
        #endregion

        #region Constructor
        public TensorFlowNetwork(NetworkSettings settings)
        {
            _networkSettings = (NetworkSettings)settings.Clone();

        }
        #endregion

        #region Methods

        #endregion
    }
}
