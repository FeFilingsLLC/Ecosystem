using ES.Engine.CenterConsole.ViewModels;

namespace ES.Engine.CenterConsole.Views;

public partial class EC2ManagerPage : ContentPage
{
    #region Members
    private EC2ManagerViewModel _vm;
    #endregion

    #region Constructor
    public EC2ManagerPage(MainPageViewModel parent)
	{
		InitializeComponent();

        _vm = new EC2ManagerViewModel(parent, EC2InfoPane);

        BindingContext = _vm;
	}
    #endregion

    private void InstancesListView_ItemSelected(object sender, SelectedItemChangedEventArgs e)
    {
        _vm.SelectedInstance = (EC2ViewModel)e.SelectedItem;
    }
}