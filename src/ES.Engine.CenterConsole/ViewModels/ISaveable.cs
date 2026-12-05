using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels
{
    internal interface ISaveable
    {
        #region Methods
        bool SaveChanges();
        bool UndoChanges();
        #endregion
    }
}
