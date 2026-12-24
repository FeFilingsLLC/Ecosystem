using ES.Routine.Manager;
using ES.Routine.TaskHandlers.GuardTask;
using Fe.Proto.Config;
using Xunit;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// The permitted values for Choice parameters, and the rule that ties them to the code.
    ///
    /// These sets are what the console's dropdowns offer and what save-time validation will accept. The one
    /// thing that can go wrong is drift: a set that offers something the handler cannot do (the owner is told
    /// a value is valid, then the run refuses it), or a handler that can do something no set offers (the value
    /// is right and nothing will let you type it).
    /// </summary>
    [Collection("routine")]
    public class RoutineValuesTests
    {
        static Configuration File(params string[] keysAndValues)
        {
            Configuration config = new Configuration();

            for (int i = 0; i + 1 < keysAndValues.Length; i += 2)
                config.Pairs.Add(new ConfigPair() { Key = keysAndValues[i], Value = keysAndValues[i + 1] });

            return config;
        }

        static string Reason(Configuration config)
        {
            ConfigPair pair = config.Pairs.FirstOrDefault(
                p => string.Equals(p.Key, GuardTaskHandler.RUN_MESSAGE_PARAM, StringComparison.OrdinalIgnoreCase));

            return pair == null ? string.Empty : pair.Value;
        }

        [Fact]
        public void The_shipped_sets_are_the_ones_the_handlers_name()
        {
            var sets = RoutineValues.Defaults();

            Assert.True(sets.ContainsKey(GuardTaskHandler.FORMS_SOURCE));
            Assert.True(sets.ContainsKey(GuardTaskHandler.ONFAIL_SOURCE));

            Assert.Equal(
                new[] { "equals", "contains", "matches", "nonempty", "empty", "atLeast", "atMost" },
                sets[GuardTaskHandler.FORMS_SOURCE]);

            Assert.Equal(new[] { "Stop", "Continue", "Skip" }, sets[GuardTaskHandler.ONFAIL_SOURCE]);
        }

        [Fact]
        public void Every_shipped_form_is_one_the_guard_can_evaluate()
        {
            // ⚠️ The drift check, as a test. A form in the set that the handler does not implement would be
            // OFFERED by the console and then refused at 07:00 — the operator told a value is valid by the
            // dropdown, and told it is not by the run.
            foreach (string form in RoutineValues.Defaults()[GuardTaskHandler.FORMS_SOURCE])
            {
                var config = new Configuration();

                config.Pairs.Add(new ConfigPair() { Key = "GuardKey", Value = "Answer" });
                config.Pairs.Add(new ConfigPair() { Key = "Answer", Value = "5" });
                config.Pairs.Add(new ConfigPair() { Key = "GuardTest", Value = form });

                // A value only where the form compares against one: giving one to `nonempty` is a different
                // mistake, and it has its own message.
                if (form != "nonempty" && form != "empty")
                    config.Pairs.Add(new ConfigPair() { Key = "GuardValue", Value = "20" });

                new GuardTaskHandler().ExecuteTask("Guard Check", config);

                Assert.DoesNotContain("I do not know that test", Reason(config));
            }
        }

        [Fact]
        public void A_value_given_to_a_form_that_takes_none_names_the_right_field()
        {
            // ⚠️ Composing anyway would say "I do not know that test" — blaming the form, which is fine, when
            // the stray value is the thing to remove.
            var config = new Configuration();

            config.Pairs.Add(new ConfigPair() { Key = "GuardKey", Value = "Answer" });
            config.Pairs.Add(new ConfigPair() { Key = "Answer", Value = "5" });
            config.Pairs.Add(new ConfigPair() { Key = "GuardTest", Value = "nonempty" });
            config.Pairs.Add(new ConfigPair() { Key = "GuardValue", Value = "20" });

            Assert.False(new GuardTaskHandler().ExecuteTask("Guard Check", config));

            Assert.Contains("takes no value", Reason(config));
            Assert.Contains("GuardValue", Reason(config));
            Assert.DoesNotContain("I do not know that test", Reason(config));
        }

        [Fact]
        public void A_form_the_handler_does_not_implement_is_refused_by_name()
        {
            // The other half: a value outside the set must be refused, so an owner cannot widen a set into a
            // lie by editing the file alone.
            Configuration config = new Configuration();

            config.Pairs.Add(new ConfigPair() { Key = "GuardKey", Value = "Answer" });
            config.Pairs.Add(new ConfigPair() { Key = "Answer", Value = "5" });
            config.Pairs.Add(new ConfigPair() { Key = "GuardTest", Value = "roughlyTwenty" });

            Assert.False(new GuardTaskHandler().ExecuteTask("Guard Check", config));
            Assert.Contains("I do not know that test", Reason(config));
        }

        [Fact]
        public void The_files_values_override_the_shipped_ones()
        {
            var sets = RoutineValues.Merge(
                RoutineValues.Defaults(),
                File("guardforms", "equals; contains ;   matches"));

            Assert.Equal(new[] { "equals", "contains", "matches" }, sets["guardforms"]);

            // …and a set the file does not mention is untouched.
            Assert.Equal(new[] { "Stop", "Continue", "Skip" }, sets["guardonfail"]);
        }

        [Fact]
        public void A_line_left_empty_keeps_the_shipped_set()
        {
            // ⚠️ Blanking a line by accident must not offer an empty dropdown and refuse every value.
            var sets = RoutineValues.Merge(RoutineValues.Defaults(), File("guardforms", "", "guardonfail", " ; "));

            Assert.Equal(7, sets["guardforms"].Count);
            Assert.Equal(3, sets["guardonfail"].Count);
        }

        [Fact]
        public void A_set_the_file_adds_is_available()
        {
            var sets = RoutineValues.Merge(RoutineValues.Defaults(), File("colours", "red;green"));

            Assert.Equal(new[] { "red", "green" }, sets["colours"]);
        }

        [Fact]
        public void A_case_different_name_replaces_the_set_rather_than_adding_a_twin()
        {
            // A JSON file an owner typed by hand may not match the shipped casing, and two sets that differ
            // only in case would be two different lists to two different readers.
            var sets = RoutineValues.Merge(RoutineValues.Defaults(), File("GuardForms", "equals"));

            Assert.Equal(new[] { "equals" }, sets[GuardTaskHandler.FORMS_SOURCE]);
            Assert.Single(sets.Keys.Where(k => string.Equals(k, GuardTaskHandler.FORMS_SOURCE, StringComparison.OrdinalIgnoreCase)));
        }

        [Fact]
        public void Nothing_at_all_is_not_a_crash()
        {
            var sets = RoutineValues.Merge(RoutineValues.Defaults(), null);

            Assert.Equal(7, sets["guardforms"].Count);

            // A pair with no name is skipped rather than becoming a nameless set. ⚠️ Asserted as "the set
            // count did not change and no nameless key appeared" rather than as a magic number: a count here
            // fails every time a handler adds a set, which teaches the next person to update the number
            // instead of reading the rule.
            var merged = RoutineValues.Merge(RoutineValues.Defaults(), File("", "x"));

            Assert.DoesNotContain(string.Empty, merged.Keys);
            Assert.Equal(RoutineValues.Defaults().Count, merged.Count);
        }
    }
}
