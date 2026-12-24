using ES.Routine.Interfaces;
using ES.Routine.TaskHandlers.AgentRun;
using Fe.Proto.Config;
using System;
using Xunit;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// <c>{Name}</c> in an agent prompt, when Name is a value the run holds.
    ///
    /// ⚠️ This is the rule that makes a loop useful — one prompt, one word changed per item — AND the rule that
    /// has to be safe: prompts contain braces for other reasons (JSON examples, code samples), and every one of
    /// those tests is about a prompt that must come out EXACTLY as it was written.
    /// </summary>
    [Collection("routine")]
    public class AgentRunSubstituteTests
    {
        static Configuration Tape(params string[] keysAndValues)
        {
            Configuration tape = new Configuration();

            for (int i = 0; i + 1 < keysAndValues.Length; i += 2)
                tape.Pairs.Add(new ConfigPair() { Key = keysAndValues[i], Value = keysAndValues[i + 1] });

            return tape;
        }

        [Fact]
        public void A_name_the_run_holds_is_replaced()
        {
            // The motivating case: one routine, five items, and the host is the one word that differs.
            Configuration tape = Tape("HostName", "orin");

            Assert.Equal("Verify the KB's claims on orin against that host.",
                         AgentRunHandler.Substitute("Verify the KB's claims on {HostName} against that host.", tape));
        }

        [Fact]
        public void Several_names_in_one_prompt_are_all_replaced()
        {
            Configuration tape = Tape("HostName", "orin", "Count", "5");

            Assert.Equal("orin has 5 claims to check",
                         AgentRunHandler.Substitute("{HostName} has {Count} claims to check", tape));
        }

        [Fact]
        public void Json_substitute_escapes_values_inside_a_json_template()
        {
            Configuration tape = Tape("Verdict", "INVALID", "Assessment", "He said \"no\"\nsecond line");

            string result = RoutineTape.SubstituteJson(
                "{\"body\":\"**Verdict:** {Verdict}\\n\\n{Assessment}\"}", tape, "test");

            Assert.Equal("{\"body\":\"**Verdict:** INVALID\\n\\nHe said \\\"no\\\"\\nsecond line\"}", result);
        }

        [Fact]
        public void A_name_the_run_does_NOT_hold_is_left_exactly_as_written()
        {
            // ⚠️ THE SAFETY RULE. A prompt with a JSON example in it must not be mangled by the mere presence of
            // braces — only a brace pair that names a value the run actually has is a substitution.
            Configuration tape = Tape("HostName", "orin");

            const string json = "Return {\"host\": \"orin\", \"ok\": true} and nothing else.";

            Assert.Equal(json, AgentRunHandler.Substitute(json, tape));
        }

        [Fact]
        public void A_brace_pair_naming_something_else_is_left_alone()
        {
            Configuration tape = Tape("HostName", "orin");

            Assert.Equal("use {SomeOtherValue} here", AgentRunHandler.Substitute("use {SomeOtherValue} here", tape));
        }

        [Fact]
        public void The_newest_value_for_a_name_wins()
        {
            // ⚠️ The tape carries a step's own parameters as well as earlier steps' outputs, so a name can appear
            // more than once — the same rule every other handler follows.
            Configuration tape = Tape("HostName", "old", "HostName", "new");

            Assert.Equal("new", AgentRunHandler.Substitute("{HostName}", tape));
        }

        [Fact]
        public void A_prompt_with_no_braces_is_returned_untouched()
        {
            Configuration tape = Tape("HostName", "orin");
            const string plain = "Do the thing, then report what you found.";

            Assert.Equal(plain, AgentRunHandler.Substitute(plain, tape));
        }

        [Fact]
        public void An_unclosed_brace_is_left_as_written()
        {
            // Half a brace pair is text, not a substitution — and it must not swallow the rest of the prompt.
            Configuration tape = Tape("HostName", "orin");

            Assert.Equal("about {HostName and more", AgentRunHandler.Substitute("about {HostName and more", tape));
        }

        [Fact]
        public void An_empty_name_names_nothing()
        {
            Configuration tape = Tape("HostName", "orin");

            Assert.Equal("{} stays {}", AgentRunHandler.Substitute("{} stays {}", tape));
        }

        [Fact]
        public void An_empty_value_replaces_the_name_with_nothing()
        {
            // An empty value is a value: the name is on the run, so it is used. (Whether that is useful is the
            // author's business; silently keeping the braces would be worse than the honest empty substitution.)
            Configuration tape = Tape("HostName", "");

            Assert.Equal("on  today", AgentRunHandler.Substitute("on {HostName} today", tape));
        }

        [Fact]
        public void A_null_prompt_or_no_values_is_survivable()
        {
            Assert.Null(AgentRunHandler.Substitute(null, Tape("A", "1")));
            Assert.Equal("hello {A}", AgentRunHandler.Substitute("hello {A}", null));
            Assert.Equal("hello {A}", AgentRunHandler.Substitute("hello {A}", new Configuration()));
        }
    }
}