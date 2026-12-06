using Fe.Core.Interfaces.Logging;
using ES.Engine.CenterConsole.ViewModels.Base;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels
{
    public class LogEntryViewModel : BaseViewModel
    {
        #region Properties
        public LoggingLevel Level { get; }
        public string Message { get; }
        public string Time { get; }
        #endregion

        #region Constructor
        public LogEntryViewModel(BaseViewModel parent, LoggingLevel level, string msg, DateTime time) : base(parent)
        {
            Level = level;
            Message = msg;
            Time = time.ToShortTimeString();
        }
        #endregion
    }
}
