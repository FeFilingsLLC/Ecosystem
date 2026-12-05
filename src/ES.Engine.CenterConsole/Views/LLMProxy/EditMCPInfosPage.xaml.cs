using ES.Engine.CenterConsole.ViewModels.Base;

namespace ES.Engine.CenterConsole.Views;

public partial class EditMCPInfosPage : ContentPage
{
	public EditMCPInfosPage(LLMProxyAccessBase baseModel)
	{
		InitializeComponent();

		BindingContext = baseModel;
	}
}