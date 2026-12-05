using ES.Engine.CenterConsole.ViewModels.Base;
using ES.Engine.CenterConsole.ViewModels.Routines;

namespace ES.Engine.CenterConsole.Views;

public partial class TaskEditorPage : ContentPage
{
	public TaskEditorPage(RoutineTaskViewModel routineTaskVM)
	{
		InitializeComponent();

		TaskEditorViewModel vm = new TaskEditorViewModel(routineTaskVM);
		
		BindingContext = vm;
	}
}