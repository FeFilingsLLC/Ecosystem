using Fe.Core.Interfaces;
using Fe.Core.Interfaces.Attributes;
using ES.MachineLearning.Interfaces.Actors;
using System;

namespace ES.MachineLearning.Interfaces.Genetics
{
    public interface IGenAlgResult : ITemporal, IAttributeMap
    {
        #region Properties
        IActor BestPerformer { get; }
        double BestFitness { get; }
        #endregion
    }
}
