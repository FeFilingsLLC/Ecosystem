using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ES.Central.Ui
{
    /// <summary>
    /// The knowledge base's shapes, as the pages see them.
    ///
    /// ⚠️ Named away from the protobufs on purpose. The hosts import the proto namespaces globally, so a type here
    /// that shares a name with a generated message is an ambiguity error in every file that names either.
    ///
    /// Mutated by an editor ⇒ class with settable properties, not a record. The ask settings are edited in place.
    /// </summary>
    public sealed record KbDocument(string Path, string Title, long Bytes);

    public sealed record KbStat(bool Exists, string Sha, long Bytes, long Mtime, bool Writable);

    public sealed record KbFileChange(string Status, string Path);

    public sealed record KbCommit(string Sha, string Short, string Author, string Date, string Subject,
                                  List<KbFileChange> Files);

    public sealed record KbHit(string Path, string Heading, string Snippet);

    public sealed record KbImage(string Path, long Bytes, string Mime, string Description);

    public sealed record KbWriteResult(string Action, string Path, string Sha, string Commit, string Message);

    /// <summary>What the store will take, so the page can refuse a 40 MB photo before spending the transfer.</summary>
    public sealed record KbMediaLimits(List<KbImage> Images, long MaxBytes, int MaxDimension);

    public sealed record KbMedia(byte[] Bytes, string Mime, string Name);

    public sealed class KbAskSettings
    {
        public string Host { get; set; } = "";
        public int Port { get; set; }
        public List<string> Connections { get; set; } = new();
        public bool FromFile { get; set; }
        public bool Reachable { get; set; }

        /// <summary>What the proxy called itself. Empty until a proxy is new enough to say.</summary>
        public string Name { get; set; } = "";

        public string Version { get; set; } = "";
        public List<KbAskTier> Tiers { get; set; } = new();

        /// <summary>Every address this KB has been asked about, with what answered and when.</summary>
        public List<KbAskCandidate> Candidates { get; set; } = new();
    }

    public sealed class KbAskConnection
    {
        public string Id { get; set; } = "";
        public string Name { get; set; }
        public string Model { get; set; }
    }

    public sealed class KbAskTier
    {
        public int Rank { get; set; }
        public string Id { get; set; } = "";
        public string Name { get; set; }
        public string Model { get; set; }
    }

    public sealed class KbAskCandidate
    {
        public string Host { get; set; } = "";
        public int Port { get; set; }
        public bool Reachable { get; set; }

        /// <summary>The proxy's own name, or the label the caller used for that address.</summary>
        public string Name { get; set; } = "";

        public string Version { get; set; } = "";
        public DateTime CheckedAt { get; set; }

        public string Endpoint => $"{Host}:{Port}";
    }

    /// <summary>
    /// Everything the KB pages ask of a host, one method per call the REST client already makes.
    ///
    /// ⚠️ MIRRORS KbApi ONE-FOR-ONE, deliberately. That client encodes the write protocol — a base SHA on every
    /// mutation, a 409 when someone else has moved the file — and a page that re-derived those rules would get
    /// them subtly wrong in one host and right in the other. The rules stay in one place per host.
    ///
    /// ⚠️ Probing is the KB's job, not the caller's: `ProbeAskCandidatesAsync` posts the addresses and the store
    /// dials them. A callback here would have made the phone responsible for a check the store already performs.
    /// </summary>
    public interface IKbHost
    {
        /// <summary>Whether this store accepts writes, and the store's own words when it does not.</summary>
        Task<(bool Write, string Reason)> CapabilitiesAsync();

        Task<string> MapAsync();

        Task<List<KbDocument>> ManifestAsync();

        Task<KbStat> StatAsync(string path);

        Task<string> ReadAsync(string path);

        Task<List<KbCommit>> RecentAsync(int limit = 30);

        Task<List<KbCommit>> HistoryAsync(string path);

        Task<string> RevisionAsync(string path, string revision);

        Task<List<KbHit>> SearchAsync(string query, int k = 20);

        Task<KbMediaLimits> MediaAsync();

        Task<KbMedia> ImageAsync(string path);

        /// <summary>
        /// Where a stored image can be fetched from, as a URL the page can put in an &lt;img&gt;.
        ///
        /// ⚠️ A HOST'S ANSWER, not a constant. The console has no route to the KB box, so it proxies through
        /// /kb/media/…; the phone holds a certificate and dials the KB directly. A page that hard-coded either
        /// one would show broken images in the other host.
        /// </summary>
        string MediaUrl(string path);

        Task<KbWriteResult> WriteFileAsync(string path, string content, string baseSha, string message);

        Task<KbWriteResult> DeleteAsync(string path, string baseSha);

        Task<KbWriteResult> MakeDirectoryAsync(string path);

        Task<KbWriteResult> MoveAsync(string from, string to);

        Task<KbWriteResult> RevertAsync(string path, string revision);

        Task<KbWriteResult> UploadMediaAsync(string path, byte[] bytes, string mime, string note);

        Task<KbWriteResult> DeleteMediaAsync(string path);

        Task<KbAskSettings> GetAskSettingsAsync();

        Task<List<KbAskConnection>> ListAskConnectionsAsync();

        Task<KbAskSettings> SaveAskSettingsAsync(string host, int port, IEnumerable<string> connections);

        Task<List<KbAskCandidate>> ProbeAskCandidatesAsync(IEnumerable<(string Host, int Port, string Label)> candidates);
    }
}
