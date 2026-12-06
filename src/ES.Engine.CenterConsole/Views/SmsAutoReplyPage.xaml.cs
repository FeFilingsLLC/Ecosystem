using ES.Engine.CenterConsole.ViewModels;
using ES.Engine.CenterConsole.ViewModels.Base;
using ES.Engine.CenterConsole.ViewModels.Sms;

namespace ES.Engine.CenterConsole.Views;

public partial class SmsAutoReplyPage : ContentPage
{
	public SmsAutoReplyPage(BaseViewModel parent)
	{
		InitializeComponent();

        var vm = new SmsAutoReplyPageViewModel(parent);

        BindingContext = vm;
    }

    private void conversationsListView_ItemSelected(object sender, SelectedItemChangedEventArgs e)
    {
        if (e.SelectedItem == null)
            return;

        SmsHistoryViewModel smsHistoryViewModel = e.SelectedItem as SmsHistoryViewModel;

        if (smsHistoryViewModel == null)
            return;

        chatListView.BindingContext = smsHistoryViewModel;
    }
}