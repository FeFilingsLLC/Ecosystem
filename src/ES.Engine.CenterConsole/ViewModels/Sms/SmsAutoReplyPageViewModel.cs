using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.Messaging;
using ES.Engine.CenterConsole.ViewModels.Base;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Fe.Core.Interfaces.Messaging.Sms;

namespace ES.Engine.CenterConsole.ViewModels.Sms
{
    public class SmsAutoReplyPageViewModel : BaseViewModel
    {
        #region Members
        private static ISmsBroker _smsBroker = null;
        private bool _isAutoReplyEnabled = false;
        #endregion

        #region Properties
        public ObservableCollection<SmsHistoryViewModel> Conversations
        {
            get;
            set;
        } = new ObservableCollection<SmsHistoryViewModel>();

        public bool IsAutoReplyEnabled
        {
            get => _isAutoReplyEnabled;
            set => SetProperty(ref _isAutoReplyEnabled, value);
        }

        private ISmsBroker SmsBroker
        {
            get
            {
                try
                {
                    if (_smsBroker == null)
                        _smsBroker = ClassRegistry.GetStaticInstance<ISmsBroker>();
                }
                catch (Exception exc)
                {
                    Logging.Error("Failed to get an Sms broker", exc);
                }

                return _smsBroker;
            }
        }
        #endregion

        #region Constructor
        public SmsAutoReplyPageViewModel(BaseViewModel parent) : base(parent)
        {
            GetMessages();
        }
        #endregion

        #region Methods
        private void GetMessages()
        {
            try
            {
                if (SmsBroker == null)
                    throw new Exception("No Sms broker");

                var msgs = SmsBroker.ReadSmsAsync("+18502612392").Result;

                if (msgs == null)
                    throw new Exception("No messages");

                foreach (var history in msgs)
                {
                    var msgHistory = history.Value;

                    if (msgHistory == null)
                        continue;

                    Conversations.Add(new SmsHistoryViewModel(this, msgHistory));
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to get messages", exc);
            }
        }
        #endregion
    }
}
