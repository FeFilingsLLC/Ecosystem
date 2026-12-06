using Fe.Core.Interfaces;
using System;

namespace ES.MachineLearning.Interfaces.Genetics
{
    public interface IGenetic : IIdentifiable
    {
        #region Properties
        double Fitness { get; }

        /// <summary>
        /// Generation of this instance
        /// </summary>
        ulong Generation { get; }

        /// <summary>
        /// Similar to the DNA of
        ///  an organism. Used to
        ///  create this instance
        /// </summary>
        byte[] Seed { get; }
        #endregion

        #region Methods
        /// <summary>
        /// Clone this instance and mutate
        /// </summary>
        bool TryCloneAndMutate(double rate, out IGenetic output);

        /// <summary>
        /// Use another instance to
        ///  create a blended clone
        ///  with mutations
        /// </summary>
        bool TryCrossoverMutation(IGenetic genetic, double rate, out IGenetic output);
        #endregion
    }
}
