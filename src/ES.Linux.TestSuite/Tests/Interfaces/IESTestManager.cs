using ES.Linux.TestSuite.Tests.Manager;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace ES.Linux.TestSuite.Tests.Interfaces
{
    public interface IESTestManager
    {
        #region Properties
        public int TestCount { get; }
        #endregion

        #region Methods
        public bool RunTests();
        #endregion
    }
}
