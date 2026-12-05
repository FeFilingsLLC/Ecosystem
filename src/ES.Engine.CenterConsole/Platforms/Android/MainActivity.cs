using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Service.Autofill;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.Logging;
using Fe.Core.Interfaces.Messaging;
using Fe.Core.Interfaces.Messaging.Sms;
using Fe.Core.Interfaces.Registry;
using Fe.Core.Interfaces.Types;
using Fe.Core.Messaging;
using Fe.Data.Interfaces;
using Fe.Environment;
using Fe.MauiLib.Android;
using Fe.MauiLib.Android.Sms;
using Fe.TypeResolution;
using IFileSystem = Fe.Core.Interfaces.FileSystem.IFileSystem;

namespace ES.Engine.CenterConsole
{
    [Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
    public class MainActivity : MauiAppCompatActivity
    {
        #region Constants

        #endregion

        protected override void OnCreate(Bundle savedInstanceState)
        {
            base.OnCreate(savedInstanceState);

            // Register Components
            RegisterComponents();

            // Environmental settings
            IFileSystem fileSystem = ClassRegistry.GetStaticInstance<IFileSystem>();
            EnvSettings envSettings = EnvSettings.Create()
                .SetDatabasePath(Path.Combine(fileSystem.PublicDocuments, "Data", "es_data.db"))
#if DEBUG
                .SetDeployDatabase(true);
#else
                ;
#endif

            // Get the manager
            EnvManager manager = EnvManager.GetManager(envSettings);

            manager.Setup();
        }

        static bool _isRegistered = false;
        private void RegisterComponents()
        {
            if (_isRegistered)
                return;

            _isRegistered = true;

            // Logger
            ClassRegistry.RegisterSingleton<ILogger>(typeof(AndroidLogger));

            // File system
            ClassRegistry.RegisterSingleton<IFileSystem>(typeof(AndroidFileSystem));

            // Set logging level
            Logging.Level = LoggingLevel.Error;

            // Registry
            ClassRegistry.RegisterSingleton<IRegistry>(typeof(AndroidRegistry));


            // Type Resolver
            ClassRegistry.RegisterSingleton<ITypeResolver>(typeof(DefaultTypeResolver));

            // Sms Handler
            ClassRegistry.RegisterSingleton<ISmsBroker>(typeof(SmsHandler));

            // Set the default reciever for the Sms handler
            ISmsBroker smsBroker = ClassRegistry.GetStaticInstance<ISmsBroker>();
            ((SmsHandler)smsBroker).SetReciever("+18505307327");
        }
    }
}