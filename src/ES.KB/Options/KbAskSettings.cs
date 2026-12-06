using System.Text.Json;

namespace ES.KB.Options;

/// <summary>
/// Where /ask sends its question — editable at runtime, from the KB's own page or from the console.
///
/// ⚠️ WHY THIS EXISTS. The proxy address and the connection ids came from configuration only: to point
/// /ask at a different proxy, or to pick a different model, somebody had to edit a systemd unit and
/// restart the service. That made the ask path undeliverable — a shipped stack either inherited whoever
/// built it (a homelab address, which is how the delivered KB ended up naming its builder's LLM
/// connections in its own start-up log) or had nothing, with no way to set it from either UI.
///
/// The file lives beside the index, inside `.index/`, which the corpus's git does not track: the
/// knowledge base is a git working tree, and a setting written into it would appear as a document change
/// and be committed.
///
/// It OVERRIDES configuration rather than replacing it: a box configured the old way keeps working, and
/// the file only wins once somebody saves from a UI.
/// </summary>
public sealed class KbAskSettings
{
    private readonly object _sync = new();
    private readonly string _path;
    private readonly KbOptions _options;

    private DateTime _stamp = DateTime.MinValue;
    private long _length = -1;

    private string _host;
    private int _port;
    private List<string> _connections = new();
    private List<Candidate> _candidates = new();

    public KbAskSettings(KbOptions options)
    {
        _options = options;

        string directory = Path.GetDirectoryName(options.DatabasePath) ?? options.Root;

        Directory.CreateDirectory(directory);

        _path = Path.Combine(directory, "ask.json");

        _host = options.LlmProxyHost;
        _port = options.LlmProxyPort;
        _connections = options.AskConnectionIds.Count > 0
            ? new List<string>(options.AskConnectionIds)
            : (string.IsNullOrWhiteSpace(options.AskConnectionId)
                ? new List<string>()
                : new List<string> { options.AskConnectionId });

        ReloadIfChanged();
    }

    public string Path_ => _path;

    /// <summary>
    /// One proxy address this box has been asked about, and what answered when it was last checked.
    ///
    /// The list is kept rather than derived: an address is only meaningful from the box that dialled it (the
    /// same proxy is 127.0.0.1 to the console and a LAN address to this container), so the only address worth
    /// offering in a picker is one THIS box reached. Age is stored with it, because a list that cannot say when
    /// it was true is a list that lies quietly.
    /// </summary>
    public sealed record Candidate(string Host, int Port, bool Reachable, string Name, string Version,
                                   DateTime CheckedAtUtc);

    public sealed record Snapshot(string Host, int Port, IReadOnlyList<string> Connections, bool FromFile,
                                  IReadOnlyList<Candidate> Candidates);

    public Snapshot Current()
    {
        lock (_sync)
        {
            ReloadIfChanged();

            return new Snapshot(_host, _port, _connections.ToList(), File.Exists(_path), _candidates.ToList());
        }
    }

    /// <summary>Save and return what was saved. Refuses a value that could never work.</summary>
    public (bool ok, string? error, Snapshot? saved) Update(string host, int port, IEnumerable<string> connections)
    {
        host = (host ?? "").Trim();

        if (host.Length == 0 || host.Contains('/') || host.Contains(' '))
            return (false, "a proxy host is needed, with no scheme and no spaces", null);

        if (port < 1 || port > 65535)
            return (false, "the port must be between 1 and 65535", null);

        List<string> ids = (connections ?? Enumerable.Empty<string>())
            .Select(c => (c ?? "").Trim())
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        foreach (string id in ids)
        {
            if (id.Length > 64 || id.Any(c => !(char.IsLetterOrDigit(c) || c == '-' || c == '_')))
                return (false, $"'{id}' is not a connection id", null);
        }

        lock (_sync)
        {
            _host = host;
            _port = port;
            _connections = ids;
            _stamp = DateTime.MinValue;      // force the next read to take the file we are about to write

            try
            {
                string temporary = _path + ".writing";

                File.WriteAllText(temporary, JsonSerializer.Serialize(new FileShape
                {
                    Host = _host,
                    Port = _port,
                    Connections = _connections,
                    Candidates = _candidates
                }, new JsonSerializerOptions { WriteIndented = true }));

                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);

                File.Move(temporary, _path, overwrite: true);
            }
            catch (Exception exc)
            {
                return (false, "could not write the settings file: " + exc.Message, null);
            }

            Remember();

            return (true, null, new Snapshot(_host, _port, _connections.ToList(), true, _candidates.ToList()));
        }
    }

    /// <summary>How many addresses a box will remember. Enough for every proxy an estate is likely to run.</summary>
    private const int MaxCandidates = 32;

    /// <summary>
    /// Record what the last check found. Called with the results of a probe, in the order they were offered.
    /// Refuses to grow without bound and drops junk, but never invents a result: a candidate that did not answer
    /// is stored as unreachable with the time it was tried, not omitted.
    /// </summary>
    public (bool ok, string? error, Snapshot? saved) SaveCandidates(IEnumerable<Candidate> candidates)
    {
        List<Candidate> cleaned = (candidates ?? Enumerable.Empty<Candidate>())
            .Where(c => c != null)
            .Select(c => c with { Host = (c.Host ?? "").Trim(), Name = (c.Name ?? "").Trim(), Version = (c.Version ?? "").Trim() })
            .Where(c => c.Host.Length > 0 && !c.Host.Contains('/') && c.Port > 0 && c.Port <= 65535)
            .GroupBy(c => $"{c.Host}:{c.Port}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .ToList();

        lock (_sync)
        {
            // MERGE, do not replace. A check is a statement about the addresses it dialled, not about every
            // address this box has ever reached: replacing the list would let a console that only knows
            // 127.0.0.1 erase the LAN address this box actually uses — which is exactly how the first version of
            // this lost the working entry.
            List<Candidate> merged = _candidates.ToList();

            foreach (Candidate fresh in cleaned)
            {
                int at = merged.FindIndex(c => string.Equals($"{c.Host}:{c.Port}", $"{fresh.Host}:{fresh.Port}",
                                                            StringComparison.OrdinalIgnoreCase));

                if (at >= 0) merged[at] = fresh;
                else merged.Add(fresh);
            }

            _candidates = merged.Take(MaxCandidates).ToList();
            _stamp = DateTime.MinValue;

            try
            {
                string temporary = _path + ".writing";

                File.WriteAllText(temporary, JsonSerializer.Serialize(new FileShape
                {
                    Host = _host,
                    Port = _port,
                    Connections = _connections,
                    Candidates = _candidates
                }, new JsonSerializerOptions { WriteIndented = true }));

                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);

                File.Move(temporary, _path, overwrite: true);
            }
            catch (Exception exc)
            {
                return (false, "could not write the settings file: " + exc.Message, null);
            }

            Remember();

            return (true, null, new Snapshot(_host, _port, _connections.ToList(), true, _candidates.ToList()));
        }
    }

    private sealed class FileShape
    {
        public string Host { get; set; } = "";
        public int Port { get; set; }
        public List<string> Connections { get; set; } = new();
        public List<Candidate> Candidates { get; set; } = new();
    }

    /// <summary>Re-read when the file changed, so a save from another process is picked up without a restart.</summary>
    private void ReloadIfChanged()
    {
        try
        {
            var file = new FileInfo(_path);

            if (!file.Exists)
            {
                if (_stamp != DateTime.MinValue)
                {
                    // the file was deleted: fall back to configuration
                    _host = _options.LlmProxyHost;
                    _port = _options.LlmProxyPort;
                    _connections = _options.AskConnectionIds.Count > 0
                        ? new List<string>(_options.AskConnectionIds)
                        : (string.IsNullOrWhiteSpace(_options.AskConnectionId)
                            ? new List<string>()
                            : new List<string> { _options.AskConnectionId });

                    _candidates = new List<Candidate>();

                    _stamp = DateTime.MinValue;
                    _length = -1;
                }

                return;
            }

            if (file.LastWriteTimeUtc == _stamp && file.Length == _length) return;

            FileShape shape = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(_path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            if (shape != null && !string.IsNullOrWhiteSpace(shape.Host) && shape.Port > 0 && shape.Port <= 65535)
            {
                _host = shape.Host.Trim();
                _port = shape.Port;
                _connections = (shape.Connections ?? new List<string>())
                    .Select(c => (c ?? "").Trim()).Where(c => c.Length > 0).ToList();

                _candidates = (shape.Candidates ?? new List<Candidate>())
                    .Where(c => c != null && !string.IsNullOrWhiteSpace(c.Host) && c.Port > 0 && c.Port <= 65535)
                    .Take(MaxCandidates).ToList();
            }

            Remember();
        }
        catch (Exception)
        {
            // A broken file is not a reason to stop serving: keep the last good values.
        }
    }

    private void Remember()
    {
        try
        {
            var file = new FileInfo(_path);
            _stamp = file.Exists ? file.LastWriteTimeUtc : DateTime.MinValue;
            _length = file.Exists ? file.Length : -1;
        }
        catch (Exception)
        {
            _stamp = DateTime.MinValue;
            _length = -1;
        }
    }
}
