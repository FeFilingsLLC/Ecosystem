using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.Logging;
using Fe.Core.Interfaces.Registry;
using Fe.Core.Interfaces.Types;
using Fe.Core.Messaging;
using Fe.Data.Interfaces;
using Fe.Environment;
using Fe.TypeResolution;
using IFileSystem = Fe.Core.Interfaces.FileSystem.IFileSystem;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace ES.Engine.CenterConsole.WinUI
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : MauiWinUIApplication
    {
        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            this.InitializeComponent();

            // Logger
            ClassRegistry.RegisterSingleton<ILogger>(typeof(Fe.MauiLib.Windows.WindowsLogger));

            // Registry
            ClassRegistry.RegisterSingleton<IRegistry>(typeof(Fe.MauiLib.Windows.WindowsRegistry));

            // File system
            ClassRegistry.RegisterSingleton<IFileSystem>(typeof(Fe.MauiLib.Windows.WindowsFileSystem));

            // Type Resolver
            ClassRegistry.RegisterSingleton<ITypeResolver>(typeof(DefaultTypeResolver));

            // Environmental settings
            IFileSystem fileSystem = ClassRegistry.GetStaticInstance<IFileSystem>();
            EnvSettings envSettings = EnvSettings.Create()
                .SetDatabasePath(Path.Combine(fileSystem.PublicDocuments, "Data", "sb_data.db"))
#if DEBUG
                .SetDeployDatabase(true);
#else
                ;
#endif

            // Get the manager
            EnvManager manager = EnvManager.GetManager(envSettings);

            manager.Setup();
        }

        protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
    }
}