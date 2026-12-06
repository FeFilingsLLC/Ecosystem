using System.Collections.Generic;
using System.Linq;
using ES.KB.Llm;
using Xunit;

namespace ES.KB.UnitTests;

/// <summary>
/// Naming the rung that answered. These exist because the old label was INFERRED from a
/// tier's position — the first connection was called "the primary (the inference host)" whatever it
/// was — so reordering the ladder, or repointing a connection, mislabelled every answer
/// while nothing failed. The name now comes from the proxy's registry; the rank comes
/// from the configured order; and neither is guessed.
/// </summary>
public class AskTierLabelTests
{
    private static readonly IReadOnlyList<string> Tiers = new[]
    {
        "4326027e-8464-4497-b085-a20d308e4e2e",
        "c2692ae0-3af5-43ea-8543-b42b13753453",
    };

    private static IReadOnlyDictionary<string, LlmConnectionInfo> Map(
        params (string Id, string Model, string Url)[] connections)
        => connections.ToDictionary(
            c => c.Id,
            c => new LlmConnectionInfo(c.Id, c.Model, c.Url, 262144));

    [Fact]
    public void Ranks_are_named_primary_then_fallback_by_position()
    {
        Assert.Equal("primary", LlmConnectionMap.TierName(0));
        Assert.Equal("fallback 1", LlmConnectionMap.TierName(1));
        Assert.Equal("fallback 2", LlmConnectionMap.TierName(2));
    }

    [Fact]
    public void Describe_names_each_rung_from_the_proxy_record()
    {
        var map = Map(
            (Tiers[0], "Qwen3.8-27B", "http://192.0.2.111:11434/v1/chat/completions"),
            (Tiers[1], "deepseek/deepseek-v4.1-flash", "https://openrouter.ai/api/v1/chat/completions"));

        var tiers = LlmConnectionMap.Describe(Tiers, map);

        Assert.Equal(2, tiers.Count);
        Assert.Equal(1, tiers[0].Rank);
        Assert.Equal("primary", tiers[0].Name);
        Assert.Equal("Qwen3.8-27B", tiers[0].Model);
        Assert.Equal(2, tiers[1].Rank);
        Assert.Equal("fallback 1", tiers[1].Name);
        Assert.Equal("deepseek/deepseek-v4.1-flash", tiers[1].Model);
    }

    [Fact]
    public void An_unresolved_connection_keeps_its_rank_and_loses_only_the_name()
    {
        // an unreachable proxy must degrade a LABEL, never the ladder itself
        var tiers = LlmConnectionMap.Describe(Tiers, new Dictionary<string, LlmConnectionInfo>());

        Assert.Equal("primary", tiers[0].Name);
        Assert.Equal(Tiers[0], tiers[0].Id);
        Assert.Null(tiers[0].Model);
        Assert.Equal("fallback 1", tiers[1].Name);
        Assert.Null(tiers[1].Model);
    }

    [Fact]
    public void The_configured_order_decides_the_rank_not_the_proxy_listing()
    {
        // the proxy lists whatever connections exist, in its own order; the KB decides
        // which of them is the primary
        var map = Map(
            ("9bd13ea7-9494-4032-8a9c-b09f086a0d14", "nvidia/nemotron-3-super-120b-a12b:free", "https://openrouter.ai"),
            (Tiers[1], "deepseek/deepseek-v4.1-flash", "https://openrouter.ai"),
            (Tiers[0], "Qwen3.8-27B", "http://192.0.2.111:11434/v1/chat/completions"));

        var tiers = LlmConnectionMap.Describe(Tiers, map);

        Assert.Equal("Qwen3.8-27B", tiers[0].Model);
        Assert.Equal("primary", tiers[0].Name);
        Assert.Equal("deepseek/deepseek-v4.1-flash", tiers[1].Model);
        Assert.Equal("fallback 1", tiers[1].Name);
    }

    [Fact]
    public void Table_reads_the_model_and_the_endpoint_and_admits_when_unresolved()
    {
        Assert.Equal("(unresolved)", LlmConnectionMap.Table(new Dictionary<string, LlmConnectionInfo>()));

        var text = LlmConnectionMap.Table(Map((Tiers[0], "Qwen3.8-27B", "http://192.0.2.111:11434/v1")));
        Assert.Contains("Qwen3.8-27B", text);
        Assert.Contains("192.0.2.111", text);
    }
}
