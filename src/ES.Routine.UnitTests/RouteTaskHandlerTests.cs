using ES.Routine.Interfaces;
using ES.Routine.TaskHandlers.RouteTask;
using Fe.Proto.Config;
using Xunit;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// Route decisions are written by models, and a model told to answer "REQUEST_CHANGES" will
    /// also answer "request changes", "Request Changes" or "request-changes". Those are one
    /// decision; a route map that only matches one spelling is a chain that stops on wording.
    ///
    /// The normalization deliberately stops at separators and case: different words or word
    /// order are different decisions, and an alias for those belongs in the route map where it
    /// can be read, not hidden in the handler.
    /// </summary>
    [Collection("routine")]
    public class RouteTaskHandlerTests
    {
        const string Command = "Route To";

        static Configuration Tape(params string[] keysAndValues)
        {
            Configuration config = new Configuration();

            for (int i = 0; i + 1 < keysAndValues.Length; i += 2)
                config.Pairs.Add(new ConfigPair() { Key = keysAndValues[i], Value = keysAndValues[i + 1] });

            return config;
        }

        [Theory]
        [InlineData("REQUEST_CHANGES")]
        [InlineData("request changes")]
        [InlineData("Request Changes")]
        [InlineData("request-changes")]
        [InlineData("request_changes")]
        [InlineData("  request changes  ")]
        [InlineData("'request changes'")]
        public void Spacing_case_and_separator_variants_match_the_same_route(string decision)
        {
            Configuration config = Tape(
                "Decision", decision,
                "RouteKey", "Decision",
                "RouteMap", "request changes=review-changes");

            Assert.True(new RouteTaskHandler().TryGetDispatches(Command, config, out IList<RoutineDispatchRequest> dispatches));
            Assert.Single(dispatches);
            Assert.Equal("review-changes", dispatches[0].Routine);
        }

        [Fact]
        public void A_hyphenated_route_map_key_matches_an_underscored_decision()
        {
            Configuration config = Tape(
                "Decision", "REQUEST_CHANGES",
                "RouteKey", "Decision",
                "RouteMap", "request-changes=review-changes");

            Assert.True(new RouteTaskHandler().TryGetDispatches(Command, config, out IList<RoutineDispatchRequest> dispatches));
            Assert.Equal("review-changes", Assert.Single(dispatches).Routine);
        }

        [Fact]
        public void Different_word_order_is_not_silently_treated_as_the_same_decision()
        {
            Configuration config = Tape(
                "Decision", "changes requested",
                "RouteKey", "Decision",
                "RouteMap", "REQUEST_CHANGES=review-changes");

            Assert.False(new RouteTaskHandler().TryGetDispatches(Command, config, out _));
        }
    }
}
