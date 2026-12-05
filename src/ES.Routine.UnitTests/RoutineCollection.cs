using Xunit;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// One environment for the whole suite.
    ///
    /// The class registry is process-wide and `RoutineTestContext` registers singletons, so a
    /// context per test class means the second class dies with "an item with the same key has
    /// already been added". One fixture, built once, is both the working shape and the truthful one.
    /// </summary>
    [CollectionDefinition("routine", DisableParallelization = true)]
    public class RoutineCollection : ICollectionFixture<RoutineTestContext>
    {
    }
}
