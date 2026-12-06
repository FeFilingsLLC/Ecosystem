using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using ES.Central.Ui;

namespace ES.Engine.CenterConsole.Services
{
    /// <summary>
    /// One connection profile: where this phone's services are, which one of each kind the pages drive, and which
    /// certificate it presents.
    ///
    /// ⚠️ A PROFILE IS NOT A SETTING. A phone belongs to more than one estate ("home", "work", "aws"), and the
    /// addresses, the certificate and later the trust anchor all change together with it. Keeping them in one
    /// object is what makes switching profiles mean something.
    ///
    /// Stored as JSON in <see cref="Preferences"/>: it holds no secret (the certificate lives in
    /// <see cref="DeviceCertificateStore"/>), so it does not need the Keystore.
    /// </summary>
    public sealed class DeviceProfile
    {
        public string Name { get; set; } = "home";

        /// <summary>The CA root this profile's servers are verified against, PEM. Empty = accept nothing.</summary>
        public string CaRootPem { get; set; } = string.Empty;

        /// <summary>The certificate this profile presents, by name in the device's certificate list.</summary>
        public string CertificateName { get; set; } = string.Empty;

        /// <summary>Rows per kind, keyed by the kind's name so the JSON stays readable.</summary>
        public Dictionary<string, List<ConsoleService>> Services { get; set; } = new();

        /// <summary>Which row each kind's pages drive, by id.</summary>
        public Dictionary<string, string> Active { get; set; } = new();
    }

    /// <summary>
    /// The device's profiles, persisted. One active at a time; the rest are kept so switching back is instant.
    ///
    /// This is deliberately simple: a JSON blob in <see cref="Preferences"/>, versioned by a schema integer so a
    /// later field does not require a reinstall. The heavy, secret part (the P12) lives in DeviceCertificateStore.
    /// </summary>
    public sealed class DeviceProfileStore
    {
        private const string Key = "cc.profiles.v1";

        private readonly object _sync = new();
        private DeviceProfiles _data;

        private sealed class DeviceProfiles
        {
            public int Schema { get; set; } = 1;
            public string ActiveName { get; set; } = "home";
            public List<DeviceProfile> Profiles { get; set; } = new();
        }

        public DeviceProfileStore()
        {
            Load();
        }

        private void Load()
        {
            try
            {
                string json = Preferences.Default.Get(Key, string.Empty);

                _data = string.IsNullOrWhiteSpace(json)
                    ? new DeviceProfiles()
                    : JsonSerializer.Deserialize<DeviceProfiles>(json) ?? new DeviceProfiles();
            }
            catch (Exception)
            {
                // A corrupt blob must not make the app unopenable: the operator re-enters an address.
                _data = new DeviceProfiles();
            }

            if (_data.Profiles.Count == 0)
                _data.Profiles.Add(new DeviceProfile { Name = "home" });
        }

        public IReadOnlyList<DeviceProfile> All => _data.Profiles;

        public DeviceProfile Active =>
            _data.Profiles.FirstOrDefault(p => p.Name == _data.ActiveName) ?? _data.Profiles[0];

        public void Save()
        {
            lock (_sync)
                Preferences.Default.Set(Key, JsonSerializer.Serialize(_data));
        }

        public void Activate(string name)
        {
            if (_data.Profiles.Any(p => p.Name == name))
            {
                _data.ActiveName = name;
                Save();
            }
        }

        public DeviceProfile Add(string name)
        {
            DeviceProfile existing = _data.Profiles.FirstOrDefault(p => p.Name == name);

            if (existing != null)
                return existing;

            DeviceProfile created = new() { Name = name };
            _data.Profiles.Add(created);
            Save();

            return created;
        }

        // ---- rows within a profile ----

        public static List<ConsoleService> Rows(DeviceProfile profile, ServiceKind kind)
        {
            string key = kind.ToString();

            if (!profile.Services.TryGetValue(key, out List<ConsoleService> rows))
                profile.Services[key] = rows = new List<ConsoleService>();

            return rows;
        }

        public static ConsoleService ActiveRow(DeviceProfile profile, ServiceKind kind)
        {
            List<ConsoleService> rows = Rows(profile, kind);

            if (profile.Active.TryGetValue(kind.ToString(), out string id))
            {
                ConsoleService hit = rows.FirstOrDefault(r => r.Id == id);

                if (hit != null)
                    return hit;
            }

            return rows.FirstOrDefault(r => r.Enabled) ?? rows.FirstOrDefault();
        }
    }
}
