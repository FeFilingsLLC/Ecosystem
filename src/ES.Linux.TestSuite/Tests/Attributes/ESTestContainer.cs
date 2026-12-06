using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Linux.TestSuite.Tests.Attributes
{
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
    internal class ESTestContainer : Attribute
    {
        #region Properties
        public string ContainerName { get; set; }
        #endregion

        #region Constructor
        public ESTestContainer(string containerName)
        {
            ContainerName = containerName;
        }
        #endregion
    }
}
