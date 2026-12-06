using ES.Engine.CenterConsole.ViewModels.Base;

namespace ES.Engine.CenterConsole.Views;

public partial class RoutineManagerPage : ContentPage
{
	private BaseViewModel _parent;
	public RoutineManagerPage(BaseViewModel parentPage)
	{
		InitializeComponent();

		_parent = parentPage;

		BindingContext = new ViewModels.Routines.RoutineManagerViewModel(_parent);
    }
}