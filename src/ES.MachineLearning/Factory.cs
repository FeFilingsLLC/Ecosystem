using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces;
using Fe.Data.Interfaces;
using ES.MachineLearning.Genetics;
using ES.MachineLearning.Interfaces.Actors;
using ES.MachineLearning.Interfaces.Genetics;
using System;
using Fe.Core.Interfaces.Registry;

namespace ES.MachineLearning
{
    public static class Factory
    {
        #region Methods
        /// <summary>
        /// Attempt to build a gen
        ///  alg manager
        /// </summary>
        public static bool TryBuildGenAlgManager(GenAlgConfig config, out IGenAlgManager output)
        {
            // Initialize output
            output = null;

            // Attempt to create a manager
            try
            {
                IRegistry registry = ClassRegistry.GetStaticInstance<IRegistry>();

                if (registry == null)
                {
                    Logging.Error("Failure to get registry from class registry");

                    return false;
                }

                output = new GenAlgManager(config.StartingActor, config.Evaluator, config.PopulationSize);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failure to build manager: {exc.Message}\n{exc.StackTrace}");

                return false;
            }

            return true;
        }

        #region Private

        #endregion

        #endregion
    }
}
