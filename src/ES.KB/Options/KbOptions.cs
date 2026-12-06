using ES.KB.Media;

namespace ES.KB.Options;

/// <summary>
/// Everything this service needs to know, from configuration.
///
/// The split follows the lesson the Python service paid for in measurements: the
/// EMBEDDING model must stay on the box that holds it (moving it invalidates every
/// stored vector), while the ASK model is now reached through the Ecosystem's
/// LLMProxy rather than an Ollama endpoint of its own. Two different destinations,
/// so two settings — a single "ollama url" is what silently kills semantic search.
/// </summary>
public sealed class KbOptions
{
    /// <summary>The knowledge base root — the git working tree of documents.</summary>
    public string Root { get; set; } = "/kb";

    /// <summary>The derived index. Defaults to &lt;Root&gt;/.index/kb.sqlite3.</summary>
    public string? Db { get; set; }

    public string DatabasePath => string.IsNullOrWhiteSpace(Db)
        ? Path.Combine(Root, ".index", "kb.sqlite3")
        : Db!;

    /// <summary>
    /// Base URL serving Ollama's /api/embed. MUST point at the box that actually
    /// holds the embedding model — the KB host. Never at the LLMProxy: a chat-only
    /// endpoint answers 404 here and semantic search dies quietly.
    /// </summary>
    public string EmbedUrl { get; set; } = "http://127.0.0.1:11434";

    /// <summary>The embedding model recorded in the index (meta.embed_model).</summary>
    public string EmbedModel { get; set; } = "nomic-embed-text";

    // ---- the ask path: the Ecosystem's LLMProxy, over gRPC ----

    /// <summary>
    /// The LLMProxy's address. Neutral on purpose: the default names the service in the compose stack the
    /// harness ships as, not the box it was built on. A delivered stack that inherited a builder's LAN
    /// address is how the knowledge base came to announce somebody else's LLM connections in its own
    /// start-up log.
    /// </summary>
    public string LlmProxyHost { get; set; } = "llmproxy";
    public int LlmProxyPort { get; set; } = 59898;

    /// <summary>
    /// Which LLMProxy connection answers /ask. The proxy resolves the MODEL from
    /// this id and ignores any model name the caller sends, so this id — not a
    /// model string — is the real setting.
    ///
    /// Leave empty to serve retrieval only (the Python service refuses /ask with
    /// 503 in that case, and so does this one).
    /// </summary>
    public string AskConnectionId { get; set; } = "";

    /// <summary>
    /// The tier set, in preference order, for when the proxy gains the ordered-
    /// preference call. Until then only <see cref="AskConnectionId"/> is used.
    /// Kept as a list so the policy has exactly one home once it exists.
    /// </summary>
    public List<string> AskConnectionIds { get; set; } = new();

    /// <summary>Hard ceiling on one generation, in seconds, across ALL tiers.</summary>
    public int AskTimeoutSeconds { get; set; } = 600;

    /// <summary>Per-tier budgets. The primary is generous because the dense EVO model is
    /// ~2.5x slower per token; the fallbacks are remote and cost money.</summary>
    public int AskPrimaryTimeoutSeconds { get; set; } = 260;
    public int AskFallbackTimeoutSeconds { get; set; } = 120;

    /// <summary>How long to skip a tier after a real failure (never after a timeout).</summary>
    public int BreakerSeconds { get; set; } = 120;

    /// <summary>How many chunks /ask retrieves. 8, not 5 — see the Python docstring:
    /// exact facts often sit at ranks 5-8 behind overview pages that repeat the
    /// vocabulary.</summary>
    public int AskK { get; set; } = 8;

    /// <summary>How many of the top hits /ask sends whole, the rest as snippets.</summary>
    public int AskFullHits { get; set; } = 2;

    public int AskContextChars { get; set; } = 8000;

    /// <summary>Minimum cosine similarity for a semantic hit to count. Without a
    /// floor, cosine always yields a top-k and /ask could never legitimately refuse.</summary>
    public double MinSimilarity { get; set; } = 0.45;

    /// <summary>Where the gate puts the authenticated name (nginx sets it). Used to
    /// label commits, so the git history names who actually wrote a document.</summary>
    public string UserHeader { get; set; } = "X-KB-User";

    /// <summary>Used when no gate asserted a name — a direct or local caller.</summary>
    public string DefaultActor { get; set; } = "local";

    // ---- the write path ----

    /// <summary>The operator kill switch. Writes are OFF unless this is true, which is
    /// how the existing service ships and how it has stayed out of trouble.</summary>
    public bool WriteEnabled { get; set; }

    /// <summary>Refuse a write that arrived through the public edge. True is the old
    /// posture ("writes are LAN-only"); the estate currently runs with it off, because
    /// both users edit from off-LAN.</summary>
    public bool RefusePublicEdge { get; set; }

    /// <summary>Per-document content cap, matching the Python's MAX_BODY.</summary>
    public int MaxBodyBytes { get; set; } = 256 * 1024;

    /// <summary>The directory images live in, relative to Root. See KbMediaScope for the
    /// rules; this is only where it sits.</summary>
    public string MediaDir { get; set; } = "media";

    /// <summary>The largest image the service will store.
    /// ⚠️ The edge's own body limit must be LARGER than this or nginx answers 413 before the
    /// service ever sees the upload — which reads as the service refusing a file it never
    /// received. The vhost allows 20 MiB against this 16 MiB, and the upload is RESIZED on the
    /// way in, so a large upload does not become a large stored file.</summary>
    public int MaxMediaBytes { get; set; } = 16 * 1024 * 1024;

    /// <summary>Long-edge cap a stored image is resized to. 0 disables resizing.
    /// Resizing preserves the format, so a PNG stays a PNG.</summary>
    public int MaxMediaDimension { get; set; } = KbImage.DefaultMaxDimension;

    /// <summary>The LLMProxy connection that can SEE — a vision model. One connection, never the
    /// ask ladder: a text-only tier would silently ignore the image rather than fail, and the
    /// caller would be handed a description of nothing. Empty falls back to the primary ask
    /// connection, which on this estate IS the vision model (Qwen3.8-27B on the inference host).</summary>
    public string VisionConnectionId { get; set; } = "";

    /// <summary>How long one vision call may take. Generous: a local 27B model reading an image
    /// is seconds-to-a-minute, and this runs on a timer rather than behind a waiting user.</summary>
    public int VisionTimeoutSeconds { get; set; } = 180;

    /// <summary>How long to wait for the cross-process write lock before reporting
    /// "another write is in progress".</summary>
    public int LockTimeoutSeconds { get; set; } = 15;
}
