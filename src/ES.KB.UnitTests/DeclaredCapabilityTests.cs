using ES.KB.Llm;
using Xunit;

namespace ES.KB.UnitTests;

/// <summary>
/// The two flags a connection can carry that are NOT booleans — "declared" versus "nobody said" —
/// and the ladder rule they make checkable.
///
/// These matter more than they look. The estate already lost a day to a text-only tier being handed
/// an image: the call SUCCEEDED and the description described nothing. Every test here is about a
/// silence being kept distinguishable from an answer.
/// </summary>
public class DeclaredCapabilityTests
{
    private static LlmConnectionInfo Declared(bool vision, bool paid = false)
        => new("id", "model", "http://x", 1000,
               CapabilitiesDeclared: true, Vision: vision,
               PriceDeclared: true, PromptPerToken: paid ? 0.0000001 : 0, CompletionPerToken: 0);

    private static LlmConnectionInfo Silent()
        => new("id", "model", "http://x", 1000);

    [Fact]
    public void Declared_vision_is_seen()
        => Assert.True(Declared(vision: true).CanSee);

    [Fact]
    public void Declared_text_only_is_not_seen()
        => Assert.False(Declared(vision: false).CanSee);

    [Fact]
    public void Silence_is_not_a_refusal()
    {
        // The estate's own vLLM publishes nothing about itself. If silence read as "cannot see",
        // this service would report having no vision model while one runs two rooms away — and the
        // sweep would refuse to describe anything.
        var silent = Silent();

        Assert.False(silent.CanSee);
        Assert.False(silent.CapabilitiesDeclared);
    }

    [Fact]
    public void Silence_is_not_free()
    {
        // The other half: an unstated price must not read as zero, which is how a paid rung ends up
        // ahead of a free one.
        var silent = Silent();

        Assert.False(silent.IsPaid);
        Assert.False(silent.PriceDeclared);
    }

    [Fact]
    public void Zero_price_that_was_stated_is_free_and_paid_is_paid()
    {
        Assert.False(Declared(vision: false, paid: false).IsPaid);
        Assert.True(Declared(vision: false, paid: true).IsPaid);
    }

    [Fact]
    public void Free_rung_after_a_paid_one_is_reported()
    {
        var ladder = new List<AskTier>
        {
            new(1, "primary", "a", "paid-one", "u", 1, false, IsPaid: true, PriceKnown: true),
            new(2, "fallback 1", "b", "free-one", "u", 1, false, IsPaid: false, PriceKnown: true),
        };

        var problems = LlmConnectionMap.FreeAfterPaid(ladder);

        Assert.Single(problems);
        Assert.Contains("free-one", problems[0]);
    }

    [Fact]
    public void Free_before_paid_is_the_correct_order_and_reports_nothing()
    {
        var ladder = new List<AskTier>
        {
            new(1, "primary", "a", "free-one", "u", 1, false, IsPaid: false, PriceKnown: true),
            new(2, "fallback 1", "b", "paid-one", "u", 1, false, IsPaid: true, PriceKnown: true),
        };

        Assert.Empty(LlmConnectionMap.FreeAfterPaid(ladder));
    }

    [Fact]
    public void An_unpriced_rung_is_never_called_free()
    {
        // Two rungs, both unstated. Neither may be reported as a violation, because neither is known
        // to be free — but both must be reported as UNCHECKED, so an empty problem list is not read
        // as a clean bill of health over a ladder that is entirely a blank.
        var ladder = new List<AskTier>
        {
            new(1, "primary", "a", "unknown-one", "u", 1),
            new(2, "fallback 1", "b", "unknown-two", "u", 1),
        };

        Assert.Empty(LlmConnectionMap.FreeAfterPaid(ladder));
        Assert.Equal(2, LlmConnectionMap.Unpriced(ladder).Count);
    }

    [Fact]
    public void An_unstated_rung_between_a_paid_one_and_a_free_one_does_not_invent_a_problem()
    {
        // paid -> unknown -> free. The free rung IS after a paid one, so it is a genuine finding.
        var ladder = new List<AskTier>
        {
            new(1, "primary", "a", "paid", "u", 1, false, IsPaid: true, PriceKnown: true),
            new(2, "fallback 1", "b", "unknown", "u", 1),
            new(3, "fallback 2", "c", "free", "u", 1, false, IsPaid: false, PriceKnown: true),
        };

        var problems = LlmConnectionMap.FreeAfterPaid(ladder);

        Assert.Single(problems);
        Assert.Contains("free", problems[0]);
    }
}
