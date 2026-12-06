using ES.Engine.CenterConsole.ViewModels.Base;
using ES.Engine.CenterConsole.Views;
using ES.Proto.Agents;
using ES.Proto.Chat;
using Fe.Core;
using Fe.Core.ClassFactory;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Windows.Input;

namespace ES.Engine.CenterConsole.ViewModels.Chat
{
    public class ChatPageViewModel : LLMProxyAccessBase
    {
        #region Members
        private ChatHistoryViewModel _selectedChat;
        private LLMConnectionViewModel _selectedLLMConnection;
        string _newMessageContent = string.Empty;
        #endregion

        #region Properties
        public ObservableCollection<ChatHistoryViewModel> Chats { get; set; } = new ObservableCollection<ChatHistoryViewModel>();
        public ObservableCollection<MCPInfoViewModel> MCPInfos { get; set; } = new ObservableCollection<MCPInfoViewModel>();
        public ObservableCollection<LLMConnectionViewModel> LLMConnections { get; set; } = new ObservableCollection<LLMConnectionViewModel>();

        public ChatHistoryViewModel SelectedChat
        {
            get => _selectedChat;
            set => SetProperty(ref _selectedChat, value);
        }

        public LLMConnectionViewModel SelectedLLMConnection
        {
            get => _selectedLLMConnection;
            set => SetProperty(ref _selectedLLMConnection, value);
        }

        public string NewMessageContent
        {
            get => _newMessageContent;
            set => SetProperty(ref _newMessageContent, value);
        }

        public ICommand SaveChatHistoryCommand => new Command<ChatHistoryViewModel>(SaveChatHistory);
        public ICommand DeleteChatHistoryCommand => new Command<ChatHistoryViewModel>(DeleteChatHistory);
        public ICommand NewChatHistoryCommand => new Command(NewChatHistory);
        public ICommand SendMessageCommand => new Command<string>(SendMessage);
        public ICommand ManageMCPCommand => new Command(ManageMCP);
        public ICommand ManageLLMCommand => new Command(ManageLLM);
        #endregion

        #region Constructor
        public ChatPageViewModel(BaseViewModel parent) : base(parent)
        {
            LoadChatHistories();

            LoadMCPInfos();

            LoadLlmConnections();
        }
        #endregion

        #region Methods
        async void ManageMCP()
        {
            try
            {
                await Shell.Current.Navigation.PushAsync(new EditMCPInfosPage(this));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to manage MCPs", exc);
            }
        }

        async void ManageLLM()
        {
            try
            {
                await Shell.Current.Navigation.PushAsync(new EditLLMConnectionsPage(this));
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to manage LLM connections", exc);
            }
        }
        void LoadMCPInfos()
        {
            try
            {
                var mcpInfoIds = ProxyClient.GetMCPList();
                foreach (var mcpInfoId in mcpInfoIds)
                {
                    var mcpInfo = ProxyClient.GetMCPInfo(mcpInfoId);
                    MCPInfos.Add(new MCPInfoViewModel(this, mcpInfo));
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to load MCP infos", exc);
            }
        }

        void LoadLlmConnections()
        {
            try
            {
                var llmConnectionIds = ProxyClient.GetLLMConnectionList();
                foreach (var llmConnectionId in llmConnectionIds)
                {
                    var llmConnectionInfo = ProxyClient.GetLLMConnection(llmConnectionId);
                    LLMConnections.Add(new LLMConnectionViewModel(this, llmConnectionInfo));
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to load LLM connections", exc);
            }
        }

        void LoadChatHistories()
        {
            // Look in the app data directory and load previous chat histories
            Fe.Core.Interfaces.FileSystem.IFileSystem fs = ClassRegistry.GetStaticInstance<Fe.Core.Interfaces.FileSystem.IFileSystem>();

            try
            {
                string chatPath = Path.Combine(fs.LocalAppData, "chat_histories");

                if (!Directory.Exists(chatPath))
                    Directory.CreateDirectory(chatPath);

                string[] filesAvailable = Directory.GetFiles(chatPath, "*.json");

                foreach (string fileName in filesAvailable)
                {
                    string json = File.ReadAllText(fileName);
                    ChatHistory history = ChatHistory.Parser.ParseJson(json);
                    ChatHistoryViewModel chatHistory = new ChatHistoryViewModel(this, history, Path.GetFileNameWithoutExtension(fileName));
                    Chats.Add(chatHistory);
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to load chat histories", exc);
            }
        }

        void NewChatHistory()
        {
            // Create a new chat history with a default name and add it to the collection
            string defaultName = $"Chat_{DateTime.Now:yyyyMMdd_HHmmss}";
            ChatHistoryViewModel chatHistory = new ChatHistoryViewModel(this, new ChatHistory(), defaultName);
            Chats.Add(chatHistory);
            SelectedChat = chatHistory;
        }

        void SendMessage(string content)
        {
            if (SelectedChat == null || SelectedLLMConnection == null || string.IsNullOrWhiteSpace(content))
                return;

            // Add the new message to the selected chat history
            ChatMessage message = new ChatMessage
            {
                Content = content,
                Role = "user"
            };

            Prompt newPrompt = new Prompt()
            {
                Id = Guid.NewGuid().ToString(),
                Text = content,
                Tag = "user"
            };

            try
            {
                var reply = ProxyClient.Chat(SelectedChat.History,
                                             SelectedLLMConnection.ID,
                                             newPrompt);
                
                if (reply.Status.Success)
                {
                    SelectedChat.History = reply.ChatResponse;
                    NewMessageContent = string.Empty;
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to send message", exc);
            }
        }

        void SaveChatHistory(ChatHistoryViewModel chatHistory)
        {
            // Save the given chat history to a file in the app data directory
            Fe.Core.Interfaces.FileSystem.IFileSystem fs = ClassRegistry.GetStaticInstance<Fe.Core.Interfaces.FileSystem.IFileSystem>();
            try
            {
                string chatPath = Path.Combine(fs.LocalAppData, "chat_histories");
                if (!Directory.Exists(chatPath))
                    Directory.CreateDirectory(chatPath);
                string fileName = Path.Combine(chatPath, $"{chatHistory.Name}.json");
                string json = chatHistory.History.ToString();
                File.WriteAllText(fileName, json);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to save chat history", exc);
            }
        }

        void DeleteChatHistory(ChatHistoryViewModel chatHistory)
        {
            // Delete the given chat history file from the app data directory
            Fe.Core.Interfaces.FileSystem.IFileSystem fs = ClassRegistry.GetStaticInstance<Fe.Core.Interfaces.FileSystem.IFileSystem>();
            try
            {
                string chatPath = Path.Combine(fs.LocalAppData, "chat_histories");
                string fileName = Path.Combine(chatPath, $"{chatHistory.Name}.json");
                if (File.Exists(fileName))
                    File.Delete(fileName);

                if (Chats.Contains(chatHistory))
                    Chats.Remove(chatHistory);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to delete chat history", exc);
            }
        }
        #endregion
    }
}
