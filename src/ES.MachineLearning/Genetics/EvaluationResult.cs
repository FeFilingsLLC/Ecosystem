using Fe.Core;
using Fe.Core.Interfaces;
using ES.MachineLearning.Interfaces.Actors;
using ES.MachineLearning.Interfaces.Genetics;
using Fe.Mathematics;
using System;

namespace ES.MachineLearning.Genetics
{
    public class EvaluationResult : IdentifiableBase, IEvaluationResult
    {
        #region Properties
        public string SerializedOutput => throw new NotImplementedException();

        public DateTime TimeStamp { get; }

        public Vector QuantifiedPerformance { get; }
        #endregion

        #region Constructor
        public EvaluationResult() : this(new Vector(0))
        {

        }

        /// <summary>
        /// Default constructor
        /// </summary>
        public EvaluationResult(Vector quantifiedPerformance) : this(DateTime.Now, quantifiedPerformance)
        {
        }

        /// <summary>
        /// Specified timestamp
        /// </summary>
        public EvaluationResult(DateTime timeStamp, Vector quantifiedPerformance)
        {
            TimeStamp = timeStamp;
            QuantifiedPerformance = quantifiedPerformance;
        }
        #endregion

        #region Methods
        public bool Deserialize(string input)
        {
            throw new NotImplementedException();
        }
        #endregion
    }
}
