using ES.KB.Llm;
using ES.KB.Options;

namespace ES.KB.Media;

public sealed record DescriptionResult(
    bool Ok, string Text, string? Error, int PromptTokens = 0, string? Model = null);

/// <summary>A chosen connection, and the reason it was chosen. `Declared` is whether a connection
/// stated it could see, as opposed to the primary being used for want of an answer.</summary>
public sealed record VisionChoice(string Id, bool Declared, string Reason);

/// <summary>
/// Writes the description of an image, using the one model on this estate that can see.
///
/// ⚠️ ONE connection, never the ask ladder. A text-only tier given an image does not fail — the
/// backend ignores the part it does not understand, the call succeeds, and the description
/// describes nothing. Falling through a ladder would therefore produce confident, empty
/// descriptions rather than an error, which is the worst possible outcome for a pipeline whose
/// whole purpose is to make an image findable by text.
/// </summary>
public sealed class KbVisionDescriber(
    KbOptions options, LlmProxyAskClient proxy, LlmConnectionMap connections)
{
    /// <summary>
    /// The instruction. Three things it is told to do, and one it must not:
    ///   * describe what is SHOWN, factually, so the words match a query someone would type;
    ///   * transcribe visible text VERBATIM, which is what makes a screenshot findable by the
    ///     words inside it — the single highest-value thing a description can carry;
    ///   * stay short enough to be a passage rather than a document;
    ///   * and never speculate about what is not visible.
    /// </summary>
    public const string SystemPrompt =
        "You describe images for a text search index, so a reader who cannot see the image can "
        + "find it and know what it shows. Describe what is actually visible: the kind of image "
        + "(screenshot, diagram, photograph, chart, seal, icon), what it contains, and any labels "
        + "or structure. Transcribe any visible text EXACTLY, including headings, numbers, port "
        + "numbers, addresses and file paths, because that text is often the only way the image "
        + "will ever be found. Do not speculate about anything not visible. Do not begin with "
        + "'This image shows'. Write 2-6 sentences of plain text, no markdown heading, no bullet "
        + "list unless the image itself is a list.";

    /// <summary>
    /// Which connection to use, and WHY — so the reason travels with the choice instead of being a
    /// log line written on every call. A warning per call would be a line per image, which is how a
    /// real one gets lost in the noise.
    ///
    /// The setting wins, always: a value that inference can override is not a setting.
    ///
    /// Otherwise the first rung that has DECLARED it can see is taken — the whole point of recording
    /// capability, and why this no longer needs a GUID pasted into a unit file.
    ///
    /// ⚠️ When NOTHING has declared it, the primary is used anyway, and the reason says so.
    /// Undeclared is not "cannot see": this estate's own vision model published nothing about itself
    /// until capability was declared by hand, and refusing to describe anything until someone edits
    /// a unit would be a wall rather than a safeguard.
    /// </summary>
    /// ⚠️ **It searches EVERY connection on the proxy, not just the ask ladder — and that is not
    /// tidiness, it is a bug that was caught by running it.** The describe unit sets no ladder at
    /// all (the sweep has no reason to carry one), so a search over ladder rungs found nothing,
    /// answered "no connections on the proxy", and would have failed every image while the proxy sat
    /// there listing the model. The ladder is a PREFERENCE — a declared-vision rung in it wins —
    /// and a vision model is not required to be an ask rung in the first place.
    /// </summary>
    public async Task<VisionChoice> ChooseAsync(CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(options.VisionConnectionId))
            return new VisionChoice(options.VisionConnectionId.Trim(), false, "named in the unit");

        var map = await connections.GetAsync(ct);

        if (map.Count == 0)
            return new VisionChoice("", false, "the proxy listed no connections");

        foreach (var id in proxy.Tiers())
        {
            if (map.TryGetValue(id, out var rung) && rung.CanSee)
                return new VisionChoice(id, true, $"declared by {rung.Model ?? id}");
        }

        foreach (var pair in map.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (pair.Value.CanSee)
                return new VisionChoice(pair.Key, true, $"declared by {pair.Value.Model ?? pair.Key}");
        }

        // ⚠️ Nothing has declared vision. Use one anyway and SAY so: undeclared is not "cannot see",
        // and refusing to describe anything until someone edits a unit would be a wall rather than a
        // safeguard. Ordered so the choice is stable between runs.
        var fallbackId = proxy.Tiers().FirstOrDefault()
                         ?? map.Keys.OrderBy(k => k, StringComparer.Ordinal).First();

        map.TryGetValue(fallbackId, out var fallback);

        return new VisionChoice(fallbackId, false,
            $"nothing has declared vision; using {fallback?.Model ?? fallbackId}");
    }

    public async Task<DescriptionResult> DescribeAsync(
        byte[] imageBytes, string mime, string imagePath, CancellationToken ct = default)
    {
        var choice = await ChooseAsync(ct);
        var connection = choice.Id;

        if (string.IsNullOrWhiteSpace(connection))
            return new DescriptionResult(false, "", "no vision connection available");

        // The model gets a small JPEG, not the stored file: see KbImage for why (the proxy's
        // gRPC server inherits a 4 MB receive default, and a vision model downscales anyway).
        var render = KbImage.ForModel(imageBytes, mime, KbImage.ModelMaxDimension);

        var ask = await proxy.AskWithImageAsync(
            connection,
            SystemPrompt,
            $"Describe the image at {imagePath} for the knowledge base index.",
            render.Bytes, render.Mime, options.VisionTimeoutSeconds, ct);

        if (!ask.Ok)
            return new DescriptionResult(false, "", ask.Error, ask.PromptTokens);

        var map = await connections.GetAsync(ct);
        map.TryGetValue(connection, out var info);

        return new DescriptionResult(true, ask.Answer, null, ask.PromptTokens, info?.Model);
    }
}
