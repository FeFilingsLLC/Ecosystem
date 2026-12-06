using Fe.Core.Interfaces.FileSystem;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using FCIF = Fe.Core.Interfaces.FileSystem;

namespace ES.Engine.CenterConsole.Assets
{
    internal static class DefaultRegKeys
    {
        #region Constants

        #endregion

        #region Properties
        private static FCIF.IFileSystem FileSystem
        {
            get; set;
        }
        #endregion
    }
}
