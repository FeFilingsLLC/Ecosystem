using Fe.Core;
using ES.MachineLearning.Interfaces.Actors;
using ES.MachineLearning.Interfaces.Genetics;
using Fe.Attributes;
using Fe.TypeResolution;
using System;

namespace ES.MachineLearning.Genetics
{
    public abstract class EvaluatorBase : AttributeMapBase, IEvaluator
    {
        #region Events
        public event EvaluationCompleteHandler EvaluationCompleted;
        #endregion

        #region Methods
        // Attempt an evaluation
        public bool TryEvaluation(IActor actor, out IEvaluationResult result)
        {
            // Set output result
            result = null;

            // Attempt evaluation
            try
            {
                result = _evaluate(actor);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure during evaluation: {exc.Message}\n{exc.StackTrace}");

                // Return failure
                return false;
            }

            // Return success
            return true;
        }
        #endregion

        #region Abstract
        /// <summary>
        /// Implement in overriding classes
        /// </summary>
        protected abstract IEvaluationResult _evaluate(IActor actor);
        #endregion
    }
}
