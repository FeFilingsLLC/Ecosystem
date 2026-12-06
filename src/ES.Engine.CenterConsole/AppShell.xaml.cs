using ES.Engine.CenterConsole.Blazor;
using ES.Engine.CenterConsole.Services;

namespace ES.Engine.CenterConsole
{
    public partial class AppShell : Shell
    {
        /// <summary>
        /// Two routes for now: the console, and the setup screen that gives it an address and a certificate.
        /// The tab bar the owner asked for comes with the shell chrome; this is the smallest thing that lets the
        /// integrity test run — the pages render, and a server whose certificate does not chain is refused.
        /// </summary>
        public AppShell(MainHostPage console, SetupPage setup)
        {
            InitializeComponent();

            Items.Add(new ShellContent { Route = "console", Content = console });
            Items.Add(new ShellContent { Route = "setup", Content = setup });
        }
    }
}
