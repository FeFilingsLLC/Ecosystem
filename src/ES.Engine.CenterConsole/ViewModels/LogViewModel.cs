using ES.Engine.CenterConsole.ViewModels.Base;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Fe.Core.Interfaces.Logging;
using System.Collections.ObjectModel;

namespace ES.Engine.CenterConsole.ViewModels
{
    public class LogViewModel : BaseViewModel
    {
        #region Members
        private ObservableCollection<LogEntryViewModel> _logs = new ObservableCollection<LogEntryViewModel>();
        #endregion

        #region Properties
        public ObservableCollection<LogEntryViewModel> Logs
        {
            get => _logs;
        }
        #endregion

        #region Constructor
        public LogViewModel(BaseViewModel parent) : base(parent)
        {
            ILogger logger = Fe.Core.ClassFactory.ClassRegistry.GetStaticInstance<ILogger>();

            if (logger == null)
                return;

            logger.LogEntered += Logger_LogEntered;
        }

        private void Logger_LogEntered(LoggingLevel level, string message)
        {
            _logs.Add(new LogEntryViewModel(this, level, message, DateTime.Now));

            OnPropertyChanged(nameof(Logs));
        }
        #endregion
    }
}
