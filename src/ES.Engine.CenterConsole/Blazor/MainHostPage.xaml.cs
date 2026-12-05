using ES.Engine.CenterConsole.Services;

namespace ES.Engine.CenterConsole.Blazor
{
    public partial class MainHostPage : ContentPage
    {
        private readonly DeviceCentralHost _host;

        public MainHostPage(DeviceCentralHost host)
        {
            InitializeComponent();

            _host = host;
        }

        private async void OnSetupClicked(object sender, EventArgs e) => await Shell.Current.GoToAsync("//setup");

        /// <summary>
        /// Load the profile's certificate BEFORE the first page renders. The pages dial as soon as they appear, and
        /// the certificate has to be in hand by then — preparing it lazily would mean the first request on a fresh
        /// launch reports "no certificate" for a profile that has one.
        /// </summary>
        protected override async void OnAppearing()
        {
            base.OnAppearing();

            try
            {
                await _host.PrepareAsync();
            }
            catch (Exception exc)
            {
                // A profile whose certificate will not load is a state the pages already render; it must not take
                // the app down before it can say so.
                Console.Error.WriteLine($"[console] could not prepare the connection: {exc.Message}");
            }
        }
    }
}
