using Fe.Core.Interfaces;
using Fe.Core.Interfaces.Attributes;
using ES.MachineLearning.Interfaces.Actors;
using System;
using System.Collections.Generic;
using System.Text;

namespace ES.MachineLearning.Interfaces.Genetics
{
    public interface IGenAlgManager : IAttributeMap
    {
        #region Properties
        IActor Actor { get; }
        IEvaluator Evaluator { get; }
        IList<IGenetic> Population { get; }
        #endregion

        #region Events

        #endregion

        #region Methods
        bool TryTrain(TimeSpan runTime, double mutationRate, out IGenetic bestPerformer);
        #endregion
    }
}
