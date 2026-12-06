using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.Interfaces.Logging;
using Fe.Core.Interfaces.Registry;
using Fe.Core.Interfaces.Types;
using Fe.Core;
using Fe.Data.Interfaces;
using ES.Engine.Data;
using Fe.Attributes;
using Fe.Environment;
using ES.Linux.TestSuite.Tests.Manager;
using System.Reflection;
using Fe.TypeResolution;
using Fe.Linux;

namespace ES.Linux.TestSuite
{
    internal class Program
    {
        #region Constants
        const string RPC_ADDRESS = "0.0.0.0";
        const string RPC_PORT = "50050";
        private const string DB_NAME = "sb_data.db";

        #endregion

        #region Entry
        static void Main(string[] args)
        {
            RegisterComponents();

            AddLocalDatabaseEntries();

            // Get filesystem
            IFileSystem fileSystem = ClassRegistry.GetStaticInstance<IFileSystem>();

            // Environmental settings
            EnvSettings envSettings = EnvSettings.Create()
                .SetDeployDatabase()
                .SetESEngineServiceAddress(RPC_ADDRESS, RPC_PORT)
                .SetDatabasePath(Path.Combine("/rt/src/data/", DB_NAME));

            // Get the manager
            EnvManager manager = EnvManager.GetManager(envSettings);

            // Run setup
            manager.Setup();

            // Create the test manager
            ESTestManager testManager = new ESTestManager(typeof(Program).Assembly);

            // Log the test count
            Logging.Info($"Test count: {testManager.TestCount}");

            // Run tests
            testManager.RunTests();
        }
        #endregion

        #region Methods
        private static void AddLocalDatabaseEntries()
        {
            IDataSource dataSource = ClassRegistry.GetStaticInstance<IDataSource>();

        }

        private static void RegisterComponents()
        {
            // Linux Components
            ClassRegistration.RegisterLinuxComponents();

            // Set the logging level
#if DEBUG
            Logging.Level = LoggingLevel.Debug;
#else
            Logging.Level = LoggingLevel.Error;
#endif

            // Data Source
            ClassRegistry.RegisterSingleton<IDataSource>(typeof(SQLSource));

            // Type Resolver
            ClassRegistry.RegisterSingleton<ITypeResolver>(typeof(DefaultTypeResolver));
        }
        #endregion
    }
}