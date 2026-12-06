using Fe.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace ES.Linux.TestSuite.Tests.Manager
{
    delegate bool TestMethodEntryPoint();
    internal class TestMethod
    {
        #region Members
        private Func<bool> _task;
        private string _name;
        #endregion

        #region Properties
        public string Name => _name;
        #endregion

        #region Constructor
        public TestMethod(Func<bool> task, string name)
        {
            _task = task;
            _name = name;
        }

        public bool ExecuteTests()
        {
            try
            {
                return _task.Invoke();
            }
            catch (Exception exc)
            {
                Logging.Error($"Exception during test {_name}", exc);

                return false;
            }
        }
        #endregion
    }
}
