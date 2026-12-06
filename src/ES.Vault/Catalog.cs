using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fe.Core.Interfaces.S3;

namespace ES.Vault;

/// <summary>One live document, as the vestry recorded it when it was filed.</summary>
public sealed class CatalogEntry
{
    public string Key { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Bytes { get; set; }
    public string ContentType { get; set; } = "";
    public string SourceName { get; set; } = "";
    public string Category { get; set; } = "";
    public string DocDate { get; set; } = "";
    public string UploadedUtc { get; set; } = "";
    public string UploadedBy { get; set; } = "";
}

/// <summary>
/// The catalog: what the vault believes it holds, with a SHA-256 per document.
///
/// ⚠️ It is a SECOND record of the bucket, and that is the point rather than a smell: a listing can
/// tell you an object exists, but not that it is still the document that was filed. The hash is what
/// turns "there is a file called operating-agreement.pdf" into "this is the file we filed". The
/// catalog is the claim; <c>/verify</c> is the proof that re-reads every object and compares.
/// </summary>
public sealed class Catalog
{
    public int Version { get; set; } = 1;

    public string UpdatedUtc { get; set; } = "";

    public List<CatalogEntry> Entries { get; set; } = new();

    public CatalogEntry Find(string key)
        => Entries.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.Ordinal));
}

/// <summary>
/// Read-modify-write over one JSON object in the bucket, serialised by a process-wide gate.
///
/// ⚠️ It is a single object, not a row per document, because a JSON object cannot be appended to in
/// S3 — and two uploads in the same second would then lose one of the two entries. One lock over one
/// document is honest about the limit: this vault has one process, and a second instance would need
/// a different design rather than a bigger lock.
/// </summary>
internal sealed class CatalogStore
{
    private readonly IS3Client _store;
    private readonly string _bucket;
    private readonly string _key;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private static readonly JsonSerializerOptions Format = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    internal CatalogStore(IS3Client store, string bucket, string key)
    {
        _store = store;
        _bucket = bucket;
        _key = key;
    }

    /// <summary>What the catalog says. An unreadable or absent catalog reads as EMPTY, never as null.</summary>
    internal Catalog Load()
    {
        try
        {
            using MemoryStream buffer = new MemoryStream();

            if (!_store.Get(_key, _bucket, buffer).Ok)
                return new Catalog();

            buffer.Position = 0;

            return JsonSerializer.Deserialize<Catalog>(buffer, Format) ?? new Catalog();
        }
        catch (Exception)
        {
            // A corrupt catalog must not take the vault down: the bucket is still the records, and
            // /verify reports every object the catalog does not know about.
            return new Catalog();
        }
    }

    /// <summary>Apply one change under the gate. Returns false when the catalog could not be written.</summary>
    internal bool Change(Action<Catalog> change, out string failure)
    {
        _gate.Wait();

        try
        {
            Catalog catalog = Load();

            change(catalog);

            catalog.UpdatedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

            byte[] json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(catalog, Format));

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

/// <summary>
/// A write-only stream that hashes what is written through it and keeps nothing.
///
/// ⚠️ Used instead of downloading a document to disk to hash it: verification reads every object in
/// the bucket, and a 100 MB scan written to /tmp on a box that is 77 % full is a way to fill a disk
/// while proving the disk still has room. CopyTo writes, Flush is a no-op, and the digest is final
/// because SHA-256 is not block-cipher padding.
/// </summary>
internal sealed class HashSink : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long _bytes;

    internal long Bytes => _bytes;

    internal string Digest()
        => Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _bytes;

    public override long Position
    {
        get => _bytes;
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        _hash.AppendData(buffer, offset, count);
        _bytes += count;
    }

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _hash.Dispose();

        base.Dispose(disposing);
    }
}
