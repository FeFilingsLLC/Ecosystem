using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Fe.Core;
using Fe.Proto.Config;
using EPR = ES.Proto.Routine;

namespace ES.Routine.Manager
{
    /// <summary>
    /// The HTTP/JSON front door for the routine manager.
    ///
    /// gRPC stays the manager's own interface — the console and the other harness services use it. This exists
    /// because the callers that need to drive routines are web applications and agents, and calling gRPC from
    /// PHP or from a Python skill script is a poor use of an afternoon.
    ///
    /// It used to be deliberately narrow — trigger and health, one verb — because an unauthenticated endpoint
    /// that can start agent work is not something to leave lying around. It is now a MANAGED surface, because an
    /// agent has to be able to author a routine, and it is scoped by KEY rather than narrowed by route
    /// (see <see cref="RoutineKeys"/>): the trigger key fires, the authoring key reads and writes drafts, the
    /// owner key enables. A key that is not configured disables its verbs.
    ///
    /// It does NOT start unless at least one key is configured.
    /// </summary>
    internal class HttpTriggerListener
    {
        #region Constants

        public const string PORT_KEY = "ROUTINEHTTPPORT";

        public const int DEFAULT_PORT = 59798;

        private const int MAX_BODY_BYTES = 256 * 1024;

        #endregion

        #region Members

        private HttpListener _listener;
        private readonly ESRoutineImpl _routines;
        private readonly RoutineKeys _keys;
        private readonly int _port;

        #endregion

        #region Construction

        public HttpTriggerListener(ESRoutineImpl routines, RoutineKeys keys, int port)
        {
            _routines = routines;
            _keys = keys;
            _port = port;
        }

        /// <summary>
        /// Read the trigger key, or null when there is none — in which case the caller must not start the
        /// listener at all. Kept for the start-up path that predates the other two scopes.
        /// </summary>
        public static string ResolveKey() => RoutineKeys.Resolve().Trigger;

        #endregion

        #region Lifecycle

        /// <summary>
        /// Start listening. Returns false and says why when it cannot, rather than throwing: a manager that
        /// cannot offer HTTP triggers should still run its schedules.
        /// </summary>
        public bool Start()
        {
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://*:{_port}/");
                _listener.Start();

                Task.Run(() => AcceptLoop());

                Logging.Info($"Routine HTTP endpoint listening on port {_port} — "
                             + "POST /trigger/{id}, GET /catalogue|/routines|/groups|/runs, "
                             + "POST /routines (drafts), POST /routines/{id}/groups, "
                             + "POST /routines/{id}/enable|disable (owner key)");

                return true;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to start the routine trigger HTTP endpoint on port {_port}", exc);

                return false;
            }
        }

        public void Stop()
        {
            try
            {
                _listener?.Stop();
                _listener?.Close();
            }
            catch (Exception exc)
            {
                Logging.Warn("Failed to stop the routine trigger HTTP endpoint", exc);
            }
        }

        #endregion

        #region Handling

        private async Task AcceptLoop()
        {
            while (_listener != null && _listener.IsListening)
            {
                HttpListenerContext context;

                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception)
                {
                    // The listener was stopped, or it failed. Either way there is nothing to answer.
                    return;
                }

                // Handled off the accept loop so one slow caller cannot block the next.
                _ = Task.Run(() => Handle(context));
            }
        }

        private void Handle(HttpListenerContext context)
        {
            try
            {
                string path = context.Request.Url?.AbsolutePath?.TrimEnd('/') ?? string.Empty;
                string method = (context.Request.HttpMethod ?? string.Empty).ToUpperInvariant();

                if (string.Equals(path, "/health", StringComparison.OrdinalIgnoreCase))
                {
                    Write(context, 200, new Dictionary<string, object> { { "ok", true } });

                    return;
                }

                RoutineKeys.Scope scope = _keys.ScopeOf(context.Request.Headers["X-Routine-Key"]);

                if (scope == RoutineKeys.Scope.None)
                {
                    // One message for a wrong key and a missing one: a caller has no business learning which.
                    Logging.Error($"Rejected a routine HTTP call from {Caller(context.Request)}: bad or missing key");

                    Write(context, 401, new Dictionary<string, object>
                    {
                        { "error", "A valid X-Routine-Key header is required" }
                    });

                    return;
                }

                if (method == "GET")
                {
                    HandleGet(context, path, scope);

                    return;
                }

                if (method == "POST")
                {
                    HandlePost(context, path, scope);

                    return;
                }

                if (method == "DELETE")
                {
                    HandleDelete(context, path, scope);

                    return;
                }

                Write(context, 405,
                      new Dictionary<string, object>
                      {
                          { "error", $"{method} is not allowed on this endpoint." },
                          { "expected", Describe() }
                      },
                      new Dictionary<string, string> { { "Allow", "GET, POST, DELETE" } });
            }
            catch (Exception exc)
            {
                // ⚠️ A caller that has already gone is not a fault of the endpoint: a timeout, a cancelled
                // health check, or a bodyless POST whose 411 tore the connection down under us. The work, if
                // any, is unaffected and recorded — so this is a note, not an error. A real fault is still an
                // error, which is what the else is for.
                if (exc is ObjectDisposedException || exc is HttpListenerException || exc is IOException
                    || exc is OperationCanceledException)
                {
                    Logging.Warn($"A routine caller went away before the answer could be written: {exc.Message}");

                    return;
                }

                Logging.Error("Failed to handle a routine HTTP call", exc);

                try
                {
                    Write(context, 500, new Dictionary<string, object> { { "error", exc.Message } });
                }
                catch (Exception)
                {
                    // The caller is gone; nothing left to do.
                }
            }
        }

        static string Describe() =>
            "GET /health | GET /catalogue | GET /routines | GET /groups | GET /routines/{id} | "
            + "GET /routines/{id}/runs | POST /trigger/{id} (trigger key) | POST /routines?dryRun=1 (authoring key) | "
            + "POST /routines/{id}/groups (file a routine under groups) | DELETE /routines/{id}/groups | "
            + "POST /routines/{id}/enable|disable (owner key) | DELETE /routines/{id} (draft: authoring, live: owner)";

        #endregion

        #region GET

        private void HandleGet(HttpListenerContext context, string path, RoutineKeys.Scope scope)
        {
            if (scope < RoutineKeys.Scope.Authoring)
            {
                Deny(context, scope, "read");

                return;
            }

            if (string.Equals(path, "/catalogue", StringComparison.OrdinalIgnoreCase))
            {
                Write(context, 200, RoutineJson.Catalogue(_routines));

                return;
            }

            if (string.Equals(path, "/routines", StringComparison.OrdinalIgnoreCase))
            {
                Write(context, 200, RoutineJson.RoutineList(_routines));

                return;
            }

            // The group names the manager files routines under. Readable with the same key as /routines:
            // knowing that two routines belong together is not a privilege, and a caller that could not read
            // the grouping could not tell what it was filing.
            if (string.Equals(path, "/groups", StringComparison.OrdinalIgnoreCase))
            {
                Write(context, 200, new Dictionary<string, object>
                {
                    { "groups", RoutineJson.Groups(_routines) },
                    { "howto", "POST /routines/{id}/groups with {\"groups\":[\"name\"]} to file a routine, and "
                              + "DELETE /routines/{id}/groups to take it out again. A group exists while it has "
                              + "a member and goes when the last one leaves." }
                });

                return;
            }

            if (path.StartsWith("/routines/", StringComparison.OrdinalIgnoreCase))
            {
                string rest = Uri.UnescapeDataString(path.Substring("/routines/".Length));

                if (rest.EndsWith("/runs", StringComparison.OrdinalIgnoreCase))
                {
                    string id = rest.Substring(0, rest.Length - "/runs".Length);
                    int limit = IntParam(context, "limit", 20);

                    Write(context, 200, RoutineJson.Runs(_routines, id, limit));

                    return;
                }

                IDictionary<string, object> detail = RoutineJson.Routine(_routines, rest);

                if (detail == null)
                {
                    Write(context, 404, new Dictionary<string, object>
                    {
                        { "error", $"There is no routine [{rest}]." },
                        { "fix", "GET /routines lists what exists." }
                    });

                    return;
                }

                Write(context, 200, detail);

                return;
            }

            Write(context, 404, new Dictionary<string, object>
            {
                { "error", $"There is nothing at [{path}]." }, { "expected", Describe() }
            });
        }

        #endregion

        #region POST

        private void HandlePost(HttpListenerContext context, string path, RoutineKeys.Scope scope)
        {
            // ⚠️ A POST needs a body FRAMING — a Content-Length or a chunked Transfer-Encoding — and the HTTP
            // layer answers one that has neither with a bare `411 Length Required`, on its own, while still
            // handing the request to this handler. So a bodyless POST (`curl -X POST` with no data) USED TO
            // TRIGGER THE ROUTINE and tell the caller that the call had failed. Asked here, before any work,
            // so that whatever the caller is told and whatever the endpoint does cannot disagree.
            if (!IsFramed(context.Request))
            {
                Logging.Error($"Refused a POST from {Caller(context.Request)}: no body length");

                Write(context, 411, new Dictionary<string, object>
                {
                    { "error", "This POST carried no body length, so it was not read and nothing happened." },
                    { "fix", "Send a body. Content-Length: 0 is fine, and the shortest way to do that with "
                             + "curl is -d '' — a call that needs no input still needs a length, including "
                             + "/enable, /disable and DELETE." }
                });

                return;
            }

            if (path.StartsWith("/trigger/", StringComparison.OrdinalIgnoreCase) && path.Length > "/trigger/".Length)
            {
                if (scope < RoutineKeys.Scope.Trigger)
                {
                    Deny(context, scope, "trigger");

                    return;
                }

                HandleTrigger(context, Uri.UnescapeDataString(path.Substring("/trigger/".Length)));

                return;
            }

            if (string.Equals(path, "/routines", StringComparison.OrdinalIgnoreCase))
            {
                if (scope < RoutineKeys.Scope.Authoring)
                {
                    Deny(context, scope, "author");

                    return;
                }

                HandleSave(context, scope);

                return;
            }

            if (path.StartsWith("/routines/", StringComparison.OrdinalIgnoreCase))
            {
                string rest = Uri.UnescapeDataString(path.Substring("/routines/".Length));

                // ⚠️ POST /routines/{id}/groups — file a routine under the groups named in the body. This
                // branch belongs HERE: it used to sit in HandleGet, so a POST fell through to the 404 and the
                // documented filing endpoint never filed, while a GET to the same path with a body DID mutate
                // membership. A read verb must not write, and a write verb must not 404.
                if (rest.EndsWith("/groups", StringComparison.OrdinalIgnoreCase))
                {
                    if (scope < RoutineKeys.Scope.Authoring)
                    {
                        Deny(context, scope, "author");

                        return;
                    }

                    HandleSetGroups(context, rest.Substring(0, rest.Length - "/groups".Length), false, scope);

                    return;
                }

                bool enable = rest.EndsWith("/enable", StringComparison.OrdinalIgnoreCase);
                bool disable = rest.EndsWith("/disable", StringComparison.OrdinalIgnoreCase);

                if (enable || disable)
                {
                    // The owner's three verbs. An authoring key cannot schedule work, ever.
                    if (scope < RoutineKeys.Scope.Owner)
                    {
                        Deny(context, scope, enable ? "enable" : "disable");

                        return;
                    }

                    string id = rest.Substring(0, rest.Length - (enable ? "/enable" : "/disable").Length);

                    RoutineWriter.Reply reply = RoutineWriter.SetEnabled(_routines, id, enable);

                    Write(context, reply.Status, reply.Body);

                    return;
                }
            }

            Write(context, 404, new Dictionary<string, object>
            {
                { "error", $"There is nothing at [{path}]." }, { "expected", Describe() }
            });
        }

        /// <summary>Start a run. The payload is the same flat object the callers have always sent.</summary>
        private void HandleTrigger(HttpListenerContext context, string routineId)
        {
            Configuration payload = new Configuration();
            string dedupe = context.Request.QueryString["dedupe"] ?? context.Request.Headers["X-Dedupe-Key"];
            string bodyError = null;

            if (!TryReadPayload(context, out payload, ref dedupe, out bodyError))
            {
                Write(context, 400, new Dictionary<string, object> { { "error", bodyError } });

                return;
            }

            EPR.TriggerRoutineRequest request = new EPR.TriggerRoutineRequest
            {
                Clientid = new Fe.Proto.Clients.ClientId() { Id = "http-trigger" },
                Timestamp = Proto.Utilities.Now(),
                Routineid = routineId,
                Payload = payload,
                Dedupekey = dedupe ?? string.Empty
            };

            EPR.TriggerRoutineReply reply = _routines.TriggerRoutine(request, null).GetAwaiter().GetResult();

            if (reply?.Status == null || !reply.Status.Success)
            {
                string message = reply?.Status == null
                    ? "The trigger returned nothing"
                    : string.Join("; ", reply.Status.Messages);

                Write(context, 400, new Dictionary<string, object> { { "error", message } });

                return;
            }

            Write(context, 200, new Dictionary<string, object>
            {
                { "success", true },
                { "routine", routineId },
                { "runid", reply.Runid },
                { "duplicate", reply.Duplicate },
                { "message", reply.Duplicate
                    ? "Already triggered with that dedupe key. This is the run it returned; nothing new started."
                    : $"Queued a run of [{routineId}]." }
            });
        }

        /// <summary>
        /// Create or update a routine from a SPEC, or (with dryRun) compile it and report without writing.
        /// </summary>
        private void HandleSave(HttpListenerContext context, RoutineKeys.Scope scope)
        {
            string body;

            try
            {
                using (StreamReader reader = new StreamReader(context.Request.InputStream,
                                                              context.Request.ContentEncoding ?? Encoding.UTF8))
                {
                    body = reader.ReadToEnd();
                }
            }
            catch (Exception exc)
            {
                Write(context, 400, new Dictionary<string, object> { { "error", $"Could not read the body: {exc.Message}" } });

                return;
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                Write(context, 400, new Dictionary<string, object> { { "error", "The body is empty; a spec is required." } });

                return;
            }

            if (body.Length > MAX_BODY_BYTES)
            {
                Write(context, 400, new Dictionary<string, object> { { "error", $"The spec is larger than {MAX_BODY_BYTES} bytes" } });

                return;
            }

            bool dryRun = string.Equals(context.Request.QueryString["dryRun"], "1", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(context.Request.QueryString["dryRun"], "true", StringComparison.OrdinalIgnoreCase);

            // Who wrote it, for the record. The header is the caller's own claim — it is AUDIT, never
            // authorisation (that is the key's scope), so a caller that names nobody is recorded as the key it
            // used rather than as "unknown", which would hide which credential made the routine.
            string author = context.Request.Headers["X-Routine-Author"];

            if (string.IsNullOrWhiteSpace(author))
                author = scope == RoutineKeys.Scope.Owner ? "owner" : "authoring-key";

            RoutineWriter.Reply reply = RoutineWriter.Save(_routines, body, dryRun, author,
                                                          scope >= RoutineKeys.Scope.Owner);

            Write(context, reply.Status, reply.Body);
        }

        #endregion

        #region DELETE

        private void HandleDelete(HttpListenerContext context, string path, RoutineKeys.Scope scope)
        {
            if (!path.StartsWith("/routines/", StringComparison.OrdinalIgnoreCase) || path.Length <= "/routines/".Length)
            {
                Write(context, 404, new Dictionary<string, object>
                {
                    { "error", $"There is nothing at [{path}]." }, { "expected", Describe() }
                });

                return;
            }

            string rest = Uri.UnescapeDataString(path.Substring("/routines/".Length));
            string routineId = rest;

            // DELETE /routines/{id}/groups — take the routine out of the groups named in the body.
            if (rest.EndsWith("/groups", StringComparison.OrdinalIgnoreCase))
            {
                if (scope < RoutineKeys.Scope.Authoring)
                {
                    Deny(context, scope, "author");

                    return;
                }

                routineId = rest.Substring(0, rest.Length - "/groups".Length);

                RoutineWriter.Reply reply = RoutineWriter.SetGroup(_routines, routineId,
                                                                   GroupNames(context), true,
                                                                   scope >= RoutineKeys.Scope.Owner);

                Write(context, reply.Status, reply.Body);

                return;
            }

            RoutineWriter.Reply routine = RoutineWriter.Delete(_routines, routineId, scope >= RoutineKeys.Scope.Owner);

            Write(context, routine.Status, routine.Body);
        }

        #endregion

        /// <summary>
        /// File a routine under the groups named in the body, or take it out of them. The body is the same
        /// shape either way — { "groups": ["nightly", "estate"] } — because the two verbs differ in what they
        /// DO to a name, not in how a name is written.
        /// </summary>
        private void HandleSetGroups(HttpListenerContext context, string routineId, bool remove, RoutineKeys.Scope scope)
        {
            string body;

            try
            {
                using (StreamReader reader = new StreamReader(context.Request.InputStream,
                                                              context.Request.ContentEncoding ?? Encoding.UTF8))
                {
                    body = reader.ReadToEnd();
                }
            }
            catch (Exception exc)
            {
                Write(context, 400, new Dictionary<string, object> { { "error", $"Could not read the body: {exc.Message}" } });

                return;
            }

            RoutineWriter.Reply reply = RoutineWriter.SetGroup(_routines, routineId, GroupNames(body), remove,
                                                               scope >= RoutineKeys.Scope.Owner);

            Write(context, reply.Status, reply.Body);
        }

        /// <summary>
        /// The group names a DELETE body carries. A DELETE with no body is allowed and means "take it out of
        /// every group" — the HttpListener answers a bodiless DELETE with no framing, and a caller emptying a
        /// routine must not have to invent a JSON body to say so.
        /// </summary>
        private IList<string> GroupNames(HttpListenerContext context)
        {
            string body;

            try
            {
                using (StreamReader reader = new StreamReader(context.Request.InputStream,
                                                              context.Request.ContentEncoding ?? Encoding.UTF8))
                {
                    body = reader.ReadToEnd();
                }
            }
            catch (Exception)
            {
                return new List<string>();
            }

            return string.IsNullOrWhiteSpace(body) ? AllGroups() : GroupNames(body);
        }

        /// <summary>
        /// Every group the manager knows, for a caller that means "ungroup this routine" and did not want to
        /// name them. Empty when the manager cannot be asked, which leaves the call a no-op rather than a crash.
        /// </summary>
        private IList<string> AllGroups()
        {
            List<string> names = new List<string>();

            try
            {
                EPR.GroupListReply reply = _routines.ListGroups(
                    new EPR.GroupListRequest
                    {
                        Clientid = new Fe.Proto.Clients.ClientId { Id = "http" },
                        Timestamp = RoutineJson.Stamp()
                    }, null).GetAwaiter().GetResult();

                if (reply?.Groups != null)
                    foreach (EPR.RoutineGroup group in reply.Groups)
                        names.Add(group.Groupname);
            }
            catch (Exception)
            {
                // The manager could not answer; the caller is told nothing changed rather than that it did.
            }

            return names;
        }

        /// <summary>
        /// The group names out of a JSON body: { "groups": ["a", "b"] }.
        ///
        /// ⚠️ A body that is not that shape is an EMPTY list, not a guessed one. A caller that posted the wrong
        /// thing gets "nothing was filed" back and can read it; a caller whose body was silently interpreted
        /// would have a routine filed somewhere it never asked to be.
        /// </summary>
        private static IList<string> GroupNames(string body)
        {
            List<string> names = new List<string>();

            if (string.IsNullOrWhiteSpace(body))
                return names;

            try
            {
                using (JsonDocument document = JsonDocument.Parse(body))
                {
                    if (document.RootElement.ValueKind != JsonValueKind.Object
                        || !document.RootElement.TryGetProperty("groups", out JsonElement groups))
                        return names;

                    if (groups.ValueKind == JsonValueKind.String)
                    {
                        string one = (groups.GetString() ?? string.Empty).Trim();

                        if (one.Length > 0)
                            names.Add(one);

                        return names;
                    }

                    if (groups.ValueKind != JsonValueKind.Array)
                        return names;

                    foreach (JsonElement element in groups.EnumerateArray())
                    {
                        string name = (element.ValueKind == JsonValueKind.String ? element.GetString() : null) ?? string.Empty;

                        if (name.Trim().Length > 0)
                            names.Add(name.Trim());
                    }
                }
            }
            catch (JsonException)
            {
                // Not JSON: nothing is filed, and the reply says what the routine is now in.
            }

            return names;
        }

        #region Helpers

        static void Deny(HttpListenerContext context, RoutineKeys.Scope scope, string verb)
        {
            Logging.Error($"Refused [{verb}] from {Caller(context.Request)}: key scope is {scope}");

            Write(context, 403, new Dictionary<string, object>
            {
                { "error", $"This key may not {verb}." },
                { "scope", scope.ToString().ToLowerInvariant() },
                { "expected", "The authoring key reads and writes drafts; enabling, disabling, deleting a live "
                              + "routine and starting a run are the owner key's." }
            });
        }

        static int IntParam(HttpListenerContext context, string name, int fallback)
        {
            string raw = context.Request.QueryString[name];

            return int.TryParse(raw, out int value) && value > 0 ? value : fallback;
        }

        /// <summary>
        /// Whether the request carries a body framing, which a POST needs: a <c>Content-Length</c> (0 counts —
        /// that is how a caller says "this needs no input") or a chunked <c>Transfer-Encoding</c>.
        /// </summary>
        private static bool IsFramed(HttpListenerRequest request)
        {
            return !string.IsNullOrWhiteSpace(request.Headers["Content-Length"])
                   || !string.IsNullOrWhiteSpace(request.Headers["Transfer-Encoding"]);
        }

        /// <summary>
        /// The caller, for a log line — or a stand-in, because this must never be the thing that fails.
        ///
        /// ⚠️ <c>Request.RemoteEndPoint</c> THROWS a NullReferenceException from inside HttpListener's own
        /// <c>HttpConnection.get_RemoteEndPoint</c> once the connection has been torn down, and an unframed POST
        /// arrives in exactly that state: the HTTP layer answers it `411 Length Required` and disposes the
        /// connection before the handler gets to log anything about it.
        /// </summary>
        private static string Caller(HttpListenerRequest request)
        {
            try
            {
                return request?.RemoteEndPoint?.ToString() ?? "(an unknown caller)";
            }
            catch (Exception)
            {
                return "(a caller that had already gone)";
            }
        }

        /// <summary>
        /// The body becomes the payload. Either the whole object, or { "payload": {...}, "dedupe": "..." }.
        /// </summary>
        private static bool TryReadPayload(HttpListenerContext context, out Configuration payload, ref string dedupe, out string error)
        {
            payload = new Configuration();
            error = null;

            string body;

            try
            {
                using (var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding ?? Encoding.UTF8))
                    body = reader.ReadToEnd();
            }
            catch (Exception exc)
            {
                error = $"Could not read the body: {exc.Message}";

                return false;
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                // No body is a legitimate trigger of a routine that needs no input.
                return true;
            }

            if (body.Length > MAX_BODY_BYTES)
            {
                error = $"The payload is larger than {MAX_BODY_BYTES} bytes";

                return false;
            }

            try
            {
                using (JsonDocument document = JsonDocument.Parse(body))
                {
                    if (document.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        error = "The body must be a JSON object";

                        return false;
                    }

                    JsonElement source = document.RootElement;

                    if (document.RootElement.TryGetProperty("payload", out JsonElement nested)
                        && nested.ValueKind == JsonValueKind.Object)
                    {
                        source = nested;

                        if (string.IsNullOrWhiteSpace(dedupe)
                            && document.RootElement.TryGetProperty("dedupe", out JsonElement dedupeElement))
                        {
                            dedupe = dedupeElement.ToString();
                        }
                    }

                    foreach (JsonProperty property in source.EnumerateObject())
                    {
                        // Values are flattened to strings: the tape is a Configuration, and a step reads values
                        // by name. A nested object is kept as its JSON text rather than dropped.
                        string value = property.Value.ValueKind == JsonValueKind.String
                            ? property.Value.GetString()
                            : property.Value.GetRawText();

                        payload.Pairs.Add(new ConfigPair() { Key = property.Name, Value = value ?? string.Empty });
                    }
                }
            }
            catch (JsonException exc)
            {
                error = $"The body is not valid JSON: {exc.Message}";

                return false;
            }

            return true;
        }

        private static void Write(HttpListenerContext context, int status, IDictionary<string, object> body,
                                  IDictionary<string, string>? headers = null)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));

            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";

            // ⚠️ Headers go on BEFORE the content length, because setting that commits the response and late
            // headers are refused. `Allow` is the one that matters: an HTTP client reads it to learn what the
            // endpoint does accept, and a 405 without it is a dead end for anything but a human.
            if (headers != null)
            {
                foreach (KeyValuePair<string, string> header in headers)
                    context.Response.AddHeader(header.Key, header.Value);
            }

            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes, 0, bytes.Length);
            context.Response.OutputStream.Close();
        }

        #endregion
    }
}
