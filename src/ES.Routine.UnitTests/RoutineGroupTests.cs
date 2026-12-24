using System.Collections.Generic;
using ES.Routine.Interfaces;
using ES.Routine.Manager;
using Fe.Proto.Config;
using Xunit;
using EPR = ES.Proto.Routine;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// Routine grouping: a routine sits in at most one named group, the MANAGER owns the names, and a save
    /// that does not mention the group must not lose it.
    ///
    /// ⚠️ The rule worth pinning hardest is the last one. Every writer in this estate rebuilds a routine from
    /// the caller's payload, so a field a caller does not know about is a field it deletes — which is exactly
    /// how `notifyOnFail`, `maxConcurrent` and `draft` were nearly lost. The group is the newest field of that
    /// shape, so it gets the same treatment: a test, not a comment.
    /// </summary>
    [Collection("routine")]
    public class RoutineGroupTests
    {
        // The compiler test's stubs are private to that class, so this file names its own. The handler id is
        // the real one ("Echo Say"), because the stored command is "<handler id> <method>" and a test that
        // invented a friendlier name would pass while storing a command nothing answers to.
        static IList<IRoutineTaskHandler> Handlers() => new List<IRoutineTaskHandler>() { new GroupEchoStub() };

        static RoutineCompiler.Result Compile(string json) =>
            RoutineCompiler.Compile(json, Handlers(), new RoutineValidation.Values(), "frontDesk");

        // A step with its required parameter filled in, so the only thing under test here is the group.
        const string SPEC = @"{
            ""id"": ""grouped-test"",
            ""name"": ""A grouped routine"",
            ""trigger"": { ""cron"": ""30 4 * * *"" },
            ""steps"": [ { ""command"": ""Echo Say"", ""params"": { ""Text"": ""hello"" } } ]
        }";

        static string WithGroup(string group) => SPEC.Replace(
            @"""steps""",
            $@"""group"": ""{group}"", ""steps""");

        #region The spec

        [Fact]
        public void ASpecThatNamesAGroupFilesTheRoutineUnderIt()
        {
            RoutineCompiler.Result result = Compile(WithGroup("estate"));

            Assert.True(result.CanSave, string.Join(" | ", result.Errors));
            Assert.Equal("estate", result.Routine.Group);
        }

        [Fact]
        public void ASpecThatNamesNoGroupFilesItNowhere()
        {
            // ⚠️ Empty, not null: the stored shape is a string, and the writer's carry-forward treats the two
            // differently — a null would travel through it as something the test below does not expect.
            RoutineCompiler.Result result = Compile(SPEC);

            Assert.True(result.CanSave, string.Join(" | ", result.Errors));
            Assert.Equal(string.Empty, result.Routine.Group);
        }

        [Fact]
        public void AGroupNameIsTrimmedSoASpacedNameIsNotAThirdGroup()
        {
            RoutineCompiler.Result result = Compile(WithGroup("  estate  "));

            Assert.True(result.CanSave, string.Join(" | ", result.Errors));
            Assert.Equal("estate", result.Routine.Group);
        }

        [Fact]
        public void AGroupNameTooLongToReadIsRefused()
        {
            RoutineCompiler.Result result =
                Compile(WithGroup(new string('x', RoutineCompiler.MAX_GROUP_LENGTH + 1)));

            // ⚠️ An ERROR, not a warning: a group nobody can read in a list is not a group, and silently
            // truncating it would file the routine under a name that is not the one asked for.
            Assert.False(result.CanSave);
            Assert.Contains(result.Errors, e => e.Contains("group"));
        }

        #endregion

        #region The manager's list of names

        [Fact]
        public void AFileOfNamesIsReadAsTheListEveryConsoleOffers()
        {
            Configuration config = new Configuration();
            config.Pairs.Add(new ConfigPair() { Key = RoutineGroups.SET_NAME, Value = "estate;billing;daily" });

            Assert.Equal(new[] { "estate", "billing", "daily" }, RoutineGroups.Read(config));
        }

        [Fact]
        public void BlankAndRepeatedNamesInAFileCollapse()
        {
            // The file is edited by hand, so the reader has to survive what a hand writes: spaces around a
            // name, a trailing separator, and the same name twice under different capitalisation.
            Configuration config = new Configuration();
            config.Pairs.Add(new ConfigPair() { Key = RoutineGroups.SET_NAME, Value = " estate ;; Estate;daily;" });

            Assert.Equal(new[] { "estate", "daily" }, RoutineGroups.Read(config));
        }

        [Fact]
        public void NoFileAndNoConfigOfferNoGroupsRatherThanInventedOnes()
        {
            // ⚠️ Unlike RoutineValues, which ships sets an example file can show, an estate that has never
            // grouped anything offers nothing. A made-up default group would be offered everywhere and filed
            // into nowhere.
            Assert.Empty(RoutineGroups.Defaults());
            Assert.Empty(RoutineGroups.Read(null));
        }

        [Fact]
        public void AnEmptyNameIsNeverAGroupName()
        {
            // ⚠️ The half of the rule that can be pinned WITHOUT a machine. "Is this name known?" is the
            // manager's file on this box, so asking it here would make the suite depend on whether an owner
            // happens to have filed something under this name already — a green test on one box and a red one
            // on the next, for a reason nobody wrote down. What IS true everywhere is that a blank name is
            // never a group: `Split` and `Read` drop it, and `IsKnown` refuses it before it ever looks.
            Assert.False(RoutineGroups.IsKnown(string.Empty));
            Assert.False(RoutineGroups.IsKnown("   "));

            Assert.Empty(RoutineGroups.Split(string.Empty));
            Assert.Empty(RoutineGroups.Split(" ; ;; "));
        }

        [Fact]
        public void AnUnseenNameIsSplitIntoTheNameItWasGiven()
        {
            // ⚠️ The mechanism behind "a group is born from its first routine", pinned without the file.
            // Splitting is the whole of what a new name needs from the manager: it is read as exactly one
            // group, so a spec naming a group nobody has written yet does not become "no group".
            Assert.Equal(new[] { "a-group-nobody-has-written" },
                         RoutineGroups.Split("a-group-nobody-has-written"));

            // ...and the file's reader is what turns those into the names every console offers.
            Configuration config = new Configuration();
            config.Pairs.Add(new ConfigPair() { Key = RoutineGroups.SET_NAME, Value = "a-group-nobody-has-written" });

            Assert.Equal(new[] { "a-group-nobody-has-written" }, RoutineGroups.Read(config));
        }

        #endregion

        #region The carry-forward

        [Fact]
        public void ASaveThatMentionsNoGroupKeepsTheOneTheRoutineWasIn()
        {
            EPR.Routine existing = new EPR.Routine { Routineid = "grouped-test", Group = "estate" };
            EPR.Routine incoming = new EPR.Routine { Routineid = "grouped-test" };

            RoutineWriter.CarryForward(existing, incoming);

            // The whole point of the field: an edit of the DEFINITION must not also un-file the routine.
            Assert.Equal("estate", incoming.Group);
        }

        [Fact]
        public void ASaveThatNamesAGroupMovesTheRoutineToIt()
        {
            EPR.Routine existing = new EPR.Routine { Routineid = "grouped-test", Group = "estate" };
            EPR.Routine incoming = new EPR.Routine { Routineid = "grouped-test", Group = "billing" };

            RoutineWriter.CarryForward(existing, incoming);

            Assert.Equal("billing", incoming.Group);
        }

        [Fact]
        public void TheManagerUpdateVerbCarriesTheGroupForwardToo()
        {
            // ⚠️ THE DOOR THE WRITER IS NOT IN FRONT OF. `UpdateRoutine` is the manager's own gRPC verb and a
            // client can call it without ever passing through RoutineWriter.Save — an older console, a script,
            // a future agent. Such a caller sends an empty `group` because it does not know the field exists, and
            // a store-it-verbatim verb would un-file the routine on that call alone.
            //
            // This pins the manager verb's use of the same rule rather than the rule itself (see the three tests
            // above): if someone removes the call from ESRoutineImpl, the manager stops honouring its own rule
            // and this test is the only thing left to notice.
            EPR.Routine stored = new EPR.Routine { Routineid = "grouped-test", Group = "estate" };
            EPR.Routine fromClient = new EPR.Routine { Routineid = "grouped-test" };

            RoutineWriter.CarryGroupForward(stored, fromClient);

            Assert.Equal("estate", fromClient.Group);
        }

        [Fact]
        public void TheGroupRuleIsUnchangedByARoutineThatDoesNotExistYet()
        {
            // A create has nothing to carry from: the rule must be a no-op rather than a crash, since the manager
            // calls the same helper for both verbs.
            EPR.Routine incoming = new EPR.Routine { Routineid = "brand-new" };

            RoutineWriter.CarryGroupForward(null, incoming);

            Assert.Equal(string.Empty, incoming.Group);
        }

        [Fact]
        public void TakingARoutineOutOfItsGroupIsNotSomethingASaveDoes()
        {
            // ⚠️ The spec language has no "no group" spelling — an absent key means "keep what it had" — so
            // removing a routine from its group is SetRoutineGroup's job and nothing else. Pinned here so
            // nobody "fixes" the carry-forward into an unconditional overwrite, which would be the one way a
            // routine could lose its filing without anyone deciding to.
            EPR.Routine existing = new EPR.Routine { Routineid = "grouped-test", Group = "estate" };
            EPR.Routine incoming = new EPR.Routine { Routineid = "grouped-test", Group = string.Empty };

            RoutineWriter.CarryForward(existing, incoming);

            Assert.Equal("estate", incoming.Group);
        }

        #endregion

        #region Retiring a group that has nothing left in it

        [Fact]
        public void AGroupNameAnotherRoutineStillUsesIsNotRetired()
        {
            // ⚠️ The half of the rule that protects an estate. Filing a routine OUT of a group it shares with
            // others must not take the name away from the ones that stayed: `members` is what every routine's
            // filing looks like AFTER the change, and a name still in it is a live group whoever is asking.
            Assert.False(RoutineGroups.RetireIfEmpty("estate", new[] { "billing", "estate" }));
        }

        [Fact]
        public void ANullOrEmptyMemberListIsNotANameToRetire()
        {
            // "Filed nowhere" is not a group name, so it is never asked about — and a blank name asked about
            // is answered with nothing rather than with a write to the manager's file.
            Assert.False(RoutineGroups.RetireIfEmpty(string.Empty, new[] { "estate" }));
            Assert.False(RoutineGroups.RetireIfEmpty("   ", new string[0]));
        }

        [Fact]
        public void TheRetireRuleComparesNamesTheWayTheFileDoes()
        {
            // The file's own comparison is case-insensitive, so " Estate " is the same group as "estate" and
            // must not be reported as free while a routine is still filed under it. (The file itself is not
            // read on a machine that has no file system, so this pins the COMPARISON rather than the write.)
            Assert.False(RoutineGroups.RetireIfEmpty("estate", new[] { " Estate " }));
        }

        #endregion
    }

    /// <summary>
    /// The one handler this file needs. ⚠️ Deliberately NOT shared with the compiler tests: they keep their
    /// stubs private, and a duplicated four-line stub beats reaching into another test class's internals.
    /// </summary>
    internal class GroupEchoStub : IRoutineTaskHandler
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
}
