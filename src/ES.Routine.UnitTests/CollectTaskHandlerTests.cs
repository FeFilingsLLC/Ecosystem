using ES.Routine.Interfaces;
using ES.Routine.Manager;
using ES.Routine.TaskHandlers.CollectTask;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// Collect Into: the routine learns to conclude.
    ///
    /// ⚠️ Every tape here is built the way the RUNNER does — the step's own parameters plus whatever earlier
    /// steps left — because that is the shape that has caught two bugs in this suite already.
    /// </summary>
    [Collection("routine")]
    public class CollectTaskHandlerTests
    {
        static readonly CollectTaskHandler Handler = new CollectTaskHandler();

        // ---- gathering ----------------------------------------------------------

        [Fact]
        public void It_gathers_the_named_values_into_one_document()
        {
            Configuration tape = Tape("KbVerifyKbHost", "CONFIRMED", "KbVerifyEngineHost", "CONFIRMED",
                                      "KbVerifyFrontDoor", "STALE",
                                      "CollectFrom", "KbVerifyKbHost,KbVerifyEngineHost,KbVerifyFrontDoor");

            Assert.True(Handler.ExecuteTask("Collect Into", tape));

            string document = Value(tape, "Collected");

            Assert.Contains("## KbVerifyKbHost", document);
            Assert.Contains("## KbVerifyEngineHost", document);
            Assert.Contains("## KbVerifyFrontDoor", document);
            Assert.Contains("STALE", document);

            Assert.Equal("3", Value(tape, "CollectCount"));
            Assert.Equal("0", Value(tape, "CollectOmitted"));
            Assert.Equal("Collected", Value(tape, "CollectArtifact"));
        }

        [Fact]
        public void The_document_lands_on_the_key_the_routine_names()
        {
            Configuration tape = Tape("A", "1", "CollectFrom", "A", "CollectOutputKey", "KbVerifyDigest");

            Assert.True(Handler.ExecuteTask("Collect Into", tape));

            Assert.Equal("KbVerifyDigest", Value(tape, "CollectArtifact"));
            Assert.Contains("## A", Value(tape, "KbVerifyDigest"));

            // And the header is the author's line, not a hardcoded one.
            Configuration titled = Tape("A", "1", "CollectFrom", "A", "CollectHeader", "KB verification");

            Assert.True(Handler.ExecuteTask("Collect Into", titled));
            Assert.StartsWith("KB verification", Value(titled, "Collected"));
        }

        [Fact]
        public void The_five_way_host_split_becomes_one_document()
        {
            // The use case this exists for: five steps, five DISTINCT result names, one thing to read.
            Configuration tape = Tape(
                "KbVerifyFrontDoor", "CONFIRMED — 3 claims checked",
                "KbVerifyKbHost", "CONFIRMED — 5 claims checked",
                "KbVerifyEngineHost", "CONFIRMED — 2 claims checked",
                "KbVerifyChecker", "CONFIRMED — 1 claim checked",
                "KbVerifyInferenceHost", "NOT CHECKED — host unreachable",
                "CollectFrom", "KbVerifyFrontDoor,KbVerifyKbHost,KbVerifyEngineHost,KbVerifyChecker,KbVerifyInferenceHost");

            Assert.True(Handler.ExecuteTask("Collect Into", tape));

            string document = Value(tape, "Collected");

            Assert.Equal("5", Value(tape, "CollectCount"));

            foreach (string host in new[] { "FrontDoor", "KbHost", "EngineHost", "Checker", "InferenceHost" })
                Assert.Contains("## KbVerify" + host, document);
        }

        [Fact]
        public void A_key_two_steps_wrote_gathers_the_newest_value()
        {
            // ⚠️ The tape keeps one pair per key with the newest winning, so this is the value a step would
            // have read. Collect follows the same rule as every other handler.
            Configuration tape = Tape("KbVerifyResult", "OLD", "KbVerifyResult", "NEW", "CollectFrom", "KbVerifyResult");

            Assert.True(Handler.ExecuteTask("Collect Into", tape));

            Assert.Contains("NEW", Value(tape, "Collected"));
            Assert.DoesNotContain("OLD", Value(tape, "Collected"));
        }

        // ---- ⚠️ the trap: never omit a value silently ---------------------------

        [Fact]
        public void An_empty_value_is_left_out_but_is_NAMED_in_the_document()
        {
            // The most dangerous artifact this estate could produce is a digest that quietly drops the host that
            // produced nothing. It is left out — and it is named, and counted.
            Configuration tape = Tape("KbVerifyKbHost", "CONFIRMED", "KbVerifyInferenceHost", "",
                                      "CollectFrom", "KbVerifyKbHost,KbVerifyInferenceHost");

            Assert.True(Handler.ExecuteTask("Collect Into", tape));

            string document = Value(tape, "Collected");

            Assert.Contains("## KbVerifyKbHost", document);
            Assert.Contains("not shown (empty): KbVerifyInferenceHost", document);

            Assert.Equal("1", Value(tape, "CollectCount"));
            Assert.Equal("1", Value(tape, "CollectOmitted"));
            Assert.Contains("KbVerifyInferenceHost", Value(tape, "CollectVerdict"));
        }

        [Fact]
        public void A_whitespace_only_value_counts_as_empty()
        {
            Configuration tape = Tape("A", "value", "B", "   ", "CollectFrom", "A,B");

            Assert.True(Handler.ExecuteTask("Collect Into", tape));

            Assert.Contains("not shown (empty): B", Value(tape, "Collected"));
            Assert.Equal("1", Value(tape, "CollectOmitted"));
        }

        [Fact]
        public void IncludeEmpty_puts_them_in_and_leaves_nothing_out()
        {
            Configuration tape = Tape("A", "value", "B", "", "CollectFrom", "A,B", "CollectIncludeEmpty", "true");

            Assert.True(Handler.ExecuteTask("Collect Into", tape));

            string document = Value(tape, "Collected");

            Assert.Contains("## B", document);
            Assert.Contains("(empty)", document);
            Assert.DoesNotContain("not shown", document);
            Assert.Equal("0", Value(tape, "CollectOmitted"));
        }

        [Fact]
        public void Nothing_at_all_was_left_out_says_nothing_about_it()
        {
            // A "not shown" line on a document that left nothing out is noise, and noise is how a warning stops
            // being read.
            Configuration tape = Tape("A", "1", "CollectFrom", "A");

            Assert.True(Handler.ExecuteTask("Collect Into", tape));

            Assert.DoesNotContain("not shown", Value(tape, "Collected"));
        }

        // ---- formats ------------------------------------------------------------

        [Fact]
        public void The_json_format_is_actually_json()
        {
            // Parsed, not eyeballed: the format exists so something else can read it.
            Configuration tape = Tape("KbVerifyKbHost", "CONFIRMED\nsecond line", "KbVerifyInferenceHost", "",
                                      "CollectFrom", "KbVerifyKbHost,KbVerifyInferenceHost",
                                      "CollectFormat", "json");

            Assert.True(Handler.ExecuteTask("Collect Into", tape));

            using JsonDocument parsed = JsonDocument.Parse(Value(tape, "Collected"));

            Assert.Equal("CONFIRMED\nsecond line", parsed.RootElement.GetProperty("KbVerifyKbHost").GetString());

            // ⚠️ And it says what was left out, in the machine-readable one too.
            Assert.Equal("KbVerifyInferenceHost",
                         parsed.RootElement.GetProperty("_not_shown_empty")[0].GetString());
        }

        [Fact]
        public void The_json_format_escapes_a_value_that_would_break_it()
        {
            Configuration tape = Tape("A", "a \"quoted\" \\ value", "CollectFrom", "A", "CollectFormat", "json");

            Assert.True(Handler.ExecuteTask("Collect Into", tape));

            using JsonDocument parsed = JsonDocument.Parse(Value(tape, "Collected"));

            Assert.Equal("a \"quoted\" \\ value", parsed.RootElement.GetProperty("A").GetString());
        }

        [Fact]
        public void The_table_format_keeps_a_multiline_value_in_one_cell()
        {
            Configuration tape = Tape("A", "line one\nline two", "CollectFrom", "A", "CollectFormat", "table");

            Assert.True(Handler.ExecuteTask("Collect Into", tape));

            string document = Value(tape, "Collected");

            Assert.Contains("| A |", document);

            // The row is ONE line: a raw newline would end the row and stop it being a table.
            string row = document.Split('\n').First(l => l.StartsWith("| A |"));
            Assert.Contains("line one", row);
            Assert.Contains("line two", row);
        }

        [Fact]
        public void An_unknown_format_is_a_defect()
        {
            Configuration tape = Tape("A", "1", "CollectFrom", "A", "CollectFormat", "yaml");

            Assert.False(Handler.ExecuteTask("Collect Into", tape));
            Assert.Contains("yaml", Value(tape, "RunMessage"));
        }

        // ---- defects are not answers -------------------------------------------

        [Fact]
        public void A_name_that_is_not_on_the_tape_is_a_defect()
        {
            Configuration tape = Tape("KbVerifyKbHost", "CONFIRMED", "CollectFrom", "KbVerifyKbHost,KbVerifyInferenceHost");

            Assert.False(Handler.ExecuteTask("Collect Into", tape));

            Assert.Contains("KbVerifyInferenceHost", Value(tape, "RunMessage"));
            Assert.Contains("KbVerifyKbHost", Value(tape, "RunMessage"));   // names what the run DOES hold
        }

        [Fact]
        public void A_missing_CollectFrom_is_a_defect()
        {
            Configuration tape = Tape("A", "1");

            Assert.False(Handler.ExecuteTask("Collect Into", tape));
            Assert.Contains("CollectFrom", Value(tape, "RunMessage"));
        }

        [Fact]
        public void Children_gathers_what_a_ForEach_step_produced()
        {
            // ⚠️ The block is what the JOIN wrote onto THIS run's tape: a parent cannot read its children's
            // values, they have their own runs. One line per item, one section per item.
            Configuration tape = Tape(
                "EachResults",
                "optiplex-two | done | CONFIRMED - 3 claims checked\n"
                + "the inference host | failed | ⚠️ FAILED — the host did not answer",
                "CollectFrom", "children");

            Assert.True(Handler.ExecuteTask("Collect Into", tape));

            string document = Value(tape, "Collected");

            Assert.Contains("## optiplex-two", document);
            Assert.Contains("CONFIRMED - 3 claims checked", document);

            // ⚠️ The child that failed keeps its own heading AND its reason.
            Assert.Contains("## the inference host (failed)", document);
            Assert.Contains("the host did not answer", document);

            Assert.Equal("2", Value(tape, "CollectCount"));
        }

        [Fact]
        public void Children_works_in_every_format()
        {
            Configuration json = Tape("EachResults", "a | done | 1\nb | skipped | nothing to do — still [v]",
                                      "CollectFrom", "children", "CollectFormat", "json");

            Assert.True(Handler.ExecuteTask("Collect Into", json));

            using JsonDocument parsed = JsonDocument.Parse(Value(json, "Collected"));

            Assert.Equal("1", parsed.RootElement.GetProperty("a").GetString());

            // A child that had nothing to do says so, by name, in the machine-readable one too.
            Assert.Contains("nothing to do", parsed.RootElement.GetProperty("b (skipped)").GetString());
        }

        [Fact]
        public void Children_can_be_gathered_alongside_named_values()
        {
            Configuration tape = Tape("EachResults", "a | done | 1", "Summary", "all good",
                                      "CollectFrom", "children,Summary");

            Assert.True(Handler.ExecuteTask("Collect Into", tape));

            string document = Value(tape, "Collected");

            Assert.Contains("## a", document);
            Assert.Contains("## Summary", document);
        }

        [Fact]
        public void Children_with_no_ForEach_step_says_WHICH_step_is_missing()
        {
            // ⚠️ "No ForEach Over step ran" is a different fact from "the children produced nothing", and the
            // message says which — a digest that silently came out empty is what this handler exists to prevent.
            Configuration tape = Tape("Something", "a value", "CollectFrom", "children");

            Assert.False(Handler.ExecuteTask("Collect Into", tape));

            Assert.Contains("ForEach Over", Value(tape, "RunMessage"));
            Assert.Contains(FanOutTape.RESULTS_KEY, Value(tape, "RunMessage"));
            Assert.Contains("Something", Value(tape, "RunMessage"));   // names what the run DOES hold
        }

        [Fact]
        public void A_children_block_that_is_empty_is_not_a_document()
        {
            Configuration tape = Tape("EachResults", "   ", "CollectFrom", "children");

            Assert.False(Handler.ExecuteTask("Collect Into", tape));
            Assert.Contains("ForEach Over", Value(tape, "RunMessage"));
        }

        // ---- the file -----------------------------------------------------------

        [Fact]
        public void It_writes_the_document_to_a_file_when_asked()
        {
            string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                                                 "collect-test-" + Guid.NewGuid().ToString("N") + ".md");

            Configuration tape = Tape("A", "1", "CollectFrom", "A", "CollectPath", path);

            Assert.True(Handler.ExecuteTask("Collect Into", tape));

            Assert.True(Fe.Core.IO.Files.TryReadFile(path, out string written, false), $"no file at {path}");
            Assert.Equal(Value(tape, "Collected"), written);

            System.IO.File.Delete(path);
        }

        [Fact]
        public void A_file_that_cannot_be_written_is_a_defect()
        {
            Configuration tape = Tape("A", "1", "CollectFrom", "A",
                                      "CollectPath", "/no/such/directory/digest.md");

            Assert.False(Handler.ExecuteTask("Collect Into", tape));
            Assert.Contains("/no/such/directory/digest.md", Value(tape, "RunMessage"));

            // The document is still on the tape: the reason says which part did not happen.
            Assert.Contains("## A", Value(tape, "Collected"));
        }

        // ---- the declaration the console draws ---------------------------------

        [Fact]
        public void The_declaration_says_what_every_parameter_is_for()
        {
            IList<TaskParameter> declared = Handler.ParametersForCliArg["Into"];

            Assert.Equal(new[] { "CollectFrom", "CollectFormat", "CollectHeader", "CollectOutputKey",
                                 "CollectPath", "CollectIncludeEmpty", "CollectNotify" },
                         declared.Where(p => p.Direction != TaskParameterDirection.Out).Select(p => p.Name));

            Assert.Equal(new[] { "CollectArtifact", "CollectCount", "CollectOmitted", "CollectVerdict" },
                         declared.Where(p => p.Direction == TaskParameterDirection.Out).Select(p => p.Name));

            // A Keys input, so the editor offers the values in scope at that step.
            Assert.Equal(TaskParameterKind.Keys, declared.First(p => p.Name == "CollectFrom").Kind);

            // The closed set, so the editor draws a dropdown rather than a box nobody can spell into.
            Assert.Equal(CollectTaskHandler.FORMATS_SOURCE, declared.First(p => p.Name == "CollectFormat").Source);
            Assert.Equal(TaskParameterKind.Choice, declared.First(p => p.Name == "CollectFormat").Kind);

            // A Toggle, so "include empty" is a checkbox rather than a word to remember.
            Assert.Equal(TaskParameterKind.Toggle, declared.First(p => p.Name == "CollectIncludeEmpty").Kind);

            // A Reference the manager can resolve, so a typo is refused on save rather than at 07:00.
            Assert.Equal("notifyTargets", declared.First(p => p.Name == "CollectNotify").Source);

            foreach (TaskParameter parameter in declared)
                Assert.False(string.IsNullOrWhiteSpace(parameter.Description), $"{parameter.Name} has no description");
        }

        [Fact]
        public void Every_shipped_format_is_one_the_handler_implements()
        {
            // ⚠️ The config decides what is OFFERED and what validation ACCEPTS; only the handler knows what
            // WORKS. A set that drifts from the code hands the owner a value that saves and then fails.
            IDictionary<string, IList<string>> sets = RoutineValues.Defaults();

            Assert.Equal(new[] { "sections", "table", "json" }, sets["collectformats"]);

            foreach (string format in sets["collectformats"])
            {
                Configuration tape = Tape("A", "1", "CollectFrom", "A", "CollectFormat", format);

                Assert.True(Handler.ExecuteTask("Collect Into", tape), $"format [{format}] was refused");

                Assert.NotEmpty(Value(tape, "Collected"));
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
    }
}