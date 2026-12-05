using ES.Routine.Interfaces;
using ES.Routine.Manager;
using ES.Routine.TaskHandlers.ChangeWatchTask;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// Change Watch: the routine learns to notice.
    ///
    /// ⚠️ Every one of these builds the tape the way the RUNNER does — the step's own parameters plus whatever
    /// earlier steps left — because a fixture that puts one pair per name cannot catch the reading bug the
    /// tape rule exists to prevent.
    /// </summary>
    [Collection("routine")]
    public class ChangeWatchTaskHandlerTests
    {
        static readonly string Folder = MakeFolder();

        static readonly ChangeWatchTaskHandler Handler = new TestChangeWatch(Folder);

        /// <summary>
        /// ⚠️ The store is the half of this handler that has to be right — it is what "last time" means — so the
        /// tests point it at a folder of their own. The production path (<c>/rt/appData</c>) exists only on the
        /// boxes that run the harness.
        /// </summary>
        class TestChangeWatch : ChangeWatchTaskHandler
        {
            readonly string _folder;

            public TestChangeWatch(string folder) => _folder = folder;

            protected override string StoreFolder() => _folder;
        }

        static string MakeFolder()
        {
            string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                                                    "change-watch-tests-" + Guid.NewGuid().ToString("N"));

            System.IO.Directory.CreateDirectory(folder);

            return folder;
        }

        // ---- the three answers --------------------------------------------------

        [Fact]
        public void The_first_time_a_value_is_watched_the_run_carries_on()
        {
            // ⚠️ FIRST is not UNCHANGED. Treating an unknown value as unchanged would skip the work on the
            // very run that has the most to do.
            Configuration tape = Tape("KbReindexHash", "abc", "ChangeKey", "KbReindexHash");

            Assert.True(Handler.ExecuteTask("Change Watch", tape));
            Assert.Equal("FIRST", Value(tape, "ChangeResult"));
            Assert.False(Handler.TryGetSkip("Change Watch", tape, out _));
        }

        [Fact]
        public void A_value_that_changed_is_CHANGED_and_the_run_carries_on()
        {
            string key = "changed-" + Guid.NewGuid().ToString("N");
            Configuration first = Tape(key, "one", "ChangeKey", key);

            Assert.True(Handler.ExecuteTask("Change Watch", first));

            Configuration second = Tape(key, "two", "ChangeKey", key);

            Assert.True(Handler.ExecuteTask("Change Watch", second));
            Assert.Equal("CHANGED", Value(second, "ChangeResult"));
            Assert.Equal("one", Value(second, "ChangeWas"));
            Assert.Equal("two", Value(second, "ChangeNow"));
            Assert.False(Handler.TryGetSkip("Change Watch", second, out _));
        }

        [Fact]
        public void A_value_that_did_not_change_is_UNCHANGED()
        {
            string key = "same-" + Guid.NewGuid().ToString("N");
            Configuration first = Tape(key, "steady", "ChangeKey", key);

            Assert.True(Handler.ExecuteTask("Change Watch", first));

            Configuration second = Tape(key, "steady", "ChangeKey", key);

            Assert.True(Handler.ExecuteTask("Change Watch", second));
            Assert.Equal("UNCHANGED", Value(second, "ChangeResult"));
        }

        // ---- what the routine decides to do about it ----------------------------

        [Fact]
        public void Skip_ends_the_run_after_an_unchanged_value()
        {
            string key = "skip-" + Guid.NewGuid().ToString("N");
            Configuration first = Tape(key, "steady", "ChangeKey", key, "ChangeOnNoChange", "Skip");

            Assert.True(Handler.ExecuteTask("Change Watch", first));

            Configuration second = Tape(key, "steady", "ChangeKey", key, "ChangeOnNoChange", "Skip");

            Assert.True(Handler.ExecuteTask("Change Watch", second));
            Assert.Equal("UNCHANGED", Value(second, "ChangeResult"));

            Assert.True(Handler.TryGetSkip("Change Watch", second, out string note));

            // The note is what a person reads in the run's history, so it has to say why.
            Assert.Contains(key, note);
            Assert.Contains("has not changed", note);
        }

        [Fact]
        public void Skip_is_the_default_when_the_routine_does_not_say()
        {
            string key = "default-" + Guid.NewGuid().ToString("N");

            Assert.True(Handler.ExecuteTask("Change Watch", Tape(key, "steady", "ChangeKey", key)));

            Configuration second = Tape(key, "steady", "ChangeKey", key);

            Assert.True(Handler.ExecuteTask("Change Watch", second));
            Assert.True(Handler.TryGetSkip("Change Watch", second, out _));
        }

        [Fact]
        public void Stop_fails_the_run_because_a_change_was_expected()
        {
            // ⚠️ Stop is the author ASSERTING a change was due — a deploy watcher with no new commit, a hash
            // that has not moved because the job that moves it is dead. That is a failure and it reads as one.
            string key = "stop-" + Guid.NewGuid().ToString("N");

            Assert.True(Handler.ExecuteTask("Change Watch", Tape(key, "steady", "ChangeKey", key)));

            Configuration second = Tape(key, "steady", "ChangeKey", key, "ChangeOnNoChange", "Stop");

            Assert.False(Handler.ExecuteTask("Change Watch", second));
            Assert.Contains("a change was expected", Value(second, "RunMessage"));
            Assert.Contains(key, Value(second, "RunMessage"));

            // And a failed step never asks to skip — the runner returns before it would ask.
            Assert.False(Handler.TryGetSkip("Change Watch", second, out _));
        }

        [Fact]
        public void Continue_carries_on_with_nothing_changed()
        {
            string key = "continue-" + Guid.NewGuid().ToString("N");

            Assert.True(Handler.ExecuteTask("Change Watch", Tape(key, "steady", "ChangeKey", key)));

            Configuration second = Tape(key, "steady", "ChangeKey", key, "ChangeOnNoChange", "Continue");

            Assert.True(Handler.ExecuteTask("Change Watch", second));
            Assert.Equal("UNCHANGED", Value(second, "ChangeResult"));
            Assert.False(Handler.TryGetSkip("Change Watch", second, out _));
        }

        // ---- defects are not answers -------------------------------------------

        [Fact]
        public void A_key_that_is_not_on_the_tape_is_a_defect_and_fails_the_run()
        {
            Configuration tape = Tape("SomethingElse", "1", "ChangeKey", "KbReindexHash");

            Assert.False(Handler.ExecuteTask("Change Watch", tape));

            Assert.Contains("KbReindexHash", Value(tape, "RunMessage"));
            Assert.Contains("SomethingElse", Value(tape, "RunMessage"));   // names what the run DOES hold
        }

        [Fact]
        public void A_key_that_is_missing_altogether_is_a_defect()
        {
            Configuration tape = Tape("SomethingElse", "1");

            Assert.False(Handler.ExecuteTask("Change Watch", tape));
            Assert.Contains("ChangeKey", Value(tape, "RunMessage"));
        }

        [Fact]
        public void An_empty_value_is_a_legitimate_thing_to_watch()
        {
            // An agent that answered "nothing found" wrote an empty value, and an empty value that STAYS empty
            // is exactly the "nothing changed" this handler exists to catch.
            Configuration tape = Tape("InboxMessageCount", "", "ChangeKey", "InboxMessageCount");

            Assert.True(Handler.ExecuteTask("Change Watch", tape));
            Assert.Equal("FIRST", Value(tape, "ChangeResult"));
        }

        [Fact]
        public void An_unknown_compare_mode_is_a_defect()
        {
            Configuration tape = Tape("K", "1", "ChangeKey", "K", "ChangeCompare", "vibes");

            Assert.False(Handler.ExecuteTask("Change Watch", tape));
            Assert.Contains("vibes", Value(tape, "RunMessage"));
        }

        [Fact]
        public void An_unknown_on_no_change_is_a_defect()
        {
            string key = "badpolicy-" + Guid.NewGuid().ToString("N");

            Assert.True(Handler.ExecuteTask("Change Watch", Tape(key, "steady", "ChangeKey", key)));

            Configuration second = Tape(key, "steady", "ChangeKey", key, "ChangeOnNoChange", "Explode");

            Assert.False(Handler.ExecuteTask("Change Watch", second));
            Assert.Contains("Explode", Value(second, "RunMessage"));
        }

        [Fact]
        public void TryGetSkip_ignores_a_step_that_is_not_Watch()
        {
            Configuration tape = Tape("ChangeResult", "UNCHANGED", "ChangeOnNoChange", "Skip");

            Assert.False(Handler.TryGetSkip("Change SomethingElse", tape, out _));
        }

        // ---- hashing ------------------------------------------------------------

        [Fact]
        public void Hash_mode_keeps_the_value_out_of_the_state_file()
        {
            // ⚠️ The value being watched may be an agent's output, and a state file is read by whoever looks at
            // the directory. `hash` stores the fact that it changed, not what it says.
            string key = "hash-" + Guid.NewGuid().ToString("N");
            string secret = "the agent said something private";

            Configuration tape = Tape(key, secret, "ChangeKey", key, "ChangeCompare", "hash");

            Assert.True(Handler.ExecuteTask("Change Watch", tape));

            string stored = ReadStore(key);

            Assert.StartsWith("sha256:", stored);
            Assert.DoesNotContain("private", stored);
            Assert.DoesNotContain(secret, stored);
        }

        [Fact]
        public void Hash_mode_notices_a_change_in_the_value()
        {
            string key = "hashchange-" + Guid.NewGuid().ToString("N");

            Assert.True(Handler.ExecuteTask("Change Watch",
                Tape(key, "one", "ChangeKey", key, "ChangeCompare", "hash")));

            Configuration second = Tape(key, "two", "ChangeKey", key, "ChangeCompare", "hash");

            Assert.True(Handler.ExecuteTask("Change Watch", second));
            Assert.Equal("CHANGED", Value(second, "ChangeResult"));
        }

        // ---- one store, keyed by the value --------------------------------------

        [Fact]
        public void Two_routines_watching_the_same_value_share_one_store()
        {
            // "When did this last change" is a property of the VALUE, so a second routine watching it must not
            // see it as new — otherwise every routine keeps its own idea of when it last moved.
            string key = "shared-" + Guid.NewGuid().ToString("N");

            Assert.True(Handler.ExecuteTask("Change Watch", Tape(key, "v", "ChangeKey", key)));

            Configuration other = Tape(key, "v", "ChangeKey", key);

            Assert.True(Handler.ExecuteTask("Change Watch", other));
            Assert.Equal("UNCHANGED", Value(other, "ChangeResult"));
        }

        [Fact]
        public void ChangeStore_keeps_a_watch_separate()
        {
            string key = "separate-" + Guid.NewGuid().ToString("N");

            Assert.True(Handler.ExecuteTask("Change Watch",
                Tape(key, "v", "ChangeKey", key, "ChangeStore", "one-" + key)));

            Configuration other = Tape(key, "v", "ChangeKey", key, "ChangeStore", "two-" + key);

            Assert.True(Handler.ExecuteTask("Change Watch", other));
            Assert.Equal("FIRST", Value(other, "ChangeResult"));
        }

        // ---- the declaration the console draws ---------------------------------

        [Fact]
        public void The_declaration_says_what_every_parameter_is_for()
        {
            IList<TaskParameter> declared = Handler.ParametersForCliArg["Watch"];

            Assert.Equal(new[] { "ChangeKey", "ChangeCompare", "ChangeOnNoChange", "ChangeStore", "ChangeNotify" },
                         declared.Where(p => p.Direction != TaskParameterDirection.Out).Select(p => p.Name));

            Assert.Equal(new[] { "ChangeResult", "ChangeWas", "ChangeNow", "ChangeVerdict" },
                         declared.Where(p => p.Direction == TaskParameterDirection.Out).Select(p => p.Name));

            // The two closed sets, so the editor draws dropdowns rather than boxes nobody can spell into.
            Assert.Equal(ChangeWatchTaskHandler.COMPARE_SOURCE,
                         declared.First(p => p.Name == "ChangeCompare").Source);
            Assert.Equal(TaskParameterKind.Choice, declared.First(p => p.Name == "ChangeCompare").Kind);
            Assert.Equal(ChangeWatchTaskHandler.ONNOCHANGE_SOURCE,
                         declared.First(p => p.Name == "ChangeOnNoChange").Source);

            // A Keys input, so the editor offers the values in scope at that step.
            Assert.Equal(TaskParameterKind.Keys, declared.First(p => p.Name == "ChangeKey").Kind);

            // A Reference the manager can resolve, so a typo is refused on save rather than at 07:00.
            Assert.Equal(TaskParameterKind.Reference, declared.First(p => p.Name == "ChangeNotify").Kind);
            Assert.Equal("notifyTargets", declared.First(p => p.Name == "ChangeNotify").Source);

            // The description is the whole point of a descriptor: it is what a person reads under the field.
            foreach (TaskParameter parameter in declared)
                Assert.False(string.IsNullOrWhiteSpace(parameter.Description), $"{parameter.Name} has no description");
        }

        [Fact]
        public void Every_shipped_value_of_the_two_new_sets_is_one_the_handler_implements()
        {
            // ⚠️ The config decides what is OFFERED and what validation ACCEPTS, but only the handler knows
            // what WORKS. A set that drifts from the code hands the owner a value that saves and then fails.
            IDictionary<string, IList<string>> sets = RoutineValues.Defaults();

            Assert.Equal(new[] { "value", "hash" }, sets["changecompare"]);

            Assert.Equal(new[] { "Skip", "Stop", "Continue" }, sets["changeonnochange"]);

            // Each one has to reach a real branch, not fall through to "is none of …".
            string key = "drift-" + Guid.NewGuid().ToString("N");

            Assert.True(Handler.ExecuteTask("Change Watch",
                Tape(key, "v", "ChangeKey", key, "ChangeCompare", "value")));
            Assert.True(Handler.ExecuteTask("Change Watch",
                Tape(key, "v", "ChangeKey", key, "ChangeCompare", "hash")));

            foreach (string policy in sets["changeonnochange"])
            {
                Configuration tape = Tape(key, "v", "ChangeKey", key, "ChangeCompare", "hash",
                                          "ChangeOnNoChange", policy);

                // "Stop" is the only one that fails the run; the other two carry on.
                bool carriedOn = Handler.ExecuteTask("Change Watch", tape);

                Assert.Equal(!string.Equals(policy, "Stop", StringComparison.OrdinalIgnoreCase), carriedOn);
                Assert.DoesNotContain("is none of", Value(tape, "RunMessage") ?? string.Empty);
            }
        }

        // ---- helpers ------------------------------------------------------------

        static Configuration Tape(params string[] keysAndValues)
        {
            Configuration tape = new Configuration();

            for (int i = 0; i + 1 < keysAndValues.Length; i += 2)
                tape.Pairs.Add(new ConfigPair() { Key = keysAndValues[i], Value = keysAndValues[i + 1] });

            return tape;
        }

        /// <summary>The newest value for a key — the rule the tape follows.</summary>
        static string Value(Configuration tape, string key)
        {
            string found = null;

            foreach (ConfigPair pair in tape.Pairs)
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    found = pair.Value;

            return found;
        }

        /// <summary>
        /// The state file the handler wrote, read back the way the handler reads it — so the test proves the
        /// FILE and not just the return value.
        /// </summary>
        static string ReadStore(string store)
        {
            string path = System.IO.Path.Combine(Folder, "change-" + store + ".state");

            Assert.True(Fe.Core.IO.Files.TryReadFile(path, out string content, false),
                        $"no state file at {path}");

            return content.Trim();
        }
    }
}