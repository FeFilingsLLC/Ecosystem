using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

/*
 * Marks a test case
 */
namespace ES.Linux.TestSuite.Tests.Attributes
{

    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    internal class ESTestCase : Attribute
    {
        #region Properties
        public string TestName { get; set; }
        public string TestDescription { get; set; }
        #endregion

        #region Constructor
        public ESTestCase(string testName, string testDescription)
        {
            TestName = testName;
            TestDescription = testDescription;
        }
        #endregion
    }
}
