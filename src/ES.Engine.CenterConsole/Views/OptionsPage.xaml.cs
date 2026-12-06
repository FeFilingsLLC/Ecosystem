using ES.Engine.CenterConsole.ViewModels;
using ES.Engine.CenterConsole.ViewModels.Base;

namespace ES.Engine.CenterConsole.Views;

public partial class OptionsPage : ContentPage
{
	public OptionsPage(BaseViewModel parent)
	{
		InitializeComponent();

		BindingContext = new OptionsViewModel(parent);
	}
}