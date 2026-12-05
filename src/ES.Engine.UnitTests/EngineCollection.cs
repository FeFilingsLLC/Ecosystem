using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// One engine context for the whole suite.
    ///
    /// `IClassFixture` builds a context per test class, and EngineTestContext registers singletons in
    /// the class registry — so the second class to ask for one dies with "an item with the same key
    /// has already been added". A collection fixture is built once and shared, which is also the
    /// truthful shape: the engine's registry really is process-wide, so a test that mutated it would
    /// affect the others. Parallelisation is off for the same reason.
    /// </summary>
    [CollectionDefinition("engine", DisableParallelization = true)]
    public class EngineCollection : ICollectionFixture<EngineTestContext>
    {
    }
}
