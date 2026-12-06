using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.Interfaces.Logging;
using Fe.Core.Interfaces.Registry;
using Fe.Linux;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// The environment a routine handler expects. Handlers reach for Logging, and the registry and
    /// file system resolve through the same class factory, so a test that does not wire the Linux
    /// implementations fails before it reaches the logic it is testing — which reads like a broken
    /// test rather than a missing dependency.
    /// </summary>
    internal class RoutineTestContext : IDisposable
    {
        public RoutineTestContext()
        {
            ClassRegistry.RegisterSingleton<ILogger>(typeof(LinuxLogger));
            ClassRegistry.RegisterSingleton<IRegistry>(typeof(LinuxRegistry));
            ClassRegistry.RegisterSingleton<IFileSystem>(typeof(LinuxFileSystem));
        }

        public void Dispose()
        {
        }
    }
}
