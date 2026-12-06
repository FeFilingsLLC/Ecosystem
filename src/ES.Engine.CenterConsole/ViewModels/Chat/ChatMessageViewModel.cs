using ES.Engine.CenterConsole.ViewModels.Base;
using ES.Proto.Chat;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels.Chat
{
    public class ChatMessageViewModel : LLMProxyAccessBase
    {
        #region Members
        private ChatMessage _message;
        #endregion

        #region Properties
        public string Role { get; set; }
        public string Content { get; set; }
        public ChatMessage Message
        {
            get => _message;
            set => SetProperty(ref _message, value);
        }

        #endregion

        #region Constructor
        public ChatMessageViewModel(BaseViewModel parent, ChatMessage message) : base(parent)
        {
            Role = message.Role;
            Content = message.Content;
            _message = message;
        }
        #endregion

        #region Methods

        #endregion
    }
}
