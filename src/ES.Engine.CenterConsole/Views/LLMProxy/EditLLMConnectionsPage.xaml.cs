using ES.Engine.CenterConsole.ViewModels.Base;

namespace ES.Engine.CenterConsole.Views;

public partial class EditLLMConnectionsPage : ContentPage
{
	public EditLLMConnectionsPage(LLMProxyAccessBase baseModel)
	{
		InitializeComponent();

		BindingContext = baseModel;
	}
}