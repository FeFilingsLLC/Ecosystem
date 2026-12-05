using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Text;

namespace ES.Routine.Interfaces
{
    public static class RoutineHelper
    {
        public static bool RemoveConfigPair(ConfigPair pair, Configuration config)
        {
            if (pair == null || config == null)
                return false;

            return config.Pairs.Remove(pair);
        }
    }
}
