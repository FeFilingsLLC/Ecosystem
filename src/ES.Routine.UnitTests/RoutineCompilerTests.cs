using System.Collections.Generic;
using System.Linq;
using ES.Routine.Interfaces;
using ES.Routine.Manager;
using Fe.Proto.Config;
using Xunit;
using EPR = ES.Proto.Routine;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// The spec compiler: what an agent writes, and the four mistakes that shipped this month as errors and
    /// warnings an author has to fix before the draft exists.
    ///
    /// The rules under test are the ones in plans/START_HERE_routine_authoring_plan.md. They are pinned here
    /// rather than left to the skill's prose for the same reason RoutineValidation exists: a rule a machine
    /// cannot check is a rule that gets broken.
    /// </summary>
    [Collection("routine")]
    public class RoutineCompilerTests
    {
        static IList<IRoutineTaskHandler> Handlers() => new List<IRoutineTaskHandler>()
        {
            new AgentRunStub(),
            new GuardStub(),
            new HistoryStub(),
            new BoardStub(),
            new EchoStub()
        };

        static RoutineValidation.Values Values() => new RoutineValidation.Values()
        {
            Rosters = new Dictionary<string, IList<string>>()
            {
                { "agents", new List<string>() { "frontDesk", "software-3", "software-4" } }
            },
            Sets = new Dictionary<string, IList<string>>()
        };

        static RoutineCompiler.Result Compile(string json) =>
            RoutineCompiler.Compile(json, Handlers(), Values(), "frontDesk");

        const string AGENT_SPEC = @"{
            ""id"": ""a-test-routine"",
            ""name"": ""A test routine"",
            ""trigger"": { ""cron"": ""30 4 * * *"" },
            ""steps"": [
                { ""agent"": ""software-3"", ""prompt"": ""Do the thing."", ""produces"": ""Work"" },
                { ""guard"": ""Work"", ""onFail"": ""stop"", ""notifyOn"": ""Owner"" }
            ]
        }";

        #region Shape

        [Fact]
        public void ACompiledSpecBecomesTheStoredShape()
        {
            RoutineCompiler.Result result = Compile(AGENT_SPEC);

            Assert.True(result.CanSave, string.Join(" | ", result.Errors));

            EPR.Routine routine = result.Routine;

            Assert.Equal("a-test-routine", routine.Routineid);
            Assert.Equal("30 4 * * *", routine.Schedule.Cron);
            Assert.Equal("schedule", routine.Triggermode);

            // The owner's decision, enforced here rather than trusted: the compiler cannot produce a live routine.
            Assert.True(routine.Draft);
            Assert.False(routine.Enabled);

            Assert.Equal(2, routine.Tasks.Count);
            Assert.Equal("Agent Run", routine.Tasks[0].Command);
            Assert.Equal("Do the thing.", Value(routine.Tasks[0], "Prompt"));
            Assert.Equal("software-3", Value(routine.Tasks[0], "AgentId"));
            Assert.Equal("Work", Value(routine.Tasks[0], "OutputKey"));
            Assert.Equal("Guard Check", routine.Tasks[1].Command);
            Assert.Equal("Owner", Value(routine.Tasks[1], "GuardNotify"));
        }

        [Fact]
        public void EveryStepGetsItsOwnTaskId()
        {
            RoutineCompiler.Result result = Compile(AGENT_SPEC);

            Assert.All(result.Routine.Tasks, task => Assert.False(string.IsNullOrWhiteSpace(task.Taskid)));
            Assert.Equal(2, result.Routine.Tasks.Select(t => t.Taskid).Distinct().Count());
        }

        [Fact]
        public void AnUnknownCommandPointsAtTheCatalogue()
        {
            RoutineCompiler.Result result = Compile(@"{ ""id"": ""x-test"", ""name"": ""x"",
                ""trigger"": ""30 4 * * *"", ""steps"": [ { ""command"": ""Nope Do"" } ] }");

            Assert.False(result.CanSave);
            Assert.Contains(result.Errors, e => e.Contains("no task handler called [Nope]"));
            Assert.Contains(result.Errors, e => e.Contains("GET /catalogue"));
        }

        [Fact]
        public void ARequiredParameterTheSpectLeftOutIsNamed()
        {
            RoutineCompiler.Result result = Compile(@"{ ""id"": ""x-test"", ""name"": ""x"",
                ""trigger"": ""30 4 * * *"", ""steps"": [ { ""command"": ""Echo Say"" } ] }");

            Assert.False(result.CanSave);
            Assert.Contains(result.Errors, e => e.Contains("needs Text"));
        }

        #endregion

        [Fact]
        public void ProducesOnAFixedOutputIsRefusedRatherThanSilentlyIgnored()
        {
            // Learned from a real run: Git declares HistoryOutput ONLY as an output, so the handler writes that
            // name and ignores the value. The first version of this compiler wrote produces:"Head" into it, the
            // spec compiled, the routine saved, enabled and FAILED at run time with {Head} nowhere on the tape.
            RoutineCompiler.Result result = Compile(@"{ ""id"": ""x-test"", ""name"": ""x"",
                ""trigger"": ""30 4 * * *"",
                ""steps"": [ { ""command"": ""History Read"", ""params"": { ""Repo"": ""SB"" }, ""produces"": ""Head"" } ] }");

            Assert.False(result.CanSave);
            Assert.Contains(result.Errors, e => e.Contains("always writes under [HistoryOutput]") && e.Contains("cannot be renamed"));

            // And the honest shape compiles: no produces, and the next step reads the fixed name.
            RoutineCompiler.Result fixedName = Compile(@"{ ""id"": ""x-test"", ""name"": ""x"",
                ""trigger"": ""30 4 * * *"",
                ""steps"": [
                    { ""command"": ""History Read"", ""params"": { ""Repo"": ""SB"" } },
                    { ""agent"": ""software-3"", ""prompt"": ""Read {HistoryOutput} and summarise."" }
                ] }");

            Assert.True(fixedName.CanSave, string.Join(" | ", fixedName.Errors));
            Assert.Empty(fixedName.Warnings.Select(w => w).Where(w => w.Contains("{HistoryOutput}")));
        }

        [Fact]
        public void ProducesCannotChooseAmongFixedOutputsEither()
        {
            // Guard writes Result, Found and Verdict, all fixed. "produces" cannot pick one — the run writes all
            // three — so both the bare form and one naming a parameter are refused, and say what to do instead.
            string bare = @"{ ""id"": ""x-test"", ""name"": ""x"",
                ""trigger"": ""30 4 * * *"",
                ""steps"": [ { ""command"": ""Guard Check"", ""params"": { ""GuardKey"": ""X"", ""GuardTest"": ""nonempty"" },
                               ""produces"": ""VerdictText"" } ] }";

            RoutineCompiler.Result refused = Compile(bare);

            Assert.False(refused.CanSave);
            Assert.Contains(refused.Errors, e => e.Contains("[Result]") && e.Contains("[Verdict]"));

            string into = @"{ ""id"": ""x-test"", ""name"": ""x"",
                ""trigger"": ""30 4 * * *"",
                ""steps"": [ { ""command"": ""Guard Check"", ""params"": { ""GuardKey"": ""X"", ""GuardTest"": ""nonempty"" },
                               ""produces"": ""VerdictText"", ""into"": ""Verdict"" } ] }";

            RoutineCompiler.Result stillRefused = Compile(into);

            Assert.False(stillRefused.CanSave);
            Assert.Contains(stillRefused.Errors, e => e.Contains("cannot be renamed"));
        }

        #region L3 — the timing sentence

        [Fact]
        public void TheDescriptionGetsATimingSentenceFromTheCron()
        {
            RoutineCompiler.Result result = Compile(AGENT_SPEC);

            Assert.Equal("Runs at 04:30 local every day.", result.Timing);
            Assert.Equal("Runs at 04:30 local every day.", result.Routine.Description);
        }

        [Fact]
        public void ADescriptionIsKeptAndTheTimingIsAppended()
        {
            RoutineCompiler.Result result = Compile(@"{ ""id"": ""x-test"", ""name"": ""x"",
                ""description"": ""Keeps the improvement loop honest"",
                ""trigger"": { ""cron"": ""0 6 * * 1"" },
                ""steps"": [ { ""agent"": ""software-3"", ""prompt"": ""Go."" } ] }");

            Assert.True(result.CanSave, string.Join(" | ", result.Errors));
            Assert.Equal("Keeps the improvement loop honest. Runs at 06:00 local every Monday.",
                         result.Routine.Description);
        }

        [Fact]
        public void ADescriptionThatStatesItsOwnTimingIsRefused()
        {
            // The failure that hid for five weeks: prose said 06:30, the cron said 04:30, and everyone read
            // the prose. The compiler refuses the argument instead of resolving it.
            RoutineCompiler.Result result = Compile(@"{ ""id"": ""x-test"", ""name"": ""x"",
                ""description"": ""Improvement loop that runs at 06:30 each day."",
                ""trigger"": { ""cron"": ""30 4 * * *"" },
                ""steps"": [ { ""agent"": ""software-3"", ""prompt"": ""Go."" } ] }");

            Assert.False(result.CanSave);
            Assert.Contains(result.Errors, e => e.Contains("must not say when the routine runs"));
        }

        [Fact]
        public void ATriggeredRoutineSaysSoInsteadOfInventingAClock()
        {
            RoutineCompiler.Result result = Compile(@"{ ""id"": ""x-test"", ""name"": ""x"",
                ""trigger"": ""on-demand"",
                ""steps"": [ { ""agent"": ""software-3"", ""prompt"": ""Go."" } ] }");

            Assert.True(result.CanSave, string.Join(" | ", result.Errors));
            Assert.StartsWith("Runs only when something triggers it", result.Routine.Description);

            // No schedule object at all, rather than one carrying an empty cron the scheduler might read.
            Assert.True(result.Routine.Schedule == null || string.IsNullOrEmpty(result.Routine.Schedule.Cron));
        }

        #endregion

        #region Cron

        [Theory]
        [InlineData("30 4 * *")]
        [InlineData("75 4 * * *")]
        [InlineData("30 25 * * *")]
        [InlineData("30 4 * * * *")]
        public void ACronTheSchedulerCannotParseIsRefused(string cron)
        {
            RoutineCompiler.Result result = Compile($@"{{ ""id"": ""x-test"", ""name"": ""x"",
                ""trigger"": {{ ""cron"": ""{cron}"" }},
                ""steps"": [ {{ ""agent"": ""software-3"", ""prompt"": ""Go."" }} ] }}");

            Assert.False(result.CanSave);
            Assert.Contains(result.Errors, e => e.Contains("cron"));
        }

        [Fact]
        public void AScheduledSpecWithNoCronIsRefused()
        {
            RoutineCompiler.Result result = Compile(@"{ ""id"": ""x-test"", ""name"": ""x"",
                ""steps"": [ { ""agent"": ""software-3"", ""prompt"": ""Go."" } ] }");

            Assert.False(result.CanSave);
            Assert.Contains(result.Errors, e => e.Contains("needs a cron"));
        }

        #endregion

        #region L1 — placeholders

        [Fact]
        public void APlaceholderProducedByALaterStepIsRefused()
        {
            RoutineCompiler.Result result = Compile(@"{ ""id"": ""x-test"", ""name"": ""x"",
                ""trigger"": ""30 4 * * *"",
                ""steps"": [
                    { ""agent"": ""software-3"", ""prompt"": ""Read {Work} and improve."" },
                    { ""agent"": ""software-3"", ""prompt"": ""Do the work."", ""produces"": ""Work"" }
                ] }");

            Assert.False(result.CanSave);
            Assert.Contains(result.Errors, e => e.Contains("{Work}") && e.Contains("step 2 is the one"));
        }

        [Fact]
        public void APlaceholderNoStepProducesIsOnlyAWarning()
        {
            // It may be supplied by the trigger's payload, which cannot be known from the spec. Refusing this
            // would refuse every routine that is called with a value.
            RoutineCompiler.Result result = Compile(@"{ ""id"": ""x-test"", ""name"": ""x"",
                ""trigger"": ""30 4 * * *"",
                ""steps"": [ { ""agent"": ""software-3"", ""prompt"": ""Summarise {RequestedTopic}."" } ] }");

            Assert.True(result.CanSave, string.Join(" | ", result.Errors));
            Assert.Contains(result.Warnings, w => w.Contains("{RequestedTopic}"));
        }

        #endregion

        #region L2 — a prompt that names someone else

        [Fact]
        public void APromptNamingAnotherAgentThanTheStepRunsAsIsRefused()
        {
            // The real defect: the software-3 step's prompt still said "assign it to software-1".
            RoutineCompiler.Result result = Compile(@"{ ""id"": ""x-test"", ""name"": ""x"",
                ""trigger"": ""30 4 * * *"",
                ""steps"": [ { ""agent"": ""software-3"", ""prompt"": ""Hand the card to software-1."" } ] }");

            Assert.False(result.CanSave);
            Assert.Contains(result.Errors, e => e.Contains("names [software-1]") && e.Contains("[software-3]"));
        }

        [Fact]
        public void APromptNamingItsOwnAgentIsFine()
        {
            RoutineCompiler.Result result = Compile(@"{ ""id"": ""x-test"", ""name"": ""x"",
                ""trigger"": ""30 4 * * *"",
                ""steps"": [ { ""agent"": ""software-3"", ""prompt"": ""You are software-3. Go."" } ] }");

            Assert.True(result.CanSave, string.Join(" | ", result.Errors));
        }

        #endregion

        #region L4 — the board before it was fetched

        [Fact]
        public void ReadingTheBoardBeforeFetchingItIsAWarning()
        {
            RoutineCompiler.Result result = Compile(@"{ ""id"": ""x-test"", ""name"": ""x"",
                ""trigger"": ""30 4 * * *"",
                ""steps"": [
                    { ""agent"": ""software-3"", ""prompt"": ""Pick a card from the board."" },
                    { ""command"": ""Http Get"", ""params"": { ""HttpTarget"": ""board"" }, ""produces"": ""Board"" }
                ] }");

            Assert.True(result.CanSave, string.Join(" | ", result.Errors));
            Assert.Contains(result.Warnings, w => w.Contains("fetches it"));
        }

        #endregion

        static string Value(EPR.RoutineTask task, string key) =>
            task.Parameters.Pairs.FirstOrDefault(p => p.Key == key)?.Value;

        #region Stubs

        // The ids and methods below are the REAL ones (Agent Run, Guard Check, Http Get, Echo Say): the
        // shorthand the compiler writes is "<handler id> <method>", and a test that invented friendlier names
        // would pass while the stored routine named a command nothing answers to.

        // internal, not private: RoutineGroupTests compiles the same spec shape and needs the same handler.
        internal class AgentRunStub : IRoutineTaskHandler
        {
            public string TaskCommandId => "Agent";

            public IList<string> AvailableCliArgs => new List<string>() { "Run" };

            public bool ExecuteTask(string taskCommandString, Configuration config) => true;

            public IDictionary<string, IList<TaskParameter>> ParametersForCliArg =>
                new Dictionary<string, IList<TaskParameter>>()
                {
                    {
                        "Run", new List<TaskParameter>()
                        {
                            TaskParameter.In("AgentId", "Which agent.", "frontDesk", TaskParameterKind.Reference, "agents"),
                            TaskParameter.In("Prompt", "What to ask."),
                            TaskParameter.Optional("Tags", "Optional label."),
                            TaskParameter.Optional("OutputKey", "Where the answer lands."),
                            TaskParameter.Out("OutputKey", "The agent's answer.")
                        }
                    }
                };
        }

        class GuardStub : IRoutineTaskHandler
        {
            public string TaskCommandId => "Guard";

            public IList<string> AvailableCliArgs => new List<string>() { "Check" };

            public bool ExecuteTask(string taskCommandString, Configuration config) => true;

            public IDictionary<string, IList<TaskParameter>> ParametersForCliArg =>
                new Dictionary<string, IList<TaskParameter>>()
                {
                    {
                        "Check", new List<TaskParameter>()
                        {
                            TaskParameter.In("GuardKey", "What to check."),
                            TaskParameter.Optional("GuardTest", "Which test."),
                            TaskParameter.Optional("GuardOnFail", "What to do."),
                            TaskParameter.Optional("GuardNotify", "Who to tell."),
                            TaskParameter.Optional("GuardMessage", "What to say."),
                            TaskParameter.Out("Result", "PASS or FAIL."),
                            TaskParameter.Out("Found", "What the value actually was."),
                            TaskParameter.Out("Verdict", "The sentence, when the check failed.")
                        }
                    }
                };
        }

        class BoardStub : IRoutineTaskHandler
        {
            public string TaskCommandId => "Http";

            public IList<string> AvailableCliArgs => new List<string>() { "Get" };

            public bool ExecuteTask(string taskCommandString, Configuration config) => true;

            public IDictionary<string, IList<TaskParameter>> ParametersForCliArg =>
                new Dictionary<string, IList<TaskParameter>>()
                {
                    {
                        "Get", new List<TaskParameter>()
                        {
                            TaskParameter.Optional("HttpTarget", "Where to fetch."),
                            TaskParameter.Optional("HttpPath", "Path.", "/"),
                            TaskParameter.Optional("HttpBody", "Body."),
                            TaskParameter.Optional("HttpContentType", "Type."),
                            TaskParameter.Optional("HttpAuthHeader", "Auth."),
                            TaskParameter.Optional("OutputKey", "Where the answer lands."),
                            TaskParameter.Out("OutputKey")
                        }
                    }
                };
        }

        class HistoryStub : IRoutineTaskHandler
        {
            public string TaskCommandId => "History";

            public IList<string> AvailableCliArgs => new List<string>() { "Read" };

            public IDictionary<string, IList<TaskParameter>> ParametersForCliArg =>
                new Dictionary<string, IList<TaskParameter>>()
                {
                    {
                        "Read", new List<TaskParameter>()
                        {
                            TaskParameter.In("Repo", "Which repository."),
                            TaskParameter.Optional("HistoryCount", "How many.", "10"),
                            TaskParameter.Out("HistoryOutput", "The commits.")
                        }
                    }
                };

            public bool ExecuteTask(string taskCommandString, Configuration config) => true;
        }

        class EchoStub : IRoutineTaskHandler
        {
            public string TaskCommandId => "Echo";

            public IList<string> AvailableCliArgs => new List<string>() { "Say" };

            public bool ExecuteTask(string taskCommandString, Configuration config) => true;

            public IDictionary<string, IList<TaskParameter>> ParametersForCliArg =>
                new Dictionary<string, IList<TaskParameter>>()
                {
                    {
                        "Say", new List<TaskParameter>()
                        {
                            TaskParameter.In("Text", "What to say."),
                            TaskParameter.Optional("OutputKey", "Where it lands."),
                            TaskParameter.Out("Text", "What was said."),
                            TaskParameter.Out("OutputKey")
                        }
                    }
                };
        }

        #endregion
    }
}
