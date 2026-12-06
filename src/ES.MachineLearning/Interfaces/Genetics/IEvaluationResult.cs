using Fe.Core.Interfaces;
using Fe.Mathematics;

namespace ES.MachineLearning.Interfaces.Genetics
{
    public interface IEvaluationResult : IIdentifiable, ISerializable, ITemporal
    {
        #region Properties
        Vector QuantifiedPerformance { get; }
        #endregion
    }
}
