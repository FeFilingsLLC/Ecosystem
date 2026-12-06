using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fe.Core.Interfaces.S3;

namespace ES.Vault;

/// <summary>
/// One folder documents are filed into: a path of lower-case segments, and the name a person reads.
/// </summary>
public sealed class FolderEntry
{
    public string Path { get; set; } = "";

    public string Label { get; set; } = "";

    /// <summary>The part a select groups by: everything above the last segment.</summary>
    [JsonIgnore]
    public string Group => Folders.ParentOf(Path) is { Length: > 0 } parent ? parent : "General";
}

/// <summary>
/// The folders that exist, kept in the bucket beside the catalog rather than in code.
///
/// ⚠️ This was a hard-coded array of categories, which meant every deployment's filing scheme was
/// whatever the person who wrote the code happened to need — and this repository is meant for other
/// people's documents. Folders are data now: they travel with the bucket, they can be created and
/// removed through the API, and the defaults in configuration are only a starting point.
/// </summary>
public sealed class FolderSet
{
    public int Version { get; set; } = 1;

    public string UpdatedUtc { get; set; } = "";

    public List<FolderEntry> Folders { get; set; } = new();

    public FolderEntry Find(string path)
        => Folders.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.Ordinal));

    public bool Has(string path) => Find(path) is not null;

    /// <summary>Do any folders live below this one? Removing a parent would orphan its children.</summary>
    public bool HasChildren(string path)
        => Folders.Any(f => f.Path.StartsWith(path + "/", StringComparison.Ordinal));

    /// <summary>A reading name for a path that may no longer be a folder (an old document's category).</summary>
    public string LabelFor(string path)
        => Find(path)?.Label is { Length: > 0 } label ? label : path;

    /// <summary>Position in the declared order, so the page does not reshuffle as folders are added.</summary>
    public int Order(string path)
    {
        int index = Folders.FindIndex(f => string.Equals(f.Path, path, StringComparison.Ordinal));

        return index < 0 ? int.MaxValue : index;
    }
}

internal static class Folders
{
    internal const int MaxSegments = 4;
    internal const int MaxSegmentLength = 32;

    internal static string ParentOf(string path)
    {
        int slash = (path ?? "").LastIndexOf('/');

        return slash > 0 ? path.Substring(0, slash) : "";
    }

    internal static string LeafOf(string path)
    {
        int slash = (path ?? "").LastIndexOf('/');

        return slash >= 0 && slash < path.Length - 1 ? path.Substring(slash + 1) : (path ?? "");
    }

    /// <summary>
    /// Validate a folder path. Rejects anything that could not be a clean prefix of an object key,
    /// and anything under a reserved `_` name, where the store keeps its own bookkeeping.
    /// </summary>
    internal static bool IsValidPath(string path, out string why)
    {
        why = "";

        if (string.IsNullOrWhiteSpace(path))
        {
            why = "A folder needs a path, for example company/acme/tax.";

            return false;
        }

        if (path.StartsWith('_'))
        {
            why = "Paths starting with an underscore are reserved for the vault's own bookkeeping.";

            return false;
        }

        if (path.Contains('\\') || path.Contains("//") || path.StartsWith('/') || path.EndsWith('/'))
        {
            why = "Use single forward slashes between segments, with no leading or trailing slash.";

            return false;
        }

        string[] segments = path.Split('/');

        if (segments.Length > MaxSegments)
        {
            why = $"A folder may have at most {MaxSegments} segments.";

            return false;
        }

        foreach (string segment in segments)
        {
            if (segment.Length == 0 || segment.Length > MaxSegmentLength)
            {
                why = $"Each segment must be 1-{MaxSegmentLength} characters.";

                return false;
            }

            if (segment[0] == '-' || segment[^1] == '-')
            {
                why = "A segment may not begin or end with a hyphen.";

                return false;
            }

            foreach (char c in segment)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-';

                if (!ok)
                {
                    why = "Segments are lower-case letters, digits and hyphens only — the path becomes an object key.";

                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>A label for a segment when the request did not give one: `tax-records` becomes `Tax records`.</summary>
    internal static string LabelFrom(string path)
    {
        string leaf = LeafOf(path).Replace('-', ' ').Trim();

        return leaf.Length == 0 ? path : char.ToUpperInvariant(leaf[0]) + leaf.Substring(1);
    }
}

/// <summary>Reads and writes the folder set, with the same single-writer gate as the catalog.</summary>
internal sealed class FolderStore
{
    private readonly IS3Client _store;
    private readonly string _bucket;
    private readonly string _key;
    private readonly IReadOnlyList<FolderEntry> _seed;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private static readonly JsonSerializerOptions Format = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    internal FolderStore(IS3Client store, string bucket, string key, IReadOnlyList<FolderEntry> seed)
    {
        _store = store;
        _bucket = bucket;
        _key = key;
        _seed = seed;
    }

    /// <summary>
    /// The folders that exist. An absent set reads as the configured seed, so a fresh deployment is
    /// usable before anyone opens the management page — but the seed is not written until the first
    /// change, so a read never modifies the bucket.
    /// </summary>
    internal FolderSet Load()
    {
        try
        {
            using MemoryStream buffer = new MemoryStream();

            if (!_store.Get(_key, _bucket, buffer).Ok)
                return new FolderSet { Folders = _seed.ToList() };

            buffer.Position = 0;

            FolderSet? loaded = JsonSerializer.Deserialize<FolderSet>(buffer, Format);

            return loaded is { Folders.Count: > 0 } ? loaded : new FolderSet { Folders = _seed.ToList() };
        }
        catch (Exception)
        {
            // A corrupt folder set must not take the vault down; the seed keeps uploads possible and
            // every document already filed keeps its key.
            return new FolderSet { Folders = _seed.ToList() };
        }
    }

    internal bool Change(Action<FolderSet> change, out string failure)
    {
        _gate.Wait();

        try
        {
            FolderSet set = Load();

            change(set);

            set.UpdatedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

            byte[] json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(set, Format));

            using MemoryStream source = new MemoryStream(json);

            S3Result result = _store.Put(_key, _bucket, source, "application/json");

            failure = result.Ok ? "" : result.Message;

            return result.Ok;
        }
        catch (Exception exc)
        {
            failure = exc.Message;

            return false;
        }
        finally
        {
            _gate.Release();
        }
    }
}
