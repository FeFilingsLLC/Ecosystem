using ES.Routine.Manager;
using Fe.Proto.Config;
using Xunit;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// The run's values: one pair per name, newest wins.
    ///
    /// This is the rule the whole of a routine's readability rests on — a person writing a routine has to be
    /// able to hold "what does this name mean at this step" in their head, and the console cannot show them a
    /// list it cannot compute. The bug these pin was measured live: the runner APPENDED each step's
    /// parameters, so a name two steps shared appeared twice, and step 2 read step 1's value and passed a
    /// check it should have failed.
    /// </summary>
    [Collection("routine")]
    public class RunTapeTests
    {
        static Configuration Tape(params string[] keysAndValues)
        {
            Configuration tape = new Configuration();

            for (int i = 0; i + 1 < keysAndValues.Length; i += 2)
                tape.Pairs.Add(new ConfigPair() { Key = keysAndValues[i], Value = keysAndValues[i + 1] });

            return tape;
        }

        static Configuration Step(params string[] keysAndValues) => Tape(keysAndValues);

        static int CountOf(Configuration tape, string key)
        {
            int count = 0;

            foreach (ConfigPair pair in tape.Pairs)
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    count++;

            return count;
        }

        [Fact]
        public void A_new_name_is_added()
        {
            Configuration tape = Tape();

            RunTape.Put(tape, "DiskFreeGB", "42");

            Assert.Equal("42", RunTape.Get(tape, "DiskFreeGB"));
            Assert.Equal(1, tape.Pairs.Count);
        }

        [Fact]
        public void An_existing_name_is_replaced_not_duplicated()
        {
            Configuration tape = Tape("DiskFreeGB", "42");

            RunTape.Put(tape, "DiskFreeGB", "5");

            Assert.Equal("5", RunTape.Get(tape, "DiskFreeGB"));
            Assert.Equal(1, tape.Pairs.Count);
            Assert.Equal(1, CountOf(tape, "DiskFreeGB"));
        }

        [Fact]
        public void A_name_is_matched_whatever_its_case()
        {
            Configuration tape = Tape("DiskFreeGB", "42");

            RunTape.Put(tape, "diskfreegb", "5");

            Assert.Equal(1, tape.Pairs.Count);
            Assert.Equal("5", RunTape.Get(tape, "DISKFREEGB"));
        }

        [Fact]
        public void A_second_step_replaces_a_name_the_first_step_declared()
        {
            // The live failure, as a unit: step 1 says 42, step 2 says 5, and the tape holds ONE value — 5.
            Configuration tape = Tape();

            RunTape.PutAll(tape, Step("GuardKey", "DiskFreeGB", "DiskFreeGB", "42", "GuardTest", "atLeast:20").Pairs);
            RunTape.PutAll(tape, Step("GuardKey", "DiskFreeGB", "DiskFreeGB", "5", "GuardTest", "contains:CONFIRMED").Pairs);

            Assert.Equal("5", RunTape.Get(tape, "DiskFreeGB"));
            Assert.Equal(1, CountOf(tape, "DiskFreeGB"));
            Assert.Equal("contains:CONFIRMED", RunTape.Get(tape, "GuardTest"));

            // Every name once: GuardKey, DiskFreeGB and GuardTest — three names, three pairs.
            Assert.Equal(3, tape.Pairs.Count);
        }

        [Fact]
        public void A_value_a_step_does_not_declare_is_still_carried_from_an_earlier_step()
        {
            // The other half of the rule: replacing must not mean forgetting. Step 2 names no DiskFreeGB,
            // and still sees step 1's.
            Configuration tape = Tape();

            RunTape.PutAll(tape, Step("DiskFreeGB", "42").Pairs);
            RunTape.PutAll(tape, Step("GuardTest", "atLeast:20").Pairs);

            Assert.Equal("42", RunTape.Get(tape, "DiskFreeGB"));
        }

        [Fact]
        public void A_tape_that_already_carries_duplicates_answers_with_the_newest()
        {
            // A run started before this rule, or a handler writing its own name twice: the lookup must still
            // be predictable, and it is the same answer as the rule.
            Configuration tape = Tape("DiskFreeGB", "42", "DiskFreeGB", "5", "DiskFreeGB", "7");

            Assert.Equal("7", RunTape.Get(tape, "DiskFreeGB"));
        }

        [Fact]
        public void A_name_the_tape_does_not_hold_is_empty_and_reported_as_absent()
        {
            Configuration tape = Tape("DiskFreeGB", "42");

            Assert.Equal(string.Empty, RunTape.Get(tape, "NotThere"));
            Assert.False(RunTape.TryGet(tape, "NotThere", out string value));
            Assert.Equal(string.Empty, value);

            Assert.True(RunTape.TryGet(tape, "DiskFreeGB", out string found));
            Assert.Equal("42", found);
        }

        [Fact]
        public void An_empty_value_is_still_a_name_that_exists()
        {
            // The difference a handler turns on: "nothing found" is an answer, not a missing name.
            Configuration tape = Tape("Answer", string.Empty);

            Assert.True(RunTape.TryGet(tape, "Answer", out string value));
            Assert.Equal(string.Empty, value);
        }

        [Fact]
        public void The_names_are_listed_once_each_in_the_order_they_appeared()
        {
            Configuration tape = Tape("A", "1", "B", "2", "A", "3", "C", "4");

            Assert.Equal(new[] { "A", "B", "C" }, RunTape.Names(tape));
        }

        [Fact]
        public void Nothing_at_all_is_not_a_crash()
        {
            Assert.Equal(string.Empty, RunTape.Get(null, "A"));

            Configuration empty = Tape();
            Assert.Equal(string.Empty, RunTape.Get(empty, "A"));
            Assert.Empty(RunTape.Names(empty));

            RunTape.Put(null, "A", "1");
            RunTape.Put(empty, string.Empty, "1");
            RunTape.PutAll(empty, null);
            RunTape.PutAll(null, Step("A", "1").Pairs);

            Assert.Empty(empty.Pairs);
        }

        [Fact]
        public void A_null_value_is_stored_as_an_empty_one()
        {
            Configuration tape = Tape();

            RunTape.Put(tape, "Answer", null);

            Assert.Equal(string.Empty, RunTape.Get(tape, "Answer"));
        }
    }
}
