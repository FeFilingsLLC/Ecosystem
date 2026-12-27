namespace ES.KB.Llm;

/// <summary>What the proxy records about one of its connections.</summary>
public sealed record LlmConnectionInfo(
    string Id, string Model, string Url, int ContextWindow,
    bool CapabilitiesDeclared = false, bool Vision = false,
    bool PriceDeclared = false, double PromptPerToken = 0, double CompletionPerToken = 0)
{
    /// <summary>
    /// True only when somebody has SAID this model can see.
    ///
    /// ⚠️ **Undeclared is not "no".** The estate's own vLLM publishes nothing about itself, so a
    /// check that read silence as a refusal would report that this estate has no vision model at all
    /// while one is running two rooms away. Anything that *requires* sight must test this; anything
    /// that merely prefers it must treat silence as "ask the operator", not as an answer.
    /// </summary>
    public bool CanSee => CapabilitiesDeclared && Vision;

    /// <summary>
    /// True when a price was STATED and is not zero.
    ///
    /// ⚠️ **Silence is not free.** Reading an unstated price as zero is exactly how a paid rung ends
    /// up ahead of a free one, which is the ordering bug this estate already had to correct by hand.
    ///
    /// This tests the per-TOKEN price only: an image model billed per image has no field to state a price,
    /// so it stays unpriced rather than free — see `Pricing` in src/ES.Proto/llm_proxy.proto / board card 33.
    /// </summary>
    public bool IsPaid => PriceDeclared && (PromptPerToken > 0 || CompletionPerToken > 0);
}

/// <summary>One rung of the ask ladder, named rather than identified.</summary>
public sealed record AskTier(
    int Rank, string Name, string Id, string? Model, string? Endpoint, int ContextWindow,
    bool CanSee = false, bool IsPaid = false, bool PriceKnown = false);

/// <summary>
/// The proxy's own record of what each ask connection IS — the model it resolves to and
/// the endpoint serving it — read over gRPC and cached.
///
/// The mapping is deliberately NOT authored here, and a hand-written copy would be the
/// wrong answer. It already exists on the proxy: its llm_connection_cache.cfg is the file
/// the Ecosystem's console edits, and GetLLMConnectionList + GetLLMConnection expose it.
/// A copy in this repo goes stale the moment a connection is added, repointed or renamed,
/// and that staleness is precisely the bug being replaced — /ask reported a bare
/// connection GUID, and the UI inferred the model from the tier's POSITION, so reordering
/// KB_ASK_CONNECTIONS silently mislabelled every answer while nothing failed anywhere.
///
/// Read once and cached, because the walk happens per question and the mapping does not.
/// A failed or slow read keeps the last good map: a proxy blip costs a label, never an
/// answer.
/// </summary>
public sealed class LlmConnectionMap(LlmProxyAskClient proxy, ILogger<LlmConnectionMap> log)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyDictionary<string, LlmConnectionInfo> _map =
        new Dictionary<string, LlmConnectionInfo>(StringComparer.Ordinal);
    private DateTimeOffset _readAt = DateTimeOffset.MinValue;

    public async Task<IReadOnlyDictionary<string, LlmConnectionInfo>> GetAsync(CancellationToken ct = default)
    {
        if (DateTimeOffset.UtcNow - _readAt < Ttl) return _map;

        await _gate.WaitAsync(ct);
        try
        {
            if (DateTimeOffset.UtcNow - _readAt < Ttl) return _map;

            // Bounded: a label must never be the reason a question is slow. If the proxy
            // is unreachable this gives up quickly and leaves the last good map in place.
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(ReadBudget);

            var ids = await proxy.ConnectionIdsAsync(budget.Token);
            if (ids.Count == 0)
            {
                log.LogWarning(
                    "LLMProxy returned no connections; keeping the last known map ({Count} entries)",
                    _map.Count);
                return _map;   // _readAt untouched, so the next call tries again
            }

            var next = new Dictionary<string, LlmConnectionInfo>(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                var info = await proxy.ConnectionAsync(id, budget.Token);
                if (info is not null) next[id] = info;
            }

            if (next.Count == 0) return _map;

            // Record the mapping in the journal whenever it actually changes: the
            // interesting event is a connection being added, repointed or renamed, and
            // that is invisible in a log line printed on every read.
            if (!Same(next, _map))
                log.LogInformation("ask connections resolved — {Table}", Table(next));

            _map = next;
            _readAt = DateTimeOffset.UtcNow;
            return _map;
        }
        catch (Exception e)
        {
            log.LogWarning("could not read the proxy's connection list ({Reason}); using the last known map",
                           e.GetType().Name);
            return _map;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The configured ladder, each rung named from the proxy's record.</summary>
    public async Task<IReadOnlyList<AskTier>> TiersAsync(
        IReadOnlyList<string> tiers, CancellationToken ct = default)
        => Describe(tiers, await GetAsync(ct));

    /// <summary>Just the rung that answered, for an /ask response.</summary>
    public async Task<AskTier?> FindAsync(
        IReadOnlyList<string> tiers, string? connectionId, CancellationToken ct = default)
        => connectionId is null
            ? null
            : Describe(tiers, await GetAsync(ct)).FirstOrDefault(t => t.Id == connectionId);

    // ---- pure, so it can be tested without a proxy -----------------------------

    public static string TierName(int index) => index switch
    {
        0 => "primary",
        _ => $"fallback {index}",
    };

    public static IReadOnlyList<AskTier> Describe(
        IReadOnlyList<string> tiers, IReadOnlyDictionary<string, LlmConnectionInfo> map)
    {
        var list = new List<AskTier>(tiers.Count);
        for (var i = 0; i < tiers.Count; i++)
        {
            var id = tiers[i];
            map.TryGetValue(id, out var info);
            list.Add(new AskTier(i + 1, TierName(i), id, info?.Model, info?.Url,
                                 info?.ContextWindow ?? 0,
                                 info?.CanSee ?? false, info?.IsPaid ?? false,
                                 info?.PriceDeclared ?? false));
        }
        return list;
    }

    /// <summary>"1 primary Qwen3.8-27B — http://…" per rung. Ends with the model count so a
    /// half-resolved map says so instead of looking complete.</summary>
    public static string Table(IReadOnlyDictionary<string, LlmConnectionInfo> map)
        => map.Count == 0
            ? "(unresolved)"
            : string.Join("; ", map.Values.Select(c =>
                $"{c.Model} @ {c.Url} (ctx {c.ContextWindow})"));

    /// <summary>
    /// A free rung sitting AFTER a paid one — the ordering the estate's "all free options before a
    /// paid option" rule forbids, and the exact shape of the bug that had to be corrected by hand.
    ///
    /// ⚠️ A rung whose price is UNSTATED is ignored rather than guessed at. Calling it "free" would
    /// invent a problem that may not exist; calling it "paid" would hide one that does. So this
    /// reports only what providers have actually stated, and says separately what they have not.
    /// </summary>
    public static IReadOnlyList<string> FreeAfterPaid(IReadOnlyList<AskTier> tiers)
    {
        var problems = new List<string>();
        var paidSeen = false;

        foreach (var tier in tiers)
        {
            if (tier.IsPaid)
            {
                paidSeen = true;

                continue;
            }

            if (paidSeen && tier.PriceKnown)
            {
                problems.Add($"'{tier.Name}' ({tier.Model ?? tier.Id}) is free but is reached after a paid rung");
            }
        }

        return problems;
    }

    /// <summary>
    /// Rungs whose price nobody has stated, and which therefore cannot be checked against the
    /// free-before-paid rule at all. Reported so that "no problems found" cannot be read as
    /// "the order is right" when most of the ladder is a blank.
    /// </summary>
    public static IReadOnlyList<AskTier> Unpriced(IReadOnlyList<AskTier> tiers)
        => tiers.Where(t => !t.PriceKnown).ToList();

    private static bool Same(
        IReadOnlyDictionary<string, LlmConnectionInfo> a, IReadOnlyDictionary<string, LlmConnectionInfo> b)
        => a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);
}
