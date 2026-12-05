using ES.Routine.TaskHandlers.NotifyTask;
using Fe.Proto.Config;
using Xunit;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// The mail transport's rules.
    ///
    /// ⚠️ A routine's report has a first line the author chose, so the subject rule is what stops a mailbox
    /// full of identically-titled messages. The send itself is proven live; these are the rules that make the
    /// message readable.
    /// </summary>
    [Collection("routine")]
    public class NotifyMailTransportTests
    {
        // ---- the subject rule ---------------------------------------------------

        [Fact]
        public void The_first_line_becomes_the_subject()
        {
            NotifyTaskHandler.SplitSubject("Knowledge Base verification - hosts\n\n## the front-door host\nALL GOOD",
                                           out string subject, out string body);

            Assert.Equal("Knowledge Base verification - hosts", subject);
            Assert.StartsWith("## the front-door host", body);
        }

        [Fact]
        public void A_one_line_message_is_all_subject_and_an_empty_body()
        {
            NotifyTaskHandler.SplitSubject("Only one line", out string subject, out string body);

            Assert.Equal("Only one line", subject);
            Assert.Equal(string.Empty, body);
        }

        [Fact]
        public void An_empty_message_still_gets_a_subject()
        {
            // A message that is not there should not produce a mail with no subject at all — that is the shape
            // a spam filter is looking for.
            NotifyTaskHandler.SplitSubject("", out string subject, out string body);

            Assert.Equal("FeFilings routine", subject);
            Assert.Equal(string.Empty, body);
        }

        [Fact]
        public void A_very_long_first_line_is_capped()
        {
            NotifyTaskHandler.SplitSubject(new string('x', 400) + "\nbody", out string subject, out _);

            Assert.Equal(150, subject.Length);
        }

        [Fact]
        public void Carriage_returns_do_not_sneak_into_the_subject()
        {
            // ⚠️ A subject with a raw CR or LF in it is a header injection: the mail server refuses it, or worse
            // the rest of the message becomes headers.
            NotifyTaskHandler.SplitSubject("A routine report\r\n\r\n## Box\r\nOK", out string subject, out string body);

            Assert.Equal("A routine report", subject);
            Assert.DoesNotContain("\r", subject);
            Assert.DoesNotContain("\n", subject);
            Assert.StartsWith("## Box", body);
        }

        [Fact]
        public void Leading_blank_lines_are_skipped()
        {
            NotifyTaskHandler.SplitSubject("\n\n\nDigest header\nbody", out string subject, out _);

            Assert.Equal("Digest header", subject);
        }

        // ---- the transport contract --------------------------------------------

        [Fact]
        public void An_unknown_target_is_refused_and_names_the_ones_that_exist()
        {
            // No config file in a test environment, so no targets: the refusal has to say that plainly rather
            // than pretend the send happened.
            NotifyTaskHandler handler = new NotifyTaskHandler();

            Configuration tape = new Configuration();
            tape.Pairs.Add(new ConfigPair() { Key = NotifyTaskHandler.TARGET_PARAM, Value = "Owner" });

            Assert.False(handler.ExecuteTask($"{NotifyTaskHandler.TASK_COMMAND_ID} {NotifyTaskHandler.SEND_CLI_ARG}", tape));
            Assert.Contains(tape.Pairs, p => p.Key == "RunMessage" && p.Value.Contains("Owner"));
        }
    }
}