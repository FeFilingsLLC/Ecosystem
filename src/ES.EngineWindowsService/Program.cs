using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.Interfaces.Logging;
using Fe.Core.Interfaces.Registry;
using Fe.Core.Interfaces.Types;
using Fe.Data.Interfaces;
using ES.Engine.Data;
using Fe.Environment;
using Serilog.Core;
using System;
using Fe.TypeResolution;
using esengineWindowsService.Platform;

namespace esengineWindowsService
{
    public class Program
    {
        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        static void Main()
        {
            Console.WriteLine();

            // Register components for
            //  the Ecosystem
            RegisterComponents();

            // Subscribe to application
            //  events
            SubscribeToAppEvents();

            // Environmental settings
            EnvSettings envSettings = EnvSettings.Create()
                .SetDeployDatabase()
                .SetDatabasePath("C:\\Program Files\\ESEngine\\Data\\es_data.db")
                .SetESEngineServiceAddress("0.0.0.0", "50050");

            // Get the manager
            EnvManager manager = EnvManager.GetManager(envSettings);

            // Run setup
            manager.Setup();

            // Start service host
            CreateAndRunHost();
        }

        private static void SubscribeToAppEvents()
        {
            AppDomain.CurrentDomain.ProcessExit += CurrentDomain_ProcessExit;
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        }

        private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            Exception exc = e.ExceptionObject is Exception ? e.ExceptionObject as Exception : new Exception($"Unknown exception object: {e.ExceptionObject.GetType()}");
            Logging.Error($"Unhandled exception in service: {exc.Message}\n{exc.StackTrace}");
        }

        private static void CurrentDomain_ProcessExit(object sender, EventArgs e)
        {
            Logging.Info($"End of process");
        }

        private static void RegisterComponents()
        {
            // Logger
            ClassRegistry.RegisterSingleton<ILogger>(typeof(WindowsLogger));

            // Set the logging level
            Logging.Level = LoggingLevel.Error;

            // Registry
            ClassRegistry.RegisterSingleton<IRegistry>(typeof(WindowsRegistry));

            // Data Source
            ClassRegistry.RegisterSingleton<IDataSource>(typeof(SQLSource));

            // File system
            ClassRegistry.RegisterSingleton<IFileSystem>(typeof(WindowsFileSystem));

            // Type Resolver
            ClassRegistry.RegisterSingleton<ITypeResolver>(typeof(DefaultTypeResolver));
        }

        private static void CreateAndRunHost()
        {
            IHostBuilder hostBldr = Host.CreateDefaultBuilder();

            hostBldr.ConfigureServices((context, services) => {
                services.AddHostedService<esengineService>();
            });

#if DEBUG
            hostBldr.UseConsoleLifetime();
#else
            hostBldr.UseDefaultServiceProvider((options) => { });
#endif

            IHost host = hostBldr.Build();

            host.Run();
        }
    }
}
