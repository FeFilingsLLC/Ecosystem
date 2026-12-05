using Fe.Core;
using ES.MachineLearning.Interfaces.Genetics;
using Fe.Attributes;
using System;
using ES.MachineLearning.Interfaces.Actors;

namespace ES.MachineLearning.Genetics
{
    public abstract class GeneticBase : IdentifiableBase, IGenetic, IActor
    {
        #region Members
        private ulong _generation;
        #endregion

        #region Properties
        /// <summary>
        /// This instance's generation
        /// </summary>
        public ulong Generation => _generation;

        /// <summary>
        /// Get the seed for this
        ///  genetic object
        /// </summary>
        public byte[] Seed
        {
            get
            {
                try
                {
                    return _getSeed();
                }
                catch (Exception exc)
                {
                    Logging.Error($"Failure to get seed", exc);
                }

                return Array.Empty<byte>();
            }
        }

        public double Fitness
        {
            get
            {
                try
                {
                    return _getFitness();
                }
                catch (Exception exc)
                {
                    Logging.Error($"Failure to get fitness", exc);
                }
                return double.MinValue;
            }
        }
        #endregion

        #region Methods
        /// <summary>
        /// Clone this instanct and
        ///  perform a scalar mutation
        /// </summary>
        public bool TryCloneAndMutate(double rate, out IGenetic output)
        {
            // Initialize to null
            output = null;

            // Call abstract method
            try
            {
                output = _cloneAndMutate(rate);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to perform crossover mutation: {exc.Message}\n{exc.StackTrace}");

                return false;
            }

            return true;
        }

        /// <summary>
        /// Perform crossover mutation
        /// </summary>
        public bool TryCrossoverMutation(IGenetic genetic, double rate, out IGenetic output)
        {
            // Initialize to null
            output = null;

            // Call abstract method
            try
            {
                output = _crossoverMutation(genetic, rate);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to perform crossover mutation: {exc.Message}\n{exc.StackTrace}");

                return false;
            }

            return true;
        }
        #endregion

        #region Methods
        private void IncrementGeneration(IGenetic genetic)
        {
            ulong otherGen = (genetic is GeneticBase gb) ? gb._generation : 0L;

            ((GeneticBase)genetic)._generation = Math.Max(_generation, otherGen) + 1;
        }
        #endregion

        #region Abstract
        protected abstract IGenetic _cloneAndMutate(double rate);
        protected abstract IGenetic _crossoverMutation(IGenetic genetic, double rate);
        protected abstract byte[] _getSeed();
        protected abstract double _getFitness();
        protected void SetGeneration(ulong generation)
        {
            _generation = generation;
        }
        #endregion
    }
}
