using Fe.Core;
using ES.MachineLearning.Interfaces.Actors;
using ES.MachineLearning.Interfaces.Genetics;
using Fe.Attributes;
using System;
using System.Collections.Generic;
using ES.ShaBreaker.Utilities;
using System.Threading.Tasks;
using System.Net;
using System.Collections;
using Fe.Utilities;

namespace ES.MachineLearning.Genetics
{
    public delegate void GenAlgSolutionFoundHandler(IGenetic bestPerformer);
    internal class GenAlgManager : LocalAttributeMap, IGenAlgManager
    {
        #region Constants
        public const int MAX_OFFSPRING = 100;
        #endregion

        #region Members
        private IActor _initialActor;
        private IEvaluator _evaluator;
        private int _popSize;
        private List<IGenetic> _population;
        private Dictionary<string, IEvaluationResult> _evalResults;
        #endregion

        #region Properties
        /// <summary>
        /// No adding or removing
        /// </summary>
        public bool IsReadOnly => true;

        /// <summary>
        /// Get the actors
        /// </summary>
        public IActor Actor => _initialActor;

        /// <summary>
        /// Get the evaluators
        /// </summary>
        public IEvaluator Evaluator => _evaluator;

        /// <summary>
        /// The population of actors
        /// </summary>
        public IList<IGenetic> Population => _population;

        #region Private

        #endregion

        #endregion

        #region Constructors
        public GenAlgManager(IActor actor, IEvaluator evaluator, int populationSize)
        {
            _initialActor = actor;
            _evaluator = evaluator;
            _popSize = populationSize;
            _population = new List<IGenetic>();
            _evalResults = new Dictionary<string, IEvaluationResult>();
        }
        #endregion

        #region Methods
        private IEvaluationResult GetEval(IGenetic actor)
        {
            if (actor == null)
                return null;

            lock(_evalResults)
                if (_evalResults.ContainsKey(actor.Identifier))
                    return _evalResults[actor.Identifier];

            if (!_evaluator.TryEvaluation((IActor)actor, out IEvaluationResult evalResult))
                throw new Exception("Failure to evaluate actor during training");

            lock(_evalResults)
                _evalResults[actor.Identifier] = evalResult;

            return evalResult;
        }

        private void InitializePopulation(double mutationRate)
        {
            // Holds reference to the best
            //  performing actor
            Logging.Info("Initializing Population");
            if (!_initialActor.TryCloneAndMutate(0, out IGenetic bestActor))
                throw new Exception("Failure to clone original actor");

            Logging.Debug("Initializing Population");
            int toAddCount = _popSize - _population.Count;
            for (int i = 0; i < toAddCount; i++)
            {
                if (!bestActor.TryCloneAndMutate(mutationRate, out IGenetic curActor))
                    throw new Exception("Failure to clone initial population actor");

                _population.Add(curActor);
            }
        }

        /// <summary>
        /// Attempt to train the actor
        ///  against the evaluator
        /// </summary>
        public bool TryTrain(TimeSpan runTime, double mutationRate, out IGenetic bestPerformer)
        {
            bestPerformer = null;

            // Clear the evaluation results
            _evalResults.Clear();

            if (_population.Count == 0)
                InitializePopulation(mutationRate);

            DateTime startTime = DateTime.Now;
            try
            {
                int curIteration = 0;
                
                // Perform [iterations] number of loops
                while (DateTime.Now < startTime + runTime)
                {
                    (IGenetic bestActor, IGenetic worstActor) = GetBestAndWorstActors();
                    bestPerformer = bestActor;

                    if (_population.Contains(worstActor))
                    {
                        Logging.Verbose($"Removing worst actor {worstActor.Identifier}");
                        _population.Remove(worstActor);
                    }

                    // Pick random two parents
                    Logging.Verbose($"Iter: {curIteration}");

                    int toAddCount = Math.Max(0, _popSize - _population.Count);
                    for (int i = 0; i < toAddCount; i++)
                    {
                        // Pick two random parents
                        IGenetic left = bestActor;
                        IGenetic right = _population[RNG.NextInt % _population.Count];

                        Logging.Verbose($"Crossover between {left.Identifier} and {right.Identifier}");

                        // Crossover and mutate
                        if (!left.TryCrossoverMutation(right, mutationRate, out IGenetic child))
                            throw new Exception("Failure to perform crossover mutation");

                        Logging.Verbose($"Adding child actor {child.Identifier}");

                        lock (_population)
                            _population.Add(child);
                    }

                    curIteration++;
                }

                Logging.Info($"Training complete: {curIteration} iterations");
            }
            catch (Exception exc)
            {
                Logging.Error($"Error during training: {exc.Message}\n{exc.StackTrace}");

                return false;
            }

            return true;
        }

        private (IGenetic, IGenetic) GetBestAndWorstActors()
        {
            IGenetic bestActor = null;
            IGenetic worstActor = null;
            IEvaluationResult bestResult = null;
            IEvaluationResult worstResult = null;
            foreach (IGenetic actor in _population)
            {
                IEvaluationResult eval = GetEval(actor);
                if (bestActor == null || eval.QuantifiedPerformance > bestResult.QuantifiedPerformance)
                {
                    bestActor = actor;
                    bestResult = eval;
                }
                if (worstActor == null || eval.QuantifiedPerformance < worstResult.QuantifiedPerformance)
                {
                    worstActor = actor;
                    worstResult = eval;
                }
            }
            Logging.Verbose($"Best Actor: {bestActor.Identifier} with performance {bestResult.QuantifiedPerformance[0]}");
            Logging.Verbose($"Worst Actor: {worstActor.Identifier} with performance {worstResult.QuantifiedPerformance[0]}");
            return (bestActor, worstActor);
        }
        #endregion
    }
}
