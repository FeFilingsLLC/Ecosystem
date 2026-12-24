using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ES.Central.Ui;

namespace ES.Web.Central.Harness
{
    /// <summary>
    /// The web console's answer to <see cref="IKbHost"/>: the existing REST client, behind the interface.
    ///
    /// Every call opens its own <see cref="KbApi"/>, exactly as the page did — the client owns an HTTP endpoint
    /// and disposing it is how the connection returns to the pool. Hoisting one to a field would leak a socket
    /// per navigation.
    /// </summary>
    public sealed class ServerKbHost : IKbHost
    {
        private readonly ServiceDirectory _directory;

        public ServerKbHost(ServiceDirectory directory) => _directory = directory;

        private KbApi Open()
        {
            KbApi api = KbApi.Open(_directory, out string error);

            // Open throws with the service's own words, so the page renders the refusal instead of a null ref.
            if (api == null)
                throw new InvalidOperationException(error);

            return api;
        }

        public async Task<(bool Write, string Reason)> CapabilitiesAsync()
        {
            using KbApi api = Open();

            return await api.CapabilitiesAsync();
        }

        public async Task<string> MapAsync()
        {
            using KbApi api = Open();

            return await api.MapAsync();
        }

        public async Task<List<KbDocument>> ManifestAsync()
        {
            using KbApi api = Open();

            return await api.ManifestAsync();
        }

        public async Task<KbStat> StatAsync(string path)
        {
            using KbApi api = Open();

            return await api.StatAsync(path);
        }

        public async Task<string> ReadAsync(string path)
        {
            using KbApi api = Open();

            return await api.ReadAsync(path);
        }

        public async Task<List<KbCommit>> RecentAsync(int limit = 30)
        {
            using KbApi api = Open();

            return await api.RecentAsync(limit);
        }

        public async Task<List<KbCommit>> HistoryAsync(string path)
        {
            using KbApi api = Open();

            return await api.HistoryAsync(path);
        }

        public async Task<string> RevisionAsync(string path, string revision)
        {
            using KbApi api = Open();

            return await api.RevisionAsync(path, revision);
        }

        public async Task<List<KbHit>> SearchAsync(string query, int k = 20)
        {
            using KbApi api = Open();

            return await api.SearchAsync(query, k);
        }

        public async Task<KbMediaLimits> MediaAsync()
        {
            using KbApi api = Open();

            (List<KbImage> images, long maxBytes, int maxDimension) = await api.MediaAsync();

            return new KbMediaLimits(images, maxBytes, maxDimension);
        }

        public async Task<KbMedia> ImageAsync(string path)
        {
            using KbApi api = Open();

            (byte[] bytes, string mime, string name) = await api.ImageAsync(path);

            return new KbMedia(bytes, mime, name);
        }

        /// <summary>
        /// A stored image's path already begins with the media directory ("media/x.png"), and the KB serves it at
        /// /media/&lt;that path minus the prefix&gt;. ⚠️ The service's own upload reply builds
        /// ![](/media/media/x.png) from the same value and 404s on itself — the console therefore builds the
        /// reference, and the service is left alone (verified against the live KB, not guessed).
        /// </summary>
        public string MediaUrl(string path) => "/kb/media/" + StripMedia(path);

        private static string StripMedia(string path) =>
            path != null && path.StartsWith("media/", StringComparison.Ordinal) ? path.Substring(6) : path;

        public async Task<KbWriteResult> WriteFileAsync(string path, string content, string baseSha, string message)
        {
            using KbApi api = Open();

            return await api.WriteFileAsync(path, content, baseSha, message);
        }

        public async Task<KbWriteResult> DeleteAsync(string path, string baseSha)
        {
            using KbApi api = Open();

            return await api.DeleteAsync(path, baseSha);
        }

        public async Task<KbWriteResult> MakeDirectoryAsync(string path)
        {
            using KbApi api = Open();

            return await api.MakeDirectoryAsync(path);
        }

        public async Task<KbWriteResult> MoveAsync(string from, string to)
        {
            using KbApi api = Open();

            return await api.MoveAsync(from, to);
        }

        public async Task<KbWriteResult> RevertAsync(string path, string revision)
        {
            using KbApi api = Open();

            return await api.RevertAsync(path, revision);
        }

        public async Task<KbWriteResult> UploadMediaAsync(string path, byte[] bytes, string mime, string note)
        {
            using KbApi api = Open();

            return await api.UploadMediaAsync(path, bytes, mime, note);
        }

        public async Task<KbWriteResult> DeleteMediaAsync(string path)
        {
            using KbApi api = Open();

            return await api.DeleteMediaAsync(path);
        }

        public async Task<KbAskSettings> GetAskSettingsAsync()
        {
            using KbApi api = Open();

            return ToRcl(await api.GetAskSettingsAsync());
        }

        public async Task<List<KbAskConnection>> ListAskConnectionsAsync()
        {
            using KbApi api = Open();

            return (await api.ListAskConnectionsAsync())
                .Select(c => new KbAskConnection { Id = c.Id, Name = c.Name, Model = c.Model })
                .ToList();
        }

        public async Task<KbAskSettings> SaveAskSettingsAsync(string host, int port, IEnumerable<string> connections)
        {
            using KbApi api = Open();

            return ToRcl(await api.SaveAskSettingsAsync(host, port, connections));
        }

        public async Task<List<KbAskCandidate>> ProbeAskCandidatesAsync(
            IEnumerable<(string Host, int Port, string Label)> candidates)
        {
            using KbApi api = Open();

            return (await api.ProbeAskCandidatesAsync(candidates))
                .Select(ToRcl)
                .ToList();
        }

        // Two sets of shapes for one payload: the REST client's, and the pages'. The mapping lives here and
        // nowhere else, so a field added to the store's JSON is added in one place per host.
        private static KbAskSettings ToRcl(KbApi.AskSettings settings) => new()
        {
            Host = settings.Host,
            Port = settings.Port,
            Connections = settings.Connections,
            FromFile = settings.FromFile,
            Reachable = settings.Reachable,
            Name = settings.Name,
            Version = settings.Version,
            // The tiers name each connection id, so a ladder that is re-read on a fresh page mount still shows
            // the model a connection resolves to instead of "unrecognised connection". Dropping it here made
            // the panel's fallback (KbAskPanel.KnownFor) unable ever to resolve an id.
            Tiers = settings.Tiers.Select(t => new KbAskTier
            {
                Rank = t.Rank,
                Id = t.Id,
                Name = t.Name,
                Model = t.Model
            }).ToList(),
            Candidates = settings.Candidates.Select(ToRcl).ToList()
        };

        private static KbAskCandidate ToRcl(KbApi.AskCandidate candidate) => new()
        {
            Host = candidate.Host,
            Port = candidate.Port,
            Reachable = candidate.Reachable,
            Name = candidate.Name,
            Version = candidate.Version,
            CheckedAt = candidate.CheckedAt
        };
    }
}
