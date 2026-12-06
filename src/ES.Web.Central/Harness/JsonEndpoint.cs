using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ES.Central.Ui;

namespace ES.Web.Central.Harness
{
    /// <summary>A refusal from an HTTP+JSON service, carrying that service's own sentence.</summary>
    public sealed class ServiceRefusal : Exception
    {
        public int Status { get; }

        public ServiceRefusal(int status, string message) : base(message) => Status = status;
    }

    /// <summary>
    /// One token-authenticated HTTP+JSON endpoint, for the board and the knowledge base.
    ///
    /// Both are called SERVER-SIDE from the page: the console is the only thing holding a route to
    /// :59796 or :8711, so the browser never learns either address. This class is the one place that
    /// knows how to authenticate, and the token is read from disk by the secret's NAME and never
    /// leaves the object — nothing here puts it in a page, a log line or a notice.
    ///
    /// A row with no TokenSecret is spoken to without an Authorization header, which is how the KB
    /// (no auth by design) and the board (bearer) use the same plumbing.
    /// </summary>
    public sealed class JsonEndpoint : IDisposable
    {
        private static readonly JsonElement Empty = JsonDocument.Parse("{}").RootElement.Clone();

        private readonly HttpClient _http;

        public string Root { get; }

        private JsonEndpoint(string root, HttpClient http)
        {
            Root = root;
            _http = http;
        }

        public static JsonEndpoint Open(ConsoleService service, TimeSpan timeout, out string error)
        {
            error = null;

            if (service == null)
            {
                error = "no service is selected";
                return null;
            }

            var http = new HttpClient { Timeout = timeout };

            if (!string.IsNullOrWhiteSpace(service.TokenSecret))
            {
                string path = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".secrets", "harness", service.TokenSecret + ".token");

                if (!File.Exists(path))
                {
                    error = $"no token secret for [{service.Label}] — expected {path}";
                    http.Dispose();
                    return null;
                }

                http.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", File.ReadAllText(path).Trim());
            }

            return new JsonEndpoint($"http://{service.Host}:{service.Port}", http);
        }

        // ---------------------------------------------------------------- reads

        public async Task<JsonElement> GetAsync(string relative, params (string Name, string Value)[] headers)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Root + relative);
            Apply(request, headers);
            return await SendAsync(request, relative);
        }

        public async Task<string> GetTextAsync(string relative, params (string Name, string Value)[] headers)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Root + relative);
            Apply(request, headers);

            using HttpResponseMessage response = await _http.SendAsync(request);
            string payload = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
                throw new ServiceRefusal((int)response.StatusCode, Describe(response, payload, relative));

            return payload;
        }

        /// <summary>Raw bytes with the response's own type and filename — an attachment or an image.</summary>
        public async Task<(byte[] Bytes, string Mime, string Name)> GetFileAsync(string relative)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Root + relative);

            using HttpResponseMessage response = await _http.SendAsync(request);

            if (!response.IsSuccessStatusCode)
            {
                string payload = await response.Content.ReadAsStringAsync();
                throw new ServiceRefusal((int)response.StatusCode, Describe(response, payload, relative));
            }

            byte[] bytes = await response.Content.ReadAsByteArrayAsync();
            string mime = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            string name = response.Content.Headers.ContentDisposition?.FileNameStar
                          ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                          ?? Path.GetFileName(relative);

            return (bytes, mime, name);
        }

        // ---------------------------------------------------------------- writes

        public async Task<JsonElement> SendJsonAsync(HttpMethod method, string relative, object body,
                                                     params (string Name, string Value)[] headers)
        {
            using var request = new HttpRequestMessage(method, Root + relative);
            Apply(request, headers);

            // Content-Type is part of the board's CSRF guard, so it is stated rather than left to a default.
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

            return await SendAsync(request, relative);
        }

        public async Task<JsonElement> SendAsync(HttpMethod method, string relative, HttpContent content,
                                                 params (string Name, string Value)[] headers)
        {
            using var request = new HttpRequestMessage(method, Root + relative);
            Apply(request, headers);
            request.Content = content;

            return await SendAsync(request, relative);
        }

        private async Task<JsonElement> SendAsync(HttpRequestMessage request, string relative)
        {
            using HttpResponseMessage response = await _http.SendAsync(request);
            string payload = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
                throw new ServiceRefusal((int)response.StatusCode, Describe(response, payload, relative));

            if (string.IsNullOrWhiteSpace(payload))
                return Empty;

            try
            {
                using JsonDocument document = JsonDocument.Parse(payload);
                return document.RootElement.Clone();
            }
            catch (JsonException)
            {
                throw new ServiceRefusal(502,
                    $"{relative}: the service answered with something that is not JSON — {Truncate(payload)}");
            }
        }

        private static void Apply(HttpRequestMessage request, (string Name, string Value)[] headers)
        {
            if (headers == null) return;

            foreach ((string name, string value) in headers)
                if (value != null)
                    request.Headers.TryAddWithoutValidation(name, value);
        }

        /// <summary>Prefer the service's own refusal sentence over a bare status code.</summary>
        private static string Describe(HttpResponseMessage response, string payload, string what)
        {
            string detail = null;

            try
            {
                using JsonDocument document = JsonDocument.Parse(payload);

                if (document.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (string key in new[] { "error", "message", "detail" })
                        if (document.RootElement.TryGetProperty(key, out JsonElement value)
                            && value.ValueKind == JsonValueKind.String)
                        {
                            detail = value.GetString();
                            break;
                        }
            }
            catch (JsonException)
            {
                detail = Truncate(payload);
            }

            return string.IsNullOrWhiteSpace(detail)
                ? $"{what}: HTTP {(int)response.StatusCode} {response.ReasonPhrase}"
                : $"{what}: HTTP {(int)response.StatusCode} — {detail}";
        }

        private static string Truncate(string text) =>
            string.IsNullOrEmpty(text) ? string.Empty : (text.Length <= 200 ? text : text.Substring(0, 200) + "…");

        public void Dispose() => _http.Dispose();
    }
}
