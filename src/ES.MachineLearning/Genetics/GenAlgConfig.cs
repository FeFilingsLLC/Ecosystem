using ES.MachineLearning.Interfaces.Actors;
using ES.MachineLearning.Interfaces.Genetics;
using System;
using System.Collections.Generic;
using System.Text;

namespace ES.MachineLearning.Genetics
{
    public struct GenAlgConfig
    {
        public IActor StartingActor { get; set; }
        public IEvaluator Evaluator { get; set; }
        public int PopulationSize { get; set; }
    }
}
