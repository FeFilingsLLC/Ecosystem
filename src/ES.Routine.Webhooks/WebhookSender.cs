using System;
using System.Net.Http;
using System.Text;
using System.Threading;

namespace ES.Routine.Webhooks
{
    /// <summary>
    /// Posting to a webhook, in one place.
    ///
    /// Two handlers send through a webhook, and the JSON escaping and the failure handling
    /// were both wrong once already. A copy per handler is how a fixed bug comes back.
    ///
    /// Deliberately silent: it returns the reason and logs nothing, so a caller decides what
    /// to say — and so nothing here can put a webhook URL, which is the credential for that
    /// channel, into a log.
    /// </summary>
    public static class WebhookSender
    {
        #region Constants

        /// <summary>
        /// Discord refuses a message over 2000 characters, so a long agent answer is
        /// trimmed here where the reason is obvious, rather than becoming a 400 from the far
        /// end that reads like a webhook fault.
        /// </summary>
        public const int MAX_CONTENT_LENGTH = 1900;

        public const string TRUNCATION_MARKER = "\n… (truncated)";

        /// <summary>A webhook post is one small request; if it has not answered in this long
        /// it is not going to.</summary>
        const int TIMEOUT_SECONDS = 30;

        /// <summary>
        /// One client for the process. A new HttpClient per call keeps sockets in
        /// TIME_WAIT and eventually exhausts them; this is the reason to hoist it.
        /// </summary>
        static readonly HttpClient _client = new HttpClient() { Timeout = TimeSpan.FromSeconds(TIMEOUT_SECONDS) };

        #endregion

        #region Posting

        /// <summary>
        /// Send <paramref name="content"/> to <paramref name="webhookUrl"/>.
        /// </summary>
        /// <param name="reason">Why it failed, in words an operator can act on. Empty on success.</param>
        /// <returns>True only when the far end accepted it.</returns>
        public static bool Post(string webhookUrl, string content, out string reason)
        {
            reason = string.Empty;

            if (string.IsNullOrWhiteSpace(webhookUrl))
            {
                reason = "no webhook address";

                return false;
            }

            if (!IsPostableUrl(webhookUrl))
            {
                reason = "the webhook address is not an http(s) URL";

                return false;
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                reason = "there is nothing to send";

                return false;
            }

            try
            {
                string payload = content;

                if (payload.Length > MAX_CONTENT_LENGTH)
                    payload = payload.Substring(0, MAX_CONTENT_LENGTH - TRUNCATION_MARKER.Length) + TRUNCATION_MARKER;

                using (var request = new HttpRequestMessage(HttpMethod.Post, webhookUrl.Trim()))
                {
                    request.Content = new StringContent("{\"content\": " + JsonString(payload), new UTF8Encoding(false), "application/json");

                    using (var response = _client.SendAsync(request).GetAwaiter().GetResult())
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            reason = $"the webhook answered {(int)response.StatusCode} {response.ReasonPhrase}{ReadErrorBody(response)}";

                            return false;
                        }
                    }
                }

                return true;
            }
            catch (Exception exc)
            {
                reason = exc.Message;

                return false;
            }
        }

        /// <summary>The far end usually explains itself in the body; the status alone rarely
        /// says which of many reasons it was. Trimmed, because it can be long.</summary>
        static string ReadErrorBody(HttpResponseMessage response)
        {
            try
            {
                string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

                if (string.IsNullOrWhiteSpace(body))
                    return string.Empty;

                body = body.Length > 300 ? body.Substring(0, 300) + "…" : body;

                return $" — {body}";
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        /// <summary>
        /// A real http(s) URL. Cheap to check, and it stops a placeholder or a
        /// pasted-with-quotes value becoming a confusing failure.
        /// </summary>
        public static bool IsPostableUrl(string url)
        {
            return Uri.TryCreate((url ?? string.Empty).Trim(), UriKind.Absolute, out Uri parsed)
                   && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps);
        }

        /// <summary>
        /// A JSON string literal, escaped properly.
        ///
        /// Building a body by pasting a message between quotes corrupts ordinary text and
        /// breaks out of the string on a quote, a backslash or a line break — all three of
        /// which are routine in an agent's answer.
        /// </summary>
        public static string JsonString(string value)
        {
            StringBuilder builder = new StringBuilder((value?.Length ?? 0) + 16);

            builder.Append('"');

            foreach (char character in value ?? string.Empty)
            {
                switch (character)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\b': builder.Append("\\b"); break;
                    case '\f': builder.Append("\\f"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    default:
                        if (character < ' ')
                            builder.Append("\\u").Append(((int)character).ToString("x4"));
                        else
                            builder.Append(character);
                        break;
                }
            }

            builder.Append('"');

            return builder.ToString();
        }

        #endregion
    }
}