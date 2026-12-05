using ES.KB.Options;
using ES.Proto.Chat;
using ES.Proto.LLM;
using Fe.Proto.Clients;
using Grpc.Net.Client;

namespace ES.KB.Llm;

/// <summary>
/// The ask path, straight into the Ecosystem's LLMProxy over gRPC.
///
/// This replaces the Python tier shim (kb_ask_proxy.py — an Ollama-shaped HTTP shim
/// that walked EVO vLLM -> the KB host's CPU -> OpenRouter with a circuit breaker). It now
/// walks LLMProxy CONNECTIONS in preference order instead, which is why the ordering
/// is a setting and the model names are not: the proxy resolves the model from the
/// connection id and ignores whatever the caller names.
///
/// Ordering: the free the inference host Qwen3.8-27B first, then the OpenRouter models. Two
/// measured rules are preserved from the shim, because both were learned the hard way:
///
///   * a TIMEOUT must not open the circuit breaker. It means the tier is up but slow,
///     and the next question may well be answered by it — tripping the breaker on a
///     timeout is what once sent a legitimately answerable question to a second tier
///     that then timed out too, so /ask returned 502 for something the KB knows;
///   * a thinking model can return EMPTY content with a successful status. That is a
///     failure, not an answer, and it must move to the next tier rather than be
///     returned as a blank response.
///
/// Built the way ES.Web.Central builds its harness clients: own channel, 32 MB limits,
/// address from configuration.
/// </summary>
public sealed class LlmProxyAskClient(KbOptions options, KbAskSettings settings) : IDisposable
{
    private const int MaxMessageBytes = 32 * 1024 * 1024;

    // The endpoint is not fixed at construction any more: the proxy address and the connection ids are
    // editable at runtime (Options/KbAskSettings). The channel is rebuilt when the address changes, and only
    // then — a gRPC channel is a connection pool, not something to make per question.
    private readonly object _channelSync = new();
    private GrpcChannel? _channel;
    private string? _endpoint;

    private GrpcChannel Channel()
    {
        KbAskSettings.Snapshot current = settings.Current();
        string wanted = $"http://{current.Host}:{current.Port}";

        lock (_channelSync)
        {
            if (_channel != null && _endpoint == wanted) return _channel;

            _channel?.Dispose();

            _channel = GrpcChannel.ForAddress(wanted, new GrpcChannelOptions
            {
                MaxReceiveMessageSize = MaxMessageBytes,
                MaxSendMessageSize = MaxMessageBytes,
            });

            _endpoint = wanted;

            return _channel;
        }
    }

    private readonly ClientId _clientId = new() { Id = "ES.KB" };

    /// <summary>Per-tier "skip this one for a while" marks. In-process, like the shim's.</summary>
    private readonly Dictionary<string, DateTimeOffset> _breaker =
        new(StringComparer.Ordinal);

    private LLMRPC.LLMRPCClient Client => new(Channel());

    /// <summary>The tiers in preference order. Falls back to the single connection id,
    /// so a box configured the old way still works.</summary>
    public IReadOnlyList<string> Tiers() => settings.Current().Connections;

    /// <summary>What a ping established: whether anything answered, and who it says it is.</summary>
    public sealed record Probe(bool Reachable, string Name, string Version);

    /// <summary>Ping the proxy in the settings.</summary>
    public async Task<Probe> PingAsync(CancellationToken ct = default)
    {
        KbAskSettings.Snapshot current = settings.Current();

        return await ProbeAsync(current.Host, current.Port, ct);
    }

    /// <summary>
    /// Ping an arbitrary address with the SAME generated stub and the same channel settings. This is what makes a
    /// picker honest: the address that gets stored is the one THIS box dialled and got an answer from, so the
    /// console's 127.0.0.1 and the KB's LAN address can never be confused for one another.
    ///
    /// Anyone who thinks a second client was added here should look again — it is the LLMProxy client, pointed at
    /// a different address for the length of one question.
    /// </summary>
    public async Task<Probe> ProbeAsync(string host, int port, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host) || port < 1 || port > 65535)
            return new Probe(false, "", "");

        try
        {
            using GrpcChannel channel = GrpcChannel.ForAddress($"http://{host.Trim()}:{port}",
                new GrpcChannelOptions
                {
                    MaxReceiveMessageSize = MaxMessageBytes,
                    MaxSendMessageSize = MaxMessageBytes,
                });

            var client = new LLMRPC.LLMRPCClient(channel);

            var reply = await client.PingAsync(new PingRequest { Clientid = _clientId },
                                               deadline: DateTime.UtcNow.AddSeconds(6),
                                               cancellationToken: ct);

            bool ok = reply?.Status?.Success ?? false;

            // Since FeCore 1.0.0 the reply carries the proxy's own name, so a caller no longer has to take
            // somebody's label on trust — and a label remains the fallback for a proxy too old to send one.
            return new Probe(ok, (reply?.Name ?? "").Trim(), (reply?.Version ?? "").Trim());
        }
        catch (Exception)
        {
            // Unreachable, refused, timed out — all the same answer to the person choosing in a list.
            return new Probe(false, "", "");
        }
    }

    public async Task<IReadOnlyList<string>> ConnectionIdsAsync(CancellationToken ct = default)
    {
        try
        {
            var reply = await Client.GetLLMConnectionListAsync(
                new LLMConnectionListRequest { Clientid = _clientId }, cancellationToken: ct);
            return reply?.Status?.Success == true ? reply.Ids.ToList() : new List<string>();
        }
        catch (Exception) { return new List<string>(); }
    }

    /// <summary>
    /// What the proxy records about one connection: the model it resolves to, the endpoint
    /// that serves it, and the context window it declared. Used to NAME a tier, never to
    /// choose one — the walk still runs on the configured order.
    /// </summary>
    public async Task<LlmConnectionInfo?> ConnectionAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try
        {
            var reply = await Client.GetLLMConnectionAsync(
                new LLMConnectionRequest { Clientid = _clientId, Connectionid = id },
                cancellationToken: ct);
            var c = reply?.Connection;
            if (reply?.Status?.Success != true || c is null) return null;

            // What the connection DECLARES, carried through as declared — including "nobody has
            // said", which the two `Declared` flags preserve. Flattened rather than kept as the
            // protobuf messages so the name-mapping rules stay testable without a proxy.
            var capabilities = c.Capabilities;
            var pricing = c.Pricing;

            return new LlmConnectionInfo(
                string.IsNullOrEmpty(c.Id) ? id : c.Id, c.Model, c.Url, c.Contextwindow,
                CapabilitiesDeclared: capabilities?.Declared ?? false,
                Vision: capabilities?.Vision ?? false,
                PriceDeclared: pricing?.Declared ?? false,
                PromptPerToken: pricing?.PromptPerToken ?? 0,
                CompletionPerToken: pricing?.CompletionPerToken ?? 0);
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Ask ONE connection — deliberately no ladder — with an image attached.
    ///
    /// ⚠️ The absence of a fallback is the point. Sending an image to a text-only tier does not
    /// fail loudly; the backend ignores the content part it does not understand, the call
    /// SUCCEEDS, and the answer describes nothing. So a caller that needs sight names the one
    /// connection that can see, and a failure here is a failure to retry rather than a rung to
    /// fall through.
    ///
    /// The image goes as a ContentPart with its BYTES, not a path: the proxy has no access to
    /// this box's filesystem, and resolving paths is the engine's policy, not the KB's.
    /// </summary>
    public async Task<AskResult> AskWithImageAsync(
        string connectionId, string systemPrompt, string userPrompt,
        byte[] imageBytes, string mime, int timeoutSeconds, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
            return AskResult.Failed("no vision connection configured");

        var history = new ChatHistory();

        history.Messages.Add(new ChatMessage { Role = "system", Content = systemPrompt });

        var user = new ChatMessage { Role = "user", Content = userPrompt };
        user.Parts.Add(new ContentPart
        {
            Type = "image",
            Mime = mime,
            Content = Google.Protobuf.ByteString.CopyFrom(imageBytes),
        });
        history.Messages.Add(user);

        var request = new ChatRequest
        {
            Clientid = _clientId,
            Connectionid = connectionId,
            ChatInput = history,
        };

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            var reply = await Client.ChatAsync(request, cancellationToken: cts.Token);

            if (reply?.Status is null || !reply.Status.Success)
            {
                var why = reply?.Status?.Messages is { Count: > 0 } m
                    ? string.Join("; ", m)
                    : "the proxy reported failure";
                return AskResult.Failed(why, reply?.PromptTokens ?? 0);
            }

            var content = LastContent(reply);
            if (string.IsNullOrWhiteSpace(content))
                return AskResult.Failed(
                    "the model returned no content — a connection that cannot see an image answers "
                    + "as though none was sent", reply.PromptTokens);

            return new AskResult(true, content.Trim(), null, reply.PromptTokens, connectionId);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return AskResult.Failed($"timed out after {timeoutSeconds}s") with { TimedOut = true };
        }
        catch (Exception e)
        {
            return AskResult.Failed($"{e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>One grounded answer: try each tier in order until one produces content, or the
    /// request budget runs out. The tier that answered is reported so a caller can see
    /// which model is actually serving.
    /// </summary>
    public async Task<AskResult> AskAsync(
        string systemPrompt, string userPrompt, CancellationToken ct = default)
    {
        var tiers = Tiers();
        if (tiers.Count == 0)
            return AskResult.Failed("no ask connection configured");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(options.AskTimeoutSeconds);
        var failures = new List<string>();

        for (var i = 0; i < tiers.Count; i++)
        {
            var id = tiers[i];

            if (_breaker.TryGetValue(id, out var until) && until > DateTimeOffset.UtcNow)
            {
                failures.Add($"{Short(id)}: skipped (failed recently)");
                continue;
            }

            var remaining = (deadline - DateTimeOffset.UtcNow).TotalSeconds;
            if (remaining <= 1)
            {
                failures.Add($"{Short(id)}: no time left in the request budget");
                break;
            }

            var tierBudget = i == 0 ? options.AskPrimaryTimeoutSeconds : options.AskFallbackTimeoutSeconds;
            var budget = (int)Math.Max(1, Math.Min(tierBudget, remaining));

            var attempt = await TryOneAsync(systemPrompt, userPrompt, id, budget, ct);
            if (attempt.Ok)
                return new AskResult(true, attempt.Answer, null, attempt.PromptTokens, id);

            // a timeout advances the tier but must NOT open the breaker
            if (!attempt.TimedOut)
                _breaker[id] = DateTimeOffset.UtcNow.AddSeconds(options.BreakerSeconds);

            failures.Add($"{Short(id)}: {attempt.Error}");
        }

        return AskResult.Failed("all tiers failed: " + string.Join("; ", failures));
    }

    private async Task<AskResult> TryOneAsync(
        string systemPrompt, string userPrompt, string connectionId, int timeoutSeconds,
        CancellationToken ct)
    {
        var history = new ChatHistory();
        history.Messages.Add(new ChatMessage { Role = "system", Content = systemPrompt });
        history.Messages.Add(new ChatMessage { Role = "user", Content = userPrompt });

        var request = new ChatRequest
        {
            Clientid = _clientId,
            Connectionid = connectionId,
            ChatInput = history,
        };

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            var reply = await Client.ChatAsync(request, cancellationToken: cts.Token);

            if (reply?.Status is null || !reply.Status.Success)
            {
                var why = reply?.Status?.Messages is { Count: > 0 } m
                    ? string.Join("; ", m)
                    : "the proxy reported failure";
                return AskResult.Failed(why, reply?.PromptTokens ?? 0);
            }

            var content = LastContent(reply);
            if (string.IsNullOrWhiteSpace(content))
                return AskResult.Failed(
                    "the model returned no content (a thinking model that emitted only reasoning?)",
                    reply.PromptTokens);

            return new AskResult(true, content.Trim(), null, reply.PromptTokens, connectionId);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return AskResult.Failed($"timed out after {timeoutSeconds}s") with { TimedOut = true };
        }
        catch (Exception e)
        {
            return AskResult.Failed($"generation failed: {e.Message}");
        }
    }

    private static string? LastContent(ChatReply reply)
    {
        var messages = reply.ChatResponse?.Messages;
        if (messages is null || messages.Count == 0) return null;
        for (var i = messages.Count - 1; i >= 0; i--)
            if (!string.IsNullOrWhiteSpace(messages[i].Content))
                return messages[i].Content;
        return null;
    }

    private static string Short(string id) => id.Length > 8 ? id[..8] : id;

    public void Dispose() { lock (_channelSync) { _channel?.Dispose(); _channel = null; } }
}

public sealed record AskResult(
    bool Ok, string Answer, string? Error, int PromptTokens = 0, string? ConnectionId = null,
    bool TimedOut = false)
{
    public static AskResult Failed(string why, int promptTokens = 0)
        => new(false, "", why, promptTokens);
}
