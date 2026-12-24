using System.Collections.Generic;
using System.Linq;
using ES.Routine.Interfaces;
using ES.Routine.Manager;
using Xunit;
using EPR = ES.Proto.Routine;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// Routine GROUPING — the answer to "I have a bunch of routines and some are related and some are not".
    ///
    /// ⚠️ Why these rules are pinned here rather than left to the console: the manager is the only writer of
    /// routines.dat and the only service every caller talks to, so the grouping lives there. A rule enforced
    /// in one console is a rule the next console does not have, and the same routine would then be filed two
    /// ways — worse than no grouping at all, because the list would be wrong in a way nobody can see.
    ///
    /// The rules that matter, and the mistake each one prevents:
    ///   a group is created by its first member and goes with its last — no empty group to explain;
    ///   a routine may be in SEVERAL groups — "backs up the estate" AND "watches the board" is both;
    ///   a save that names no groups KEEPS the ones the routine has — an edit must not unfile a routine;
    ///   a routine file written before grouping existed still reads as ungrouped, not as a failure.
    /// </summary>
    [Collection("routine")]
    public class RoutineGroupTests
    {
        #region Names

        [Fact]
        public void ANameIsTrimmedAndNothingElseAboutItIsChanged()
        {
            Assert.Equal("estate backup", RoutineGroups.Normalise("  estate backup  "));
            Assert.Equal(string.Empty, RoutineGroups.Normalise(null));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void ABlankNameIsNotAName(string? name)
        {
            // A group the manager silently created from a blank name is a heading with nothing under it.
            Assert.False(RoutineGroups.NameIsUsable(name));
        }

        [Fact]
        public void ANameLongerThanTheLimitIsRefused()
        {
            Assert.False(RoutineGroups.NameIsUsable(new string('x', RoutineGroups.MAX_NAME_LENGTH + 1)));
            Assert.True(RoutineGroups.NameIsUsable(new string('x', RoutineGroups.MAX_NAME_LENGTH)));
        }

        #endregion

        #region What a routine carries

        [Fact]
        public void ANeutralRoutineReadsAsUngroupedRatherThanAsAFailure()
        {
            // Every routine written before grouping existed loads exactly like this.
            Assert.Empty(RoutineGroups.NamesOf(new EPR.Routine { Routineid = "old" }));

            // A routine the manager has not got at all is not an error either — it is simply nothing to file.
            Assert.Empty(RoutineGroups.NamesOf((EPR.Routine)null));
        }

        [Fact]
        public void ARepeatedOrPaddedNameIsOneName()
        {
            EPR.Routine routine = new EPR.Routine { Routineid = "r" };
            routine.Groups.Add("estate");
            routine.Groups.Add(" estate ");
            routine.Groups.Add("  ");

            Assert.Equal(new List<string> { "estate" }, RoutineGroups.NamesOf(routine));
        }

        [Fact]
        public void ARoutineInSeveralGroupsKeepsThemAllInOrder()
        {
            EPR.Routine routine = new EPR.Routine { Routineid = "r" };
            routine.Groups.AddRange(new[] { "board watch", "estate backup" });

            Assert.Equal(new List<string> { "board watch", "estate backup" }, RoutineGroups.NamesOf(routine));
        }

        #endregion

        #region The store and the routine, in step

        [Fact]
        public void AReadPutsTheStoredGroupingOntoTheRoutine()
        {
            EPR.Routine routine = new EPR.Routine { Routineid = "r" };
            List<EPR.RoutineGroup> groups = new List<EPR.RoutineGroup>
            {
                Group("estate", "r", "other"),
                Group("board", "someone-else")
            };

            RoutineGroups.Sync(routine, groups);

            // "board" is not this routine's, so it must not appear — the store is the answer, not a union.
            Assert.Equal(new List<string> { "estate" }, RoutineGroups.NamesOf(routine));
        }

        [Fact]
        public void ASecondReadDoesNotAccumulate()
        {
            EPR.Routine routine = new EPR.Routine { Routineid = "r" };
            routine.Groups.Add("estate");

            List<EPR.RoutineGroup> groups = new List<EPR.RoutineGroup> { Group("estate", "r") };

            RoutineGroups.Sync(routine, groups);
            RoutineGroups.Sync(routine, groups);

            Assert.Equal(new List<string> { "estate" }, RoutineGroups.NamesOf(routine));
        }

        [Fact]
        public void ARoutineRemovedFromAGroupStopsCarryingIt()
        {
            EPR.Routine routine = new EPR.Routine { Routineid = "r" };
            routine.Groups.Add("estate");

            RoutineGroups.Sync(routine, new List<EPR.RoutineGroup> { Group("other", "r") });

            Assert.Equal(new List<string> { "other" }, RoutineGroups.NamesOf(routine));
        }

        #endregion

        #region A spec may name its groups

        [Fact]
        public void ASpecMayFileItsRoutineUnderAGroup()
        {
            RoutineCompiler.Result result = RoutineCompiler.Compile(Spec("\"groups\": [\"estate backup\"]"), Handlers(), Values(), "frontDesk");

            Assert.True(result.CanSave, string.Join(" | ", result.Errors));
            Assert.Equal(new List<string> { "estate backup" }, RoutineGroups.NamesOf(result.Routine));
        }

        [Fact]
        public void AGroupMayBeNamedAsOneString()
        {
            RoutineCompiler.Result result = RoutineCompiler.Compile(Spec("\"groups\": \"nightly\""),
                                                                Handlers(), Values(), "frontDesk");

            Assert.True(result.CanSave, string.Join(" | ", result.Errors));
            Assert.Equal(new List<string> { "nightly" }, RoutineGroups.NamesOf(result.Routine));
        }

        [Fact]
        public void ASpecWithNoGroupsIsUngroupedAndNotRefused()
        {
            RoutineCompiler.Result result = Compile(AGENT_SPEC);

            Assert.True(result.CanSave);
            Assert.Empty(RoutineGroups.NamesOf(result.Routine));
        }

        [Fact]
        public void ABlankGroupNameIsRefusedRatherThanDropped()
        {
            // ⚠️ A spec that named a group and stored nothing would look as though it worked: the routine
            // would turn up in the flat list with no way to tell the author the filing was lost.
            RoutineCompiler.Result result = Compile(Spec("\"groups\": [\"\"]"));

            Assert.False(result.CanSave);
            Assert.Contains(result.Errors, e => e.Contains("groups"));
        }

        [Fact]
        public void ANonStringGroupNameIsSkippedRatherThanGuessedAt()
        {
            // A number is not a name; inventing "12" as one would file the routine somewhere nobody asked for.
            RoutineCompiler.Result result = Compile(Spec("\"groups\": [12]"));

            Assert.True(result.CanSave, string.Join(" | ", result.Errors));
            Assert.Empty(RoutineGroups.NamesOf(result.Routine));
        }

        #endregion

        #region The write path: create, read, re-file, remove

        // ⚠️ These four exist because the bugs they cover all SHIPPED behind tests that only exercised the
        // pure helpers and the compiler. Nothing at the time drove a filing through the store and read it
        // back, so "file it, then read it" was never a question anybody asked.

        [Fact]
        public void AFileIsReadableAfterItIsFiled()
        {
            // The round trip the manager makes on every save: file the routine, then read it back through the
            // store. Filing that silently dropped the names — which is what clearing routine.Groups before
            // reading it did — fails here and nowhere else.
            Dictionary<string, EPR.RoutineGroup> store = Store();

            EPR.Routine routine = Routine("r1");
            routine.Groups.Add("estate backup");
            routine.Groups.Add("nightly");

            Assert.Equal(new List<string> { "estate backup", "nightly" },
                         RoutineGroups.File(routine, store));

            // The store holds both memberships...
            Assert.Equal(new List<string> { "r1" }, store["estate backup"].Routineids);
            Assert.Equal(new List<string> { "r1" }, store["nightly"].Routineids);

            // ...and a read restores exactly what was filed, which is the answer the store gives.
            EPR.Routine reloaded = Routine("r1");

            RoutineGroups.Sync(reloaded, store.Values);

            Assert.Equal(new List<string> { "estate backup", "nightly" }, RoutineGroups.NamesOf(reloaded));
        }

        [Fact]
        public void ARefiledRoutineIsNotInBothTheOldAndTheNewGroup()
        {
            // An update that names groups files it THERE, not there as well: the previous name's membership
            // has to go, or the next read puts the routine back in the group the caller moved it out of.
            Dictionary<string, EPR.RoutineGroup> store = Store();

            EPR.Routine routine = Routine("r1");
            routine.Groups.Add("old");

            RoutineGroups.File(routine, store);

            routine.Groups.Clear();
            routine.Groups.Add("new");

            RoutineGroups.File(routine, store);
            RoutineGroups.UnfileFromGroupsExcept(store, "r1", RoutineGroups.NamesOf(routine));

            Assert.DoesNotContain("old", store.Keys);

            EPR.Routine reloaded = Routine("r1");

            RoutineGroups.Sync(reloaded, store.Values);

            Assert.Equal(new List<string> { "new" }, RoutineGroups.NamesOf(reloaded));
        }

        [Fact]
        public void ARemoveFromEveryGroupLeavesNoGroupBehind()
        {
            // Removing the last member takes the group with it, so there is no empty group to explain.
            Dictionary<string, EPR.RoutineGroup> store = Store();

            EPR.Routine routine = Routine("r1");
            routine.Groups.Add("estate backup");
            routine.Groups.Add("nightly");

            RoutineGroups.File(routine, store);

            // The bodiless DELETE /routines/{id}/groups case: "take it out of all of them".
            RoutineGroups.UnfileFromGroupsExcept(store, "r1", new List<string>());

            Assert.Empty(store);

            EPR.Routine reloaded = Routine("r1");

            RoutineGroups.Sync(reloaded, store.Values);

            Assert.Empty(RoutineGroups.NamesOf(reloaded));
        }

        [Fact]
        public void AFilingIsNotLeftHalfDoneWhenTheStoreIsPutBack()
        {
            // A create or update that could not save must leave the manager as it was, not with a membership
            // that is on the routine but not in the store — which would reappear on the next read.
            Dictionary<string, EPR.RoutineGroup> store = Store();

            EPR.Routine filed = Routine("r1");
            filed.Groups.Add("estate backup");

            RoutineGroups.File(filed, store);

            Dictionary<string, EPR.RoutineGroup> before = RoutineGroups.Snapshot(store.Values);

            EPR.Routine later = Routine("r1");
            later.Groups.Add("nightly");

            RoutineGroups.File(later, store);
            RoutineGroups.Restore(store, before);

            // The nightly filing is gone and "nightly" does not exist; the original filing is untouched.
            Assert.Equal(new List<string> { "estate backup" }, store.Keys.ToList());
            Assert.Equal(new List<string> { "r1" }, store["estate backup"].Routineids);
        }

        #endregion

        #region Helpers

        static RoutineCompiler.Result Compile(string json) =>
            RoutineCompiler.Compile(json, Handlers(), Values(), "frontDesk");

        /// <summary>
        /// A routine spec with one extra property spliced in, so the test is about the GROUPS and not about
        /// remembering the rest of the spec.
        /// </summary>
        static string Spec(string extra) =>
            "{\n"
            + "    \"id\": \"a-test-routine\",\n"
            + "    \"name\": \"A test routine\",\n"
            + "    \"trigger\": { \"cron\": \"30 4 * * *\" },\n"
            + "    " + extra.Trim() + ",\n"
            + "    \"steps\": [ { \"agent\": \"software-3\", \"prompt\": \"Do the thing.\" } ]\n"
            + "}";

        /// <summary>A fresh, empty group store — the shape the manager keeps in <c>_groups</c>.</summary>
        static Dictionary<string, EPR.RoutineGroup> Store() =>
            new Dictionary<string, EPR.RoutineGroup>(System.StringComparer.OrdinalIgnoreCase);

        /// <summary>A routine with nothing on it but an id and a step, as a filed routine would arrive.</summary>
        static EPR.Routine Routine(string id) => new EPR.Routine { Routineid = id };

        static EPR.RoutineGroup Group(string name, params string[] members)
        {
            EPR.RoutineGroup group = new EPR.RoutineGroup { Groupname = name };
            group.Routineids.AddRange(members);

            return group;
        }

        static IList<IRoutineTaskHandler> Handlers() => new List<IRoutineTaskHandler>
        {
            new RoutineCompilerTests.AgentRunStub()
        };

        static RoutineValidation.Values Values() => new RoutineValidation.Values()
        {
            Rosters = new Dictionary<string, IList<string>>()
            {
                { "agents", new List<string>() { "software-3" } }
            },
            Sets = new Dictionary<string, IList<string>>()
        };

        const string AGENT_SPEC = @"{
            ""id"": ""a-test-routine"",
            ""name"": ""A test routine"",
            ""trigger"": { ""cron"": ""30 4 * * *"" },
            ""steps"": [ { ""agent"": ""software-3"", ""prompt"": ""Do the thing."" } ]
        }";

        #endregion
    }
}
