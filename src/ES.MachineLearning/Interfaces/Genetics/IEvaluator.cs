using Protobuf.Text;
using Fe.Core;
using Fe.Core.Interfaces;
using Fe.Core.Serialization;
using ES.MachineLearning.Interfaces.Actors;
using System;

using feProto = Fe.Proto;
using sbProto = ES.Proto;

namespace ES.MachineLearning.Interfaces.Genetics
{
    /// <summary>
    /// Evaluation args containing eval results
    /// </summary>
    public class EvaluationCompleteArgs : EventArgs, ISerializable
    {
        #region Properties
        /// <summary>
        /// Evaluation success flag
        /// </summary>
        public bool IsSuccessful { get; private set; }

        /// <summary>
        /// Evaluation results
        /// </summary>
        public IEvaluationResult Result { get; private set; }

        public string SerializedOutput
        {
            get
            {
                try
                {
                    
                    sbProto.MachineLearning.EvaluationCompleteArgs protoArgs = new sbProto.MachineLearning.EvaluationCompleteArgs()
                    {
                        Issuccessful = IsSuccessful
                    };

                    if (!CrossPlatSerializer.TrySerialize(protoArgs.Evaluationresult, out string output))
                        throw new Exception($"Failure to serialize inner evaluation result");

                    protoArgs.Evaluationresult = output;

                    return protoArgs.ToString();
                }
                catch (Exception exc)
                {
                    Logging.Error($"Failure to serialize evaluation complete args: {exc.Message}\n{exc.StackTrace}");
                }

                return string.Empty;
            }
        }
        #endregion

        #region Constructor
        /// <summary>
        /// Constructor
        /// </summary>
        public EvaluationCompleteArgs(bool isSuccessful, IEvaluationResult result)
        {
            IsSuccessful = isSuccessful;
            Result = result;
        }

        /// <summary>
        /// Deserialize into args
        /// </summary>
        public bool Deserialize(string input)
        {
            try
            {
                var protoArgs = TextParser.Default.Parse<sbProto.MachineLearning.EvaluationCompleteArgs>(input);
                IsSuccessful = protoArgs.Issuccessful;
                if (!CrossPlatSerializer.TryDeserialize(protoArgs.Evaluationresult, out object res))
                    throw new Exception("Failure to deserialize inner evaluation result");

                Result = (IEvaluationResult)res;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to deserialize evaluation complete args: {exc.Message}\n{exc.StackTrace}");

                return false;
            }

            return true;
        }
        #endregion
    }
    
    /// <summary>
    /// Delegate function for an
    ///  evaluation complete handler
    /// </summary>
    public delegate void EvaluationCompleteHandler(object sender, EvaluationCompleteArgs args);
    
    /// <summary>
    /// Evaluator interface
    /// </summary>
    public interface IEvaluator : IIdentifiable, ISerializable
    {
        #region Properties

        #endregion

        #region Events
        event EvaluationCompleteHandler EvaluationCompleted;
        #endregion

        #region Methods
        bool TryEvaluation(IActor actor, out IEvaluationResult result);
        #endregion
    }
}
