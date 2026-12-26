using ES.Engine.Service;
using Fe.Proto.Config;
using System.Collections.Generic;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The file tools' two load-bearing rules: an edit must be specific, and a read must say where it
    /// stopped. Both are pure functions so they are pinned without a filesystem — the interesting cases
    /// (two matches, none, an indentation slip) are exactly the ones a fixture would have to be built to
    /// provoke, and a rule that only holds when a fixture exists is not pinned.
    /// </summary>
    public class EngineFilesTests
    {
        private const string File = "src/Thing.cs";

        // ---- the edit rule: exactly once, or nothing -------------------------------------------

        [Fact]
        public void A_single_exact_match_is_replaced()
        {
            string content = "line one\nline two\nline three\n";

            Assert.True(EngineFiles.ApplyPatch(content, "line two", "line 2", false, out string patched, out string error));
            Assert.Equal("line one\nline 2\nline three\n", patched);
            Assert.Empty(error);
        }

        [Fact]
        public void Text_that_is_not_in_the_file_changes_nothing()
        {
            string content = "alpha\nbeta\n";

            Assert.False(EngineFiles.ApplyPatch(content, "gamma", "delta", false, out string patched, out string error));
            Assert.Equal(content, patched);
            Assert.Contains("not in the file", error);
        }

        [Fact]
        public void Text_that_appears_twice_is_refused_rather_than_guessed()
        {
            // The one that matters: changing the wrong occurrence is invisible until something breaks.
            string content = "return 1;\nreturn 1;\n";

            Assert.False(EngineFiles.ApplyPatch(content, "return 1;", "return 2;", false, out string patched, out string error));
            Assert.Equal(content, patched);
            Assert.Contains("2 times", error);
        }

        [Fact]
        public void Replace_all_is_the_caller_saying_it_meant_every_occurrence()
        {
            string content = "return 1;\nreturn 1;\n";

            Assert.True(EngineFiles.ApplyPatch(content, "return 1;", "return 2;", true, out string patched, out string error));
            Assert.Equal("return 2;\nreturn 2;\n", patched);
        }

        [Fact]
        public void An_empty_search_text_is_refused()
        {
            Assert.False(EngineFiles.ApplyPatch("x", string.Empty, "y", false, out string patched, out string error));
            Assert.Equal("x", patched);
        }

        [Fact]
        public void Indentation_that_does_not_match_is_retried_trimmed()
        {
            // A model re-typing an indented block gets the indentation wrong far more often than the code.
            string content = "class A\n{\n        void Go()\n    {\n    }\n}\n";

            Assert.True(EngineFiles.ApplyPatch(content,
                "void Go()\n{\n}",                       // no indentation at all
                "        void Go()\n        {\n            Run();\n        }",
                false, out string patched, out string error));

            Assert.Contains("Run();", patched);
            Assert.Contains("class A", patched);
        }

        [Fact]
        public void A_trimmed_match_that_is_ambiguous_is_still_refused()
        {
            // Indented in the file, unindented in the search text, so the exact match finds nothing and
            // the trimmed retry is the one that has to refuse: two methods, one shape.
            string content = "void Go()\n    {\n    }\n\nvoid Go()\n    {\n    }\n";

            Assert.False(EngineFiles.ApplyPatch(content, "void Go()\n{\n}", "void Stop()\n{\n}", false,
                out string patched, out string error));

            Assert.Equal(content, patched);
            Assert.Contains("specific enough", error);
        }

        [Fact]
        public void A_patch_can_remove_text_entirely()
        {
            string content = "keep\ndrop me\nkeep\n";

            Assert.True(EngineFiles.ApplyPatch(content, "drop me\n", string.Empty, false, out string patched, out string error));
            Assert.Equal("keep\nkeep\n", patched);
        }

        // ---- the read rule: numbered, paged, and honest about the total -------------------------

        [Fact]
        public void A_read_is_numbered_and_says_where_to_continue()
        {
            string[] lines = { "alpha", "beta", "gamma", "delta", "epsilon" };

            string output = EngineFiles.FormatLines(lines, 2, 2, File);

            Assert.Contains("2|beta", output);
            Assert.Contains("3|gamma", output);
            Assert.DoesNotContain("1|alpha", output);
            Assert.Contains("lines 2-3 of 5", output);
            Assert.Contains("offset=4", output);
        }

        [Fact]
        public void A_read_that_reaches_the_end_says_so_without_offering_more()
        {
            string[] lines = { "alpha", "beta" };

            string output = EngineFiles.FormatLines(lines, 1, 100, File);

            Assert.Contains("lines 1-2 of 2", output);
            Assert.DoesNotContain("continue with", output);
        }

        [Fact]
        public void A_read_past_the_end_does_not_invent_lines()
        {
            string[] lines = { "alpha", "beta" };

            string output = EngineFiles.FormatLines(lines, 99, 10, File);

            Assert.Contains("lines 2-2 of 2", output);
        }

        [Fact]
        public void An_empty_file_reads_as_empty_rather_than_as_zero_lines_of_something()
        {
            Assert.Contains("the file is empty", EngineFiles.FormatLines(new string[0], 1, 100, File));
        }

        // ---- write_file content guard ------------------------------------------------------------

        [Fact]
        public void Write_file_refuses_a_missing_content_parameter()
        {
            Configuration inputs = new Configuration();
            inputs.Pairs.Add(new ConfigPair() { Key = "path", Value = "/tmp/note.md" });

            Assert.False(EngineFiles.TryReadWriteContent(inputs, out string content, out string error));
            Assert.Contains("'content' is required", error);
            Assert.Equal(string.Empty, content);
        }

        [Fact]
        public void Write_file_refuses_empty_content_rather_than_creating_a_zero_byte_file()
        {
            Configuration inputs = new Configuration();
            inputs.Pairs.Add(new ConfigPair() { Key = "content", Value = string.Empty });

            Assert.False(EngineFiles.TryReadWriteContent(inputs, out string content, out string error));
            Assert.Contains("'content' is required", error);
            Assert.Equal(string.Empty, content);
        }

        [Fact]
        public void Write_file_accepts_real_content()
        {
            Configuration inputs = new Configuration();
            inputs.Pairs.Add(new ConfigPair() { Key = "content", Value = "hello\n" });

            Assert.True(EngineFiles.TryReadWriteContent(inputs, out string content, out string error));
            Assert.Equal("hello\n", content);
            Assert.Equal(string.Empty, error);
        }

        // ---- the search glob ---------------------------------------------------------------------

        [Theory]
        [InlineData("Thing.cs", "*.cs", true)]
        [InlineData("Thing.txt", "*.cs", false)]
        [InlineData("EngineFilesTests.cs", "*Test*", true)]
        [InlineData("enginefilestests.cs", "*Test*", true)]
        [InlineData("notes.md", "*.md", true)]
        [InlineData("notes.md", "", true)]
        public void A_glob_matches_what_people_actually_type(string name, string glob, bool expected)
        {
            Assert.Equal(expected, string.IsNullOrWhiteSpace(glob) || EngineFiles.MatchGlob(name, glob));
        }

        // ---- the table the console and the model both read ---------------------------------------

        [Fact]
        public void The_file_tools_are_in_the_table_and_the_grants_are_not()
        {
            Dictionary<string, AgentWorkerThread.ToolBinding> local = AgentWorkerThread.LocalToolBindings(true, true);

            Assert.True(local.ContainsKey("read_file"));
            Assert.True(local.ContainsKey("search_files"));
            Assert.True(local.ContainsKey("write_file"));
            Assert.True(local.ContainsKey("patch"));

            // The grants are two checkboxes over four tools, not tools a model can call.
            Assert.False(local.ContainsKey(EngineFiles.READ_GRANT));
            Assert.False(local.ContainsKey(EngineFiles.EDIT_GRANT));
        }

        [Fact]
        public void What_changed_is_described_with_both_sides()
        {
            string description = EngineFiles.Describe("a\nb\nc\n", "a\nB\nc\n");

            Assert.Contains("- b", description);
            Assert.Contains("+ B", description);
        }
    }
}
