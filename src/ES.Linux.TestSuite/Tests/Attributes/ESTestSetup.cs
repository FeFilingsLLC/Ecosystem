using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

/*
 * Used to mark the method which should
 *  run before any tests are started
 */
namespace ES.Linux.TestSuite.Tests.Attributes
{
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    internal class ESTestSetup : Attribute
    {
        #region Constructor
        public ESTestSetup() { }
        #endregion
    }
}
