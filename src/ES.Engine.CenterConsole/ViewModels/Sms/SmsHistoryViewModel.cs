using ES.Engine.CenterConsole.ViewModels.Base;
using Fe.Core.Interfaces.Messaging;
using Fe.Core.Interfaces.Messaging.Sms;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels.Sms
{
    public class SmsHistoryViewModel : BaseViewModel
    {
        #region Members
        private ISmsHistory _history;
        #endregion

        #region Properties
        public ObservableCollection<SmsMessageViewModel> SmsMessages
        {
            get;
            set;
        } = new ObservableCollection<SmsMessageViewModel>();

        public string Count
        {
            get => _history.Count.ToString();
        }

        public string Participants
        {
            get
            {
                StringBuilder stringBuilder = new StringBuilder();

                foreach (string part in _history.Participants)
                {
                    stringBuilder.Append(part);
                    stringBuilder.Append(", ");

                    if (stringBuilder.Length > 10)
                        break;
                }

                return stringBuilder.ToString().TrimEnd(',', ' ');
            }
        }

        public string LastMessage
        {
            get
            {
                if (_history.Count == 0)
                    return string.Empty;
                var lastMessage = _history.LastOrDefault();
                return lastMessage != null ? lastMessage.Message.ToString() : string.Empty;
            }
        }

        public DateTime LastMessageTime
        {
            get => _history.LastOrDefault()?.Timestamp ?? DateTime.MinValue;
        }
        #endregion

        public SmsHistoryViewModel(BaseViewModel parent, ISmsHistory history) : base(parent)
        {
            if (history == null)
                throw new ArgumentNullException(nameof(history));

            _history = history;

            foreach (var message in _history)
            {
                var messageViewModel = new SmsMessageViewModel(message);
                SmsMessages.Add(messageViewModel);
            }
        }
    }
}
