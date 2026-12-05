using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using ES.Proto.Engine;
using Grpc.Net.Client;

namespace ES.Projects
{
    /// <summary>
    /// One ES engine this board may call: a label, where it is, and whether it is offered.
    ///
    /// ⚠️ <see cref="Id"/> is what a card stores. Renaming the label must never move an assignment, and a
    /// host/port may change under an id — the engine on a box is replaced far more often than the id it is
    /// called by.
    /// </summary>
    public sealed class EngineRow
    {
        public string Id { get; set; } = "";
        public string Label { get; set; } = "";
        public string Host { get; set; } = "";
        public int Port { get; set; } = 9797;
        public bool Enabled { get; set; } = true;
        public string Note { get; set; } = "";

        /// <summary>True for the one engine the service was STARTED with (host/port in the environment).</summary>
        public bool IsDefault { get; set; }

        public string Endpoint => Host + ":" + Port;
    }

    /// <summary>
    /// The engines this board knows, and the one it was started with.
    ///
    /// ⚠️ WHY A FILE AND NOT A TABLE. This is connection configuration, not board content: it is the same
    /// category as the console's services list, it should be readable on the box with `cat`, and it must not
    /// appear in a board's audit trail as an event. It lives in the board's own data directory, so a
    /// delivery bundle is self-contained and needs no console.
    ///
    /// ⚠️ THE DEFAULT ENGINE IS NOT IN THE FILE. `BOARD_ENGINE_HOST`/`_PORT` are what the unit started
    /// with; storing a copy would let the two disagree, and the first thing to be wrong would be the box's
    /// own engine. It is always present, always enabled, and cannot be removed or edited here.
    /// </summary>
    public sealed class EngineDirectory
    {
        public const string DefaultId = "default";

        static readonly Regex Slug = new Regex("^[a-z0-9][a-z0-9-]{1,31}$", RegexOptions.Compiled);

        static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };

        readonly object _sync = new object();
        readonly string _path;
        readonly string _defaultHost;
        readonly int _defaultPort;

        public EngineDirectory(string dataDir, string defaultHost, int defaultPort)
        {
            _path = Path.Combine(dataDir, "engines.json");
            _defaultHost = string.IsNullOrWhiteSpace(defaultHost) ? "127.0.0.1" : defaultHost.Trim();
            _defaultPort = defaultPort > 0 ? defaultPort : 9797;
        }

        /// <summary>The engine the service was started with, then whatever has been added.</summary>
        public List<EngineRow> All()
        {
            lock (_sync)
            {
                List<EngineRow> rows = new List<EngineRow>
                {
                    new EngineRow
                    {
                        Id = DefaultId, Label = "this engine", Host = _defaultHost, Port = _defaultPort,
                        Enabled = true, Note = "the engine this board was started against (BOARD_ENGINE_HOST/_PORT)",
                        IsDefault = true
                    }
                };

                rows.AddRange(Read());

                foreach (EngineRow row in rows)
                    row.IsDefault = row.Id == DefaultId;

                return rows;
            }
        }

        public EngineRow Get(string id)
        {
            string wanted = Normalize(id);

            return All().FirstOrDefault(e => string.Equals(e.Id, wanted, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// The engine a card may name, or a refusal. Null/blank means the default engine, so every card
        /// written before this existed keeps meaning exactly what it meant.
        /// </summary>
        public EngineRow Require(string id)
        {
            string wanted = Normalize(id);
            EngineRow row = Get(wanted) ?? throw BoardStore.Refusal.Bad(
                $"there is no engine [{wanted}] — add it under Engines, or use [{DefaultId}]");

            if (!row.Enabled)
                throw BoardStore.Refusal.Bad($"engine [{row.Id}] is switched off — enable it under Engines");

            return row;
        }

        public EngineRow Add(EngineRow row)
        {
            if (row == null) throw BoardStore.Refusal.Bad("an engine needs a body");

            string id = Normalize(row.Id);

            if (!Slug.IsMatch(id))
                throw BoardStore.Refusal.Bad(
                    "an engine id is 2–32 characters of a-z, 0-9 and '-', starting with a letter or digit");

            if (id == DefaultId)
                throw BoardStore.Refusal.Bad(
                    $"[{DefaultId}] is the engine this service was started with; it already exists and is not edited here");

            lock (_sync)
            {
                List<EngineRow> rows = Read();

                if (rows.Any(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)))
                    throw BoardStore.Refusal.Conflict($"an engine [{id}] already exists");

                EngineRow created = new EngineRow
                {
                    Id = id,
                    Label = Label(row.Label, id),
                    Host = Host(row.Host),
                    Port = Port(row.Port),
                    Enabled = row.Enabled,
                    Note = (row.Note ?? "").Trim()
                };

                rows.Add(created);
                Write(rows);

                created.IsDefault = false;

                return created;
            }
        }

        public EngineRow Update(string id, EngineRow change)
        {
            string wanted = Normalize(id);

            if (wanted == DefaultId)
                throw BoardStore.Refusal.Bad(
                    "the default engine's address comes from the service's own environment (BOARD_ENGINE_HOST/_PORT); "
                    + "change the unit, not the file");

            lock (_sync)
            {
                List<EngineRow> rows = Read();
                EngineRow existing = rows.FirstOrDefault(r => string.Equals(r.Id, wanted, StringComparison.OrdinalIgnoreCase))
                                     ?? throw BoardStore.Refusal.NotFound($"there is no engine [{wanted}]");

                if (change == null) throw BoardStore.Refusal.Bad("an engine needs a body");

                existing.Label = Label(change.Label, existing.Id);
                existing.Host = Host(change.Host);
                existing.Port = Port(change.Port);
                existing.Enabled = change.Enabled;
                existing.Note = (change.Note ?? "").Trim();

                Write(rows);

                return existing;
            }
        }

        public void Remove(string id)
        {
            string wanted = Normalize(id);

            if (wanted == DefaultId)
                throw BoardStore.Refusal.Bad("the default engine cannot be removed — it is where this service started");

            lock (_sync)
            {
                List<EngineRow> rows = Read();
                int removed = rows.RemoveAll(r => string.Equals(r.Id, wanted, StringComparison.OrdinalIgnoreCase));

                if (removed == 0)
                    throw BoardStore.Refusal.NotFound($"there is no engine [{wanted}]");

                Write(rows);
            }
        }

        // ---------------------------------------------------------------- storage

        List<EngineRow> Read()
        {
            if (!File.Exists(_path))
                return new List<EngineRow>();

            try
            {
                Store store = JsonSerializer.Deserialize<Store>(File.ReadAllText(_path), Json);

                return store?.Engines ?? new List<EngineRow>();
            }
            catch (Exception exc)
            {
                // ⚠️ A file that will not parse is not "no engines": silently answering with an empty list
                // would make every card naming an engine look like it had been deleted.
                throw BoardStore.Refusal.Conflict(
                    $"engines.json could not be read ({exc.Message}) — fix or move {_path}; the board will not guess");
            }
        }

        void Write(List<EngineRow> rows)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path));

            string text = JsonSerializer.Serialize(new Store { Engines = rows }, Json);
            string temp = _path + ".tmp";

            File.WriteAllText(temp, text);

            try
            {
                // Engine addresses are not secrets, but the file is nobody else's business either.
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // A filesystem without unix modes is not a reason to refuse to save.
            }

            // Write-then-rename: a reader never sees half a list.
            File.Move(temp, _path, overwrite: true);
        }

        static string Normalize(string id) =>
            string.IsNullOrWhiteSpace(id) ? DefaultId : id.Trim().ToLowerInvariant();

        static string Label(string label, string id) =>
            string.IsNullOrWhiteSpace(label) ? id : label.Trim();

        static string Host(string host)
        {
            string trimmed = (host ?? "").Trim();

            if (trimmed.Length == 0)
                throw BoardStore.Refusal.Bad("an engine needs a host (an address or a container name)");

            if (trimmed.Contains('/') || trimmed.Contains(' '))
                throw BoardStore.Refusal.Bad($"engine host [{trimmed}] is an address, not a URL — no scheme, no path");

            return trimmed;
        }

        static int Port(int port) =>
            port > 0 && port <= 65535
                ? port
                : throw BoardStore.Refusal.Bad("an engine port is 1–65535");

        sealed class Store
        {
            public List<EngineRow> Engines { get; set; } = new List<EngineRow>();
        }
    }

    /// <summary>
    /// One gRPC channel per engine, kept for the life of the process.
    ///
    /// ⚠️ A channel is expensive and long-lived; building one per request is the leak the estate's service
    /// notes warn about. The cache is keyed by engine id, and an engine whose address is edited drops its
    /// channel — otherwise the board would keep talking to the old box while the page showed the new one.
    /// </summary>
    public sealed class EngineClients : IDisposable
    {
        readonly EngineDirectory _directory;
        readonly Dictionary<string, GrpcChannel> _channels = new Dictionary<string, GrpcChannel>(StringComparer.OrdinalIgnoreCase);
        readonly object _sync = new object();

        public EngineClients(EngineDirectory directory) => _directory = directory;

        public EngineRow Require(string engineId) => _directory.Require(engineId);

        public esengine.esengineClient Client(string engineId) => new esengine.esengineClient(Channel(engineId));

        public GrpcChannel Channel(string engineId)
        {
            EngineRow engine = _directory.Require(engineId);

            lock (_sync)
            {
                if (_channels.TryGetValue(engine.Id, out GrpcChannel existing))
                    return existing;

                GrpcChannel channel = GrpcChannel.ForAddress($"http://{engine.Host}:{engine.Port}");

                _channels[engine.Id] = channel;

                return channel;
            }
        }

        /// <summary>Forget a channel — after an address change, so the next call dials the new one.</summary>
        public void Invalidate(string engineId)
        {
            lock (_sync)
            {
                if (_channels.TryGetValue(engineId ?? EngineDirectory.DefaultId, out GrpcChannel channel))
                {
                    _channels.Remove(engineId ?? EngineDirectory.DefaultId);
                    channel.Dispose();
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                foreach (GrpcChannel channel in _channels.Values)
                    channel.Dispose();

                _channels.Clear();
            }
        }
    }
}
