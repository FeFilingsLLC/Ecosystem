using ES.Engine.CenterConsole.ViewModels;
using ES.Engine.CenterConsole.ViewModels.Base;

namespace ES.Engine.CenterConsole.Views;

public partial class S3ManagerPage : ContentPage
{
    #region Members
    private readonly S3PageViewModel _vm = null;
    #endregion

    #region Constructor
    public S3ManagerPage(BaseViewModel parent)
	{
		InitializeComponent();

		_vm = new S3PageViewModel(parent);

        BindingContext = _vm;
	}
	#endregion
}