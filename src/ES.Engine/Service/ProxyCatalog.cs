using ES.Proto.LLM;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ES.Engine.Service
{
    /// <summary>
    /// The LLM proxy services this engine is allowed to use.
    ///
    /// This is the engine's own list, and it is the only place an endpoint is
    /// named. An agent does not carry a URL of its own — it selects an entry from
    /// here by id — so changing where a proxy lives is one edit, and an agent
    /// cannot be pointed at something this engine knows nothing about.
    ///
    /// Stored in llmproxys.json beside agents.json, in the LLMConnection shape so
    /// a proxy service looks the same whether it is held by the proxy or by the
    /// engine that talks to it.
    ///
    /// (This file was previously written and parsed into a local variable that was
    /// then discarded: the list existed on disk and nowhere else.)
    /// </summary>
    internal class ProxyCatalog
    {
        #region Constants

        public const string FILE_NAME = "llmproxys.json";

        /// <summary>
        /// Seeded when there is no file. The proxy runs beside the engine in this
        /// estate, so the conventional address is a real one — the previous
        /// default pointed at 127.0.0.1:5000, where nothing has ever listened.
        /// </summary>
        public const string DEFAULT_ID = "llmproxy-local";

        public const string DEFAULT_URL = "http://127.0.0.1:59898";

        private static readonly Regex VALID_ID =
            new Regex(@"^[A-Za-z0-9_\-\.]{1,64}$", RegexOptions.Compiled);

        #endregion

        #region Members

        private readonly object _sync = new object();
        private readonly Dictionary<string, LLMConnection> _entries =
            new Dictionary<string, LLMConnection>(StringComparer.OrdinalIgnoreCase);
        private readonly string _directory;

        #endregion

        #region Properties

        public string Directory => _directory;

        public string FilePath => Path.Combine(_directory, FILE_NAME);

        #endregion

        #region Constructor

        public ProxyCatalog(string directory)
        {
            _directory = directory;
        }

        /// <summary>
        /// A catalog rooted at LocalAppData, beside agents.json.
        /// </summary>
        public static ProxyCatalog CreateDefault()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                return new ProxyCatalog(fs.LocalAppData);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to resolve the local app data folder for the proxy list", exc);

                return new ProxyCatalog(Path.Combine(Path.GetTempPath(), "appData"));
            }
        }

        #endregion

        #region Load and save

        /// <summary>
        /// Read the stored list. A missing file is seeded with the conventional
        /// local proxy; an unreadable one is reported and left alone rather than
        /// overwritten, because the entries in it are somebody's configuration.
        /// </summary>
        public int Load()
        {
            lock (_sync)
            {
                _entries.Clear();

                try
                {
                    if (!File.Exists(FilePath))
                    {
                        Logging.Warn($"No LLM proxy list at [{FilePath}]; seeding [{DEFAULT_ID}]");

                        _entries[DEFAULT_ID] = new LLMConnection()
                        {
                            Id = DEFAULT_ID,
                            Url = DEFAULT_URL
                        };

                        Save();

                        return _entries.Count;
                    }

                    string json = File.ReadAllText(FilePath);

                    if (string.IsNullOrWhiteSpace(json))
                        return 0;

                    LLMConnectionList parsed = LLMConnectionList.Parser.ParseJson(json);

                    foreach (LLMConnection entry in parsed.Cache)
                    {
                        if (entry == null || string.IsNullOrWhiteSpace(entry.Id))
                            continue;

                        _entries[entry.Id] = entry;
                    }
                }
                catch (Exception exc)
                {
                    Logging.Error($"Failed to read the LLM proxy list at [{FilePath}]", exc);
                }

                return _entries.Count;
            }
        }

        private void Save()
        {
            try
            {
                LLMConnectionList list = new LLMConnectionList();

                foreach (LLMConnection entry in _entries.Values.OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase))
                    list.Cache.Add(entry);

                AtomicFile.Write(FilePath, list.ToString());
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to save the LLM proxy list at [{FilePath}]", exc);
            }
        }

        #endregion

        #region Queries

        public List<LLMConnection> List()
        {
            lock (_sync)
                return _entries.Values.OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public LLMConnection Get(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return null;

            lock (_sync)
                return _entries.TryGetValue(id.Trim(), out LLMConnection entry) ? entry : null;
        }

        public bool Contains(string id) => Get(id) != null;

        #endregion

        #region Changes

        public bool TryAdd(LLMConnection entry, out string error)
        {
            error = null;

            if (!Validate(entry, out error))
                return false;

            lock (_sync)
            {
                if (_entries.ContainsKey(entry.Id))
                {
                    error = $"There is already an entry with id [{entry.Id}]";

                    return false;
                }

                _entries[entry.Id] = entry;
                Save();
            }

            return true;
        }

        public bool TryUpdate(LLMConnection entry, out string error)
        {
            error = null;

            if (!Validate(entry, out error))
                return false;

            lock (_sync)
            {
                if (!_entries.ContainsKey(entry.Id))
                {
                    error = $"No entry with id [{entry.Id}]";

                    return false;
                }

                _entries[entry.Id] = entry;
                Save();
            }

            return true;
        }

        /// <summary>
        /// Remove one entry. The id is validated first so a typo cannot look like
        /// a refusal.
        /// </summary>
        public bool TryDelete(string id, out string error)
        {
            error = null;

            if (string.IsNullOrWhiteSpace(id))
            {
                error = "An id is required";

                return false;
            }

            lock (_sync)
            {
                if (!_entries.Remove(id.Trim()))
                {
                    error = $"No entry with id [{id}]";

                    return false;
                }

                Save();
            }

            return true;
        }

        #endregion

        #region Validation

        /// <summary>
        /// An entry has to be usable: an id an agent can store, and a URL the
        /// proxy client can actually call. Enforced here rather than in the page,
        /// so the list cannot be broken from any client.
        /// </summary>
        public static bool Validate(LLMConnection entry, out string error)
        {
            error = null;

            if (entry == null)
            {
                error = "No entry was supplied";

                return false;
            }

            string id = entry.Id == null ? null : entry.Id.Trim();

            if (string.IsNullOrEmpty(id) || !VALID_ID.IsMatch(id))
            {
                error = "An id is required: 1-64 characters of letters, digits, dot, dash or underscore";

                return false;
            }

            if (!string.Equals(entry.Id, id, StringComparison.Ordinal))
                entry.Id = id;

            if (string.IsNullOrWhiteSpace(entry.Url))
            {
                error = "A URL is required";

                return false;
            }

            if (!Uri.TryCreate(entry.Url.Trim(), UriKind.Absolute, out Uri parsed)
                || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
            {
                error = $"The URL must be an absolute http or https address (got [{entry.Url}])";

                return false;
            }

            entry.Url = parsed.ToString().TrimEnd('/');

            // No model is required: an entry names a proxy SERVICE, and which of
            // its models an agent may use is chosen per agent. A model name here is
            // only a label for the list.
            entry.Model = (entry.Model ?? string.Empty).Trim();

            return true;
        }

        #endregion
    }
}