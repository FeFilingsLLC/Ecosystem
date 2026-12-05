using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.Interfaces.Logging;
using Fe.Core.Interfaces.Registry;
using Fe.Data.Interfaces;
using ES.Engine.UnitTests.TestEnv;
using Fe.Linux;

namespace ES.Engine.UnitTests
{
    internal class EngineTestContext : IDisposable
    {
        public void Dispose()
        {
            
        }

        public EngineTestContext()
        {
            // Logger
            ClassRegistry.RegisterSingleton<ILogger>(typeof(LinuxLogger));

            // Registry
            ClassRegistry.RegisterSingleton<IRegistry>(typeof(LinuxRegistry));

            // File system
            ClassRegistry.RegisterSingleton<IFileSystem>(typeof(LinuxFileSystem));

            // Unit test data source
            ClassRegistry.RegisterSingleton<IDataSource>(typeof(XUnitDataSource));
        }
    }
}
