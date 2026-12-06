using ES.Engine.CenterConsole.ViewModels;
using ES.Engine.CenterConsole.ViewModels.Base;

namespace ES.Engine.CenterConsole.Views;

public partial class FileManagerPage : ContentPage
{
    #region Members
    private readonly FileManagerViewModel _vm;
    #endregion

    #region Properties

    #endregion

    #region Constructor
    public FileManagerPage(BaseViewModel parent)
	{
		InitializeComponent();

		_vm = new FileManagerViewModel(parent);

        BindingContext = _vm;
    }
    #endregion

    #region Methods

    #endregion
}