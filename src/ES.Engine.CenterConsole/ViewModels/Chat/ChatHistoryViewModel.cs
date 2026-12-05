using ES.Engine.CenterConsole.ViewModels.Base;
using ES.Proto.Chat;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.CenterConsole.ViewModels.Chat
{
    public class ChatHistoryViewModel : LLMProxyAccessBase
    {
        #region Members
        ChatHistory _history = null;
        #endregion

        #region Properties
        public string ID { get; set; }
        public string Name { get; set; }
        public ChatHistory History
        {
            get => _history;
            set => EnterChatHistory(value);
        }

        public ObservableCollection<ChatMessageViewModel> Chats { get; set; } = new ObservableCollection<ChatMessageViewModel>();
        #endregion

        #region Constructor
        public ChatHistoryViewModel(BaseViewModel parent, ChatHistory history, string name) : base(parent)
        {
            Name = name;
            History = history;
        }
        #endregion

        #region Methods
        void EnterChatHistory(ChatHistory history)
        {
            Chats.Clear();

            SetProperty(ref _history, history);

            if (history != null)
                foreach (var message in history.Messages)
                    Chats.Add(new ChatMessageViewModel(this, message));
        }
        #endregion
    }
}
