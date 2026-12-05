using System.Text;
using System.Text.Json;
using ES.KB.Options;

namespace ES.KB.Llm;

/// <summary>
/// Ollama's /api/embed, on the box that actually holds the embedding model.
///
/// This is deliberately NOT the LLMProxy, and must never become it: the proxy is a
/// chat endpoint, it answers 404 to /api/embed, and pointing embeddings at it kills
/// semantic search silently. Moving the embed MODEL would invalidate every stored
/// vector — the index records the model name in meta.embed_model for exactly that
/// reason.
/// </summary>
public sealed class EmbedClient(HttpClient http, KbOptions options)
{
    /// <summary>One text to one vector (the query path).</summary>
    public async Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
    {
        var vectors = await EmbedManyAsync(new[] { text }, ct);
        return vectors.Count > 0 ? vectors[0] : Array.Empty<float>();
    }

    /// <summary>Many texts to many vectors (the index path; the Python batches 16).</summary>
    public async Task<IReadOnlyList<float[]>> EmbedManyAsync(
        IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        if (texts.Count == 0) return Array.Empty<float[]>();

        var payload = JsonSerializer.Serialize(new { model = options.EmbedModel, input = texts });
        using var req = new HttpRequestMessage(
            HttpMethod.Post, options.EmbedUrl.TrimEnd('/') + "/api/embed")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };

        using var res = await http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("embeddings", out var arr))
            throw new InvalidOperationException("no 'embeddings' in the embed response");

        var outList = new List<float[]>(arr.GetArrayLength());
        foreach (var vec in arr.EnumerateArray())
            outList.Add(vec.EnumerateArray().Select(e => e.GetSingle()).ToArray());
        return outList;
    }
}
