using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ES.Central.Ui;

namespace ES.Web.Central.Harness
{
    /// <summary>
    /// Every service the console knows, in three independent lists, plus which one each page is looking at.
    ///
    /// Selection is PER KIND on purpose: switching which proxy you are editing must not silently change which
    /// engine the Engine page is showing. Last used wins and is persisted, because the console is
    /// single-operator and re-picking the same box on every visit is friction with no benefit.
    /// </summary>
    public sealed class ServiceDirectory
    {
        private readonly object _sync = new object();
        private readonly string _path;

        public List<ConsoleService> Engines { get; private set; } = new List<ConsoleService>();
        public List<ConsoleService> Routines { get; private set; } = new List<ConsoleService>();
        public List<ConsoleService> Proxies { get; private set; } = new List<ConsoleService>();

        public List<ConsoleService> Boards { get; private set; } = new List<ConsoleService>();

        public List<ConsoleService> KnowledgeBases { get; private set; } = new List<ConsoleService>();

        /// <summary>Last used service per kind, by id.</summary>
        public Dictionary<string, string> Selection { get; private set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public ServiceDirectory(IOptions<HarnessOptions> options)
        {
            _path = Environment.GetEnvironmentVariable("HARNESS_SERVICES_FILE") is string custom
                    && custom.Length > 0
                ? custom
                : "/rt/appData/console_services.json";

            Load(options.Value);
        }

        public List<ConsoleService> For(ServiceKind kind) => kind switch
        {
            ServiceKind.Engine => Engines,
            ServiceKind.Routine => Routines,
            ServiceKind.LlmProxy => Proxies,
            ServiceKind.ProjectBoard => Boards,
            _ => KnowledgeBases
        };

        public ConsoleService Active(ServiceKind kind)
        {
            List<ConsoleService> list = For(kind);

            if (Selection.TryGetValue(kind.ToString(), out string id))
            {
                ConsoleService hit = list.FirstOrDefault(s => s.Id == id);
                if (hit != null)
                    return hit;
            }

            return list.FirstOrDefault(s => s.Enabled) ?? list.FirstOrDefault();
        }

        public void Select(ServiceKind kind, string id)
        {
            Selection[kind.ToString()] = id;
            Save();
        }

        public void Add(ServiceKind kind, ConsoleService service)
        {
            if (string.IsNullOrWhiteSpace(service.Id))
                service.Id = Guid.NewGuid().ToString("n").Substring(0, 8);

            For(kind).Add(service);
            Save();
        }

        public void Remove(ServiceKind kind, string id)
        {
            For(kind).RemoveAll(s => s.Id == id);

            if (Selection.TryGetValue(kind.ToString(), out string current) && current == id)
                Selection.Remove(kind.ToString());

            Save();
        }

        private static bool IsLoopback(string host) =>
            string.IsNullOrWhiteSpace(host)
            || host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("::1", StringComparison.OrdinalIgnoreCase);

        private void Load(HarnessOptions seed)
        {
            try
            {
                if (File.Exists(_path))
                {
                    DirectoryFile file = JsonSerializer.Deserialize<DirectoryFile>(File.ReadAllText(_path),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                    if (file != null)
                    {
                        Engines = file.Engines ?? new List<ConsoleService>();
                        Routines = file.Routines ?? new List<ConsoleService>();
                        Proxies = file.Proxies ?? new List<ConsoleService>();
                        Boards = file.Boards ?? new List<ConsoleService>();
                        KnowledgeBases = file.KnowledgeBases ?? new List<ConsoleService>();
                        Selection = new Dictionary<string, string>(
                            file.Selection ?? new Dictionary<string, string>(),
                            StringComparer.OrdinalIgnoreCase);
                    }
                }
                else
                {
                    MigrateFromHarnessFile();
                }
            }
            catch (Exception exc)
            {
                Console.Error.WriteLine($"[services] could not read {_path}: {exc.Message}");
            }

            // A row this code seeded itself, still pointing at loopback, in a deployment that has declared
            // somewhere else for the board to be: a container stack. 127.0.0.1 inside the console container
            // is the console, so that row could never have worked — and the row is OURS (`local-board`), not
            // one the operator wrote, so fixing it here is a migration, not an edit of their data. Any other
            // row, or a deployment that declares nothing, is left exactly as it is.
            if (!IsLoopback(seed.BoardHost))
            {
                foreach (ConsoleService row in Boards.Where(b => b.Id == "local-board" && IsLoopback(b.Host)))
                {
                    Console.Error.WriteLine($"[services] board row [{row.Id}] pointed at {row.Host}:{row.Port}; this deployment declares {seed.BoardHost}:{seed.BoardPort}");

                    row.Host = seed.BoardHost;
                    row.Port = seed.BoardPort;

                    Save();
                }
            }

            // Seeded once, and editable/removable from /services like any other row.
            if (Boards.Count == 0)
                Boards.Add(new ConsoleService
                {
                    Id = "local-board", Label = "this box", Host = seed.BoardHost, Port = seed.BoardPort,
                    Note = "project board (HTTP+JSON)",
                    TokenSecret = "board-local"
                });

            // The row this code used to add here named the estate's knowledge base and its LAN address, so every
            // delivered stack opened on a KB that lives in our house. Seed it from configuration instead, and
            // repair the row we seeded: it is ours (ids below), not one an operator typed.
            if (!IsLoopback(seed.KbHost))
            {
                foreach (ConsoleService row in KnowledgeBases.Where(k => k.Id is "orin-kb" or "local-kb"
                                         && !string.Equals(k.Host, seed.KbHost, StringComparison.OrdinalIgnoreCase)))
                {
                    Console.Error.WriteLine($"[services] kb row [{row.Id}] pointed at {row.Host}:{row.Port}; this deployment declares {seed.KbHost}:{seed.KbPort}");

                    row.Id = "local-kb";
                    row.Label = "this box";
                    row.Host = seed.KbHost;
                    row.Port = seed.KbPort;

                    Save();
                }
            }

            if (KnowledgeBases.Count == 0)
                KnowledgeBases.Add(new ConsoleService
                {
                    Id = "local-kb", Label = "this box", Host = seed.KbHost, Port = seed.KbPort,
                    Note = "knowledge base where the corpus lives (HTTP+JSON)"
                });

            if (Engines.Count == 0 && Routines.Count == 0 && Proxies.Count == 0)
            {
                // Seed all three from the old single-harness configuration: an existing install keeps working
                // and the operator sees the shape of the new model immediately.
                Engines.Add(new ConsoleService { Id = "local-engine", Label = "this box", Host = seed.EngineHost, Port = seed.EnginePort, Note = "seeded from appsettings.json" });
                Routines.Add(new ConsoleService { Id = "local-routine", Label = "this box", Host = seed.RoutineHost, Port = seed.RoutinePort, Note = "seeded from appsettings.json" });
                Proxies.Add(new ConsoleService { Id = "local-proxy", Label = "this box", Host = seed.LlmProxyHost, Port = seed.LlmProxyPort, Note = "seeded from appsettings.json" });

                Save();
            }
        }

        /// <summary>
        /// The pre-2026-11-11 file held triples. Explode each into three independent rows so nothing has to be
        /// retyped, then leave the old file alone (it is the only record of what was there).
        /// </summary>
        private void MigrateFromHarnessFile()
        {
            string legacy = "/rt/appData/harness_servers.json";

            if (!File.Exists(legacy))
                return;

            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(legacy));

                if (!document.RootElement.TryGetProperty("Servers", out JsonElement servers)
                    || servers.ValueKind != JsonValueKind.Array)
                    return;

                foreach (JsonElement server in servers.EnumerateArray())
                {
                    string label = server.TryGetProperty("Name", out JsonElement name) ? name.GetString() : "migrated";

                    double Read(string property, double fallback) =>
                        server.TryGetProperty(property, out JsonElement value) && value.TryGetDouble(out double parsed)
                            ? parsed : fallback;

                    string ReadHost(string property, string fallback) =>
                        server.TryGetProperty(property, out JsonElement value) ? value.GetString() ?? fallback : fallback;

                    Engines.Add(new ConsoleService
                    {
                        Label = label, Host = ReadHost("EngineHost", "127.0.0.1"),
                        Port = (int)Read("EnginePort", 9797), Note = "migrated from harness_servers.json"
                    });

                    Routines.Add(new ConsoleService
                    {
                        Label = label, Host = ReadHost("RoutineHost", "127.0.0.1"),
                        Port = (int)Read("RoutinePort", 59797), Note = "migrated from harness_servers.json"
                    });

                    Proxies.Add(new ConsoleService
                    {
                        Label = label, Host = ReadHost("LlmProxyHost", "127.0.0.1"),
                        Port = (int)Read("LlmProxyPort", 59898), Note = "migrated from harness_servers.json"
                    });
                }

                Console.Error.WriteLine($"[services] migrated {servers.GetArrayLength()} harness(es) from {legacy}");
                Save();
            }
            catch (Exception exc)
            {
                Console.Error.WriteLine($"[services] could not migrate {legacy}: {exc.Message}");
            }
        }

        public void Save()
        {
            lock (_sync)
            {
                try
                {
                    string dir = Path.GetDirectoryName(_path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    string tmp = _path + ".tmp";

                    File.WriteAllText(tmp, JsonSerializer.Serialize(new DirectoryFile
                    {
                        Engines = Engines,
                        Routines = Routines,
                        Proxies = Proxies,
                        Boards = Boards,
                        KnowledgeBases = KnowledgeBases,
                        Selection = Selection
                    }, new JsonSerializerOptions { WriteIndented = true }));

                    File.Move(tmp, _path, overwrite: true);
                }
                catch (Exception exc)
                {
                    Console.Error.WriteLine($"[services] could not save {_path}: {exc.Message}");
                }
            }
        }

        private sealed class DirectoryFile
        {
            public List<ConsoleService> Engines { get; set; }
            public List<ConsoleService> Routines { get; set; }
            public List<ConsoleService> Proxies { get; set; }
            public List<ConsoleService> Boards { get; set; }
            public List<ConsoleService> KnowledgeBases { get; set; }
            public Dictionary<string, string> Selection { get; set; }
        }
    }
}
