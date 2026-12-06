using ES.Engine.CenterConsole.ViewModels.Base;
using ES.Engine.CenterConsole.ViewModels.Chat;

namespace ES.Engine.CenterConsole.Views;

public partial class ChatPage : ContentPage
{
	public ChatPage(BaseViewModel parent)
	{
		InitializeComponent();

		BindingContext = new ChatPageViewModel(parent);
    }
}