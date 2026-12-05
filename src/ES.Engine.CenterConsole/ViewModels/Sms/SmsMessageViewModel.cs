using Fe.Core.Interfaces.Messaging;
using Fe.Core.Interfaces.Messaging.Sms;
using Fe.Core.Serialization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels.Sms
{
    public class SmsMessageViewModel
    {
        #region Members
        ISmsMessage _message;
        #endregion

        #region Properties
        public string Message { get; private set; }
        public string Recipient { get; private set; }
        public string TimeStamp { get; private set; }
        public HorizontalAlignment HAlignment { get; private set; }
        public Color BackgroundColor { get; private set; }
        #endregion

        #region Constructor
        public SmsMessageViewModel(ISmsMessage message)
        {
            if (message == null)
                throw new ArgumentNullException(nameof(message));

            _message = message;

            Message = message.Message.ToString();
            Recipient = message.Recipient;
#pragma warning disable CA1416 // Validate platform compatibility
            HAlignment = GetHorizontalAlignment(Recipient);
#pragma warning restore CA1416 // Validate platform compatibility
            TimeStamp = message.Timestamp.ToString();
            BackgroundColor = Recipient == "Me" ? Colors.AliceBlue : Colors.Beige;
        }
        #endregion

        #region Methods
        [SupportedOSPlatform("windows10.0.17763.0")]
        [SupportedOSPlatform("android21.0")]
        private HorizontalAlignment GetHorizontalAlignment(string recipient)
        {
            return recipient == "Me" ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }
        #endregion
    }
}
