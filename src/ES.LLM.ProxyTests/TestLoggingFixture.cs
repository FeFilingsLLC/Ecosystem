using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.Logging;
using Fe.Linux;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace ES.LLM.ProxyTests
{
    /// <summary>
    /// ClassRegistry rejects a second ILogger registration. xUnit may initialize different test classes
    /// concurrently, so logger setup belongs to one assembly fixture rather than each class's static constructor.
    /// </summary>
    public sealed class TestLoggingFixture
    {
        public TestLoggingFixture()
        {
            ClassRegistry.RegisterSingleton<ILogger>(typeof(LinuxLogger));
        }
    }

    [CollectionDefinition("Proxy tests", DisableParallelization = true)]
    public sealed class ProxyTestCollection : ICollectionFixture<TestLoggingFixture>
    {
    }
}
