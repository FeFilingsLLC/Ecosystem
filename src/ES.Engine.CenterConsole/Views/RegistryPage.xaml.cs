using ES.Engine.CenterConsole.ViewModels;
using ES.Engine.CenterConsole.ViewModels.Base;

namespace ES.Engine.CenterConsole.Views;

public partial class RegistryPage : ContentPage
{
    #region Members
    private RegistryPageViewModel _vm;
    #endregion

    #region Constructor
    public RegistryPage(BaseViewModel parentModel)
	{
		InitializeComponent();

        _vm = new RegistryPageViewModel(parentModel);

#pragma warning disable CA1416 // Validate platform compatibility
        BindingContext = _vm;
#pragma warning restore CA1416 // Validate platform compatibility
    }
    #endregion

    #region Methods
    protected override void OnDisappearing()
    {
        base.OnDisappearing();

        _vm.SetRegValues();
    }
    #endregion
}