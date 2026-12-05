using ES.Routine.Interfaces;
using ES.Routine.TaskHandlers.HttpTask;
using Fe.Proto.Config;
using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using Xunit;

namespace ES.Routine.UnitTests
{
    /// <summary>
    /// Http is a routine's way out to a service that is not one of the harness's own, and two things
    /// have to hold that a green happy-path test would never show:
    ///
    ///   1. <b>The target owns the origin.</b> A routine chooses a PATH. It may not choose a host —
    ///      otherwise this step is a way for a routine (or whatever wrote one) to reach anywhere the
    ///      engine can, and the estate's outbound boundary would be decoration.
    ///   2. <b>A failure says what the service said.</b> The status and the body land on the tape
    ///      whatever happens, and the run's message carries the service's own sentence — because a
    ///      routine nobody is watching that fails with a bare status is a mystery for a person to
    ///      solve later.
    ///
    /// The credential is pinned too: a target names the FILE its token lives in, and the token is read
    /// at call time and sent as a bearer header — never a routine parameter, which the console shows
    /// and routines.dat stores in the clear.
    /// </summary>
    [Collection("routine")]
    public class HttpTaskHandlerTests
    {
        // ---- tape helpers ----------------------------------------------------------------------

        static Configuration Tape(params string[] keysAndValues)
        {
            Configuration config = new Configuration();

            for (int i = 0; i + 1 < keysAndValues.Length; i += 2)
                config.Pairs.Add(new ConfigPair() { Key = keysAndValues[i], Value = keysAndValues[i + 1] });

            return config;
        }

        static string Value(Configuration config, string key)
        {
            ConfigPair pair = config.Pairs.FirstOrDefault(
                p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));

            return pair == null ? string.Empty : pair.Value;
        }

        static string Reason(Configuration config) => Value(config, HttpTaskHandler.RUN_MESSAGE_PARAM);

        /// <summary>A handler whose one target is `board`, pointing where the test says.</summary>
        static HttpTaskHandler Handler(string baseAddress, string headers = null, string tokenFile = null)
        {
            Configuration config = new Configuration();

            config.Pairs.Add(new ConfigPair() { Key = "Targets", Value = "board=" + baseAddress });

            if (headers != null)
                config.Pairs.Add(new ConfigPair() { Key = "TargetHeaders", Value = "board=" + headers });

            if (tokenFile != null)
                config.Pairs.Add(new ConfigPair() { Key = "TargetTokenFiles", Value = "board=" + tokenFile });

            HttpTaskHandler handler = new HttpTaskHandler();
            handler.LoadConfigText(config);

            return handler;
        }

        // ---- the refusals ----------------------------------------------------------------------

        [Fact]
        public void A_verb_the_handler_does_not_know_is_refused()
        {
            Configuration tape = Tape("HttpTarget", "board", "HttpPath", "/x");

            Assert.False(Handler("http://127.0.0.1:1").ExecuteTask("Http Publish", tape));
            Assert.Contains("Get", Reason(tape));
            Assert.Contains("Send", Reason(tape));
        }

        [Fact]
        public void A_target_that_is_not_configured_is_refused_and_the_known_ones_are_named()
        {
            Configuration tape = Tape("HttpTarget", "elsewhere", "HttpPath", "/x");

            Assert.False(Handler("http://127.0.0.1:1").ExecuteTask("Http Get", tape));
            Assert.Contains("no target named [elsewhere]", Reason(tape));
            Assert.Contains("board", Reason(tape));
        }

        [Fact]
        public void A_path_that_is_a_whole_url_is_refused_because_the_target_owns_the_origin()
        {
            Configuration tape = Tape("HttpTarget", "board", "HttpPath", "http://somewhere-else.example.com/steal");

            Assert.False(Handler("http://127.0.0.1:1").ExecuteTask("Http Get", tape));
            Assert.Contains("already names the host", Reason(tape));
        }

        [Fact]
        public void A_path_that_is_not_a_path_is_refused()
        {
            Configuration tape = Tape("HttpTarget", "board", "HttpPath", "boards/estate/cards");

            Assert.False(Handler("http://127.0.0.1:1").ExecuteTask("Http Get", tape));
            Assert.Contains("must start with '/'", Reason(tape));
        }

        [Fact]
        public void A_get_carrying_a_body_is_refused()
        {
            Configuration tape = Tape("HttpTarget", "board", "HttpPath", "/x", "HttpBody", "{\"a\":1}");

            Assert.False(Handler("http://127.0.0.1:1").ExecuteTask("Http Get", tape));
            Assert.Contains("Send", Reason(tape));
        }

        [Fact]
        public void A_timeout_beyond_the_ceiling_is_refused()
        {
            Configuration tape = Tape("HttpTarget", "board", "HttpPath", "/x", "HttpTimeoutSeconds", "100000");

            Assert.False(Handler("http://127.0.0.1:1").ExecuteTask("Http Get", tape));
            Assert.Contains("ceiling", Reason(tape));
        }

        [Fact]
        public void A_header_not_written_as_name_and_value_is_refused()
        {
            Configuration tape = Tape("HttpTarget", "board", "HttpPath", "/x", "HttpHeaders", "nonsense");

            Assert.False(Handler("http://127.0.0.1:1").ExecuteTask("Http Get", tape));
            Assert.Contains("Name: value", Reason(tape));
        }

        // ---- a real call against a real listener -----------------------------------------------

        static HttpListener StartListener(out string baseAddress)
        {
            Random random = new Random();

            for (int attempt = 0; attempt < 40; attempt++)
            {
                int port = random.Next(20000, 60000);
                HttpListener listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");

                try
                {
                    listener.Start();
                    baseAddress = $"http://127.0.0.1:{port}";

                    return listener;
                }
                catch (HttpListenerException)
                {
                    // taken — try another
                }
            }

            throw new InvalidOperationException("could not find a free port for the test listener");
        }

        /// <summary>Answer exactly one request, recording the headers it arrived with.</summary>
        static void AnswerOnce(HttpListener listener, int status, string body, Action<HttpListenerRequest> observe = null)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    HttpListenerContext context = listener.GetContext();

                    observe?.Invoke(context.Request);

                    byte[] bytes = Encoding.UTF8.GetBytes(body);

                    context.Response.StatusCode = status;
                    context.Response.ContentType = "application/json";
                    context.Response.ContentLength64 = bytes.Length;
                    context.Response.OutputStream.Write(bytes, 0, bytes.Length);
                    context.Response.OutputStream.Close();
                }
                catch
                {
                    // the test's own teardown can close this; nothing to report
                }
            });
        }

        [Fact]
        public void A_call_puts_the_body_and_the_status_on_the_tape()
        {
            HttpListener listener = StartListener(out string baseAddress);

            try
            {
                AnswerOnce(listener, 200, "{\"ok\":true}");

                Configuration tape = Tape("HttpTarget", "board", "HttpPath", "/boards/estate/cards");

                Assert.True(Handler(baseAddress).ExecuteTask("Http Get", tape));
                Assert.Equal("200", Value(tape, HttpTaskHandler.STATUS_PARAM));
                Assert.Equal("{\"ok\":true}", Value(tape, "HttpResponse"));
            }
            finally
            {
                listener.Stop();
            }
        }

        [Fact]
        public void A_status_the_step_does_not_accept_fails_it_and_the_reason_is_the_services_own_words()
        {
            HttpListener listener = StartListener(out string baseAddress);

            try
            {
                const string refusal = "{\"error\":\"column [Doing] still holds 2 card(s)\"}";
                AnswerOnce(listener, 409, refusal);

                Configuration tape = Tape("HttpTarget", "board", "HttpPath", "/columns/1/archive");
                tape.Pairs.Add(new ConfigPair() { Key = "HttpMethod", Value = "POST" });
                tape.Pairs.Add(new ConfigPair() { Key = "HttpBody", Value = "{}" });

                Assert.False(Handler(baseAddress).ExecuteTask("Http Send", tape));

                // the run's message carries the service's sentence, not a bare status…
                Assert.Contains("still holds 2 card(s)", Reason(tape));

                // …and the tape holds both the status and the body for whatever comes next
                Assert.Equal("409", Value(tape, HttpTaskHandler.STATUS_PARAM));
                Assert.Equal(refusal, Value(tape, "HttpResponse"));
            }
            finally
            {
                listener.Stop();
            }
        }

        [Fact]
        public void A_status_the_step_is_told_to_accept_does_not_fail_it()
        {
            HttpListener listener = StartListener(out string baseAddress);

            try
            {
                // 409 is a legitimate answer to "create a card that may already exist" — the step is
                // told so, so the run continues and a later step can decide what to do about it.
                AnswerOnce(listener, 409, "{\"error\":\"already there\"}");

                Configuration tape = Tape("HttpTarget", "board", "HttpPath", "/boards/estate/cards",
                                          "HttpAllowStatus", "409");

                Assert.True(Handler(baseAddress).ExecuteTask("Http Send", tape));
                Assert.Equal("409", Value(tape, HttpTaskHandler.STATUS_PARAM));
            }
            finally
            {
                listener.Stop();
            }
        }

        [Fact]
        public void A_targets_token_is_read_from_its_file_and_sent_as_a_bearer_header()
        {
            string tokenPath = Path.Combine(Path.GetTempPath(), $"http-handler-token-{Guid.NewGuid():N}");
            File.WriteAllText(tokenPath, "a-test-token\n");

            HttpListener listener = StartListener(out string baseAddress);
            string seen = null;

            try
            {
                AnswerOnce(listener, 200, "{}", request => seen = request.Headers["Authorization"]);

                Configuration tape = Tape("HttpTarget", "board", "HttpPath", "/x");

                Assert.True(Handler(baseAddress, null, tokenPath).ExecuteTask("Http Get", tape));

                // the trailing newline in the file is not part of the token
                Assert.Equal("Bearer a-test-token", seen);
            }
            finally
            {
                listener.Stop();
                File.Delete(tokenPath);
            }
        }

        [Fact]
        public void A_configured_target_header_is_sent_on_the_call()
        {
            HttpListener listener = StartListener(out string baseAddress);
            string seen = null;

            try
            {
                AnswerOnce(listener, 200, "{}", request => seen = request.Headers["X-Board-Request"]);

                Configuration tape = Tape("HttpTarget", "board", "HttpPath", "/x");

                Assert.True(Handler(baseAddress, "X-Board-Request: 1|X-Board-Actor: nightly").ExecuteTask("Http Get", tape));
                Assert.Equal("1", seen);
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}
