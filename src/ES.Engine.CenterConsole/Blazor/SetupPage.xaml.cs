using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using ES.Central.Ui;
using ES.Engine.CenterConsole.Services;

namespace ES.Engine.CenterConsole.Blazor
{
    public partial class SetupPage : ContentPage
    {
        private readonly DeviceProfileStore _profiles;
        private readonly DeviceCertificateStore _certificates;
        private readonly DeviceCentralHost _host;

        public SetupPage(DeviceProfileStore profiles, DeviceCertificateStore certificates, DeviceCentralHost host)
        {
            InitializeComponent();

            _profiles = profiles;
            _certificates = certificates;
            _host = host;

            Load();
        }

        private DeviceProfile Profile => _profiles.Active;

        private void Load()
        {
            CaRoot.Text = Profile.CaRootPem ?? string.Empty;
            CertName.Text = Profile.CertificateName ?? string.Empty;

            EngineEnd.Text = Endpoint(ServiceKind.Engine);
            RoutineEnd.Text = Endpoint(ServiceKind.Routine);
            ProxyEnd.Text = Endpoint(ServiceKind.LlmProxy);
            BoardEnd.Text = Endpoint(ServiceKind.ProjectBoard);
            KbEnd.Text = Endpoint(ServiceKind.KnowledgeBase);

            Describe();
        }

        private string Endpoint(ServiceKind kind)
        {
            ConsoleService row = DeviceProfileStore.ActiveRow(Profile, kind);

            return row == null ? string.Empty : row.Endpoint;
        }

        private void Describe()
        {
            IReadOnlyList<DeviceCertificateInfo> all = _certificates.All;

            CertLabel.Text = all.Count == 0
                ? "none imported"
                : string.Join(" · ", all.Select(c => $"{c.Name}: {c.Subject}, {c.DaysLeft}d left"));
        }

        private async void OnImportClicked(object sender, EventArgs e)
        {
            try
            {
                FileResult picked = await FilePicker.Default.PickAsync(new PickOptions
                {
                    PickerTitle = "Choose the .p12 from the console's Credentials page"
                });

                if (picked == null)
                    return;

                await using Stream stream = await picked.OpenReadAsync();
                using MemoryStream memory = new();
                await stream.CopyToAsync(memory);

                DeviceCertificateInfo info = await _certificates.ImportAsync(
                    CertName.Text?.Trim(), memory.ToArray(), CertPassword.Text ?? string.Empty);

                Status.Text = info.Ok
                    ? $"imported {info.Name} — {info.Subject}, expires {info.NotAfter:yyyy-MM-dd}"
                    : info.Error;

                Status.TextColor = info.Ok ? Colors.Green : Colors.Red;

                if (info.Ok)
                {
                    Profile.CertificateName = info.Name;
                    _profiles.Save();

                    await _host.PrepareAsync();
                }

                Describe();
            }
            catch (Exception exc)
            {
                Status.Text = "import failed: " + exc.Message;
                Status.TextColor = Colors.Red;
            }
        }

        /// <summary>
        /// Read the estate CA anchor from a .pem file rather than asking for a paste.
        ///
        /// ⚠️ VALIDATE BEFORE SAVING. A PEM the parser cannot read is worse than no anchor: the profile saves
        /// happily, every dial then fails chain validation, and the message blames the server. Parsing here and
        /// reporting the subject and fingerprint gives the operator something to compare against the console's
        /// "Download CA .pem" row before they trust it.
        /// </summary>
        private async void OnImportCaClicked(object sender, EventArgs e)
        {
            try
            {
                FileResult picked = await FilePicker.Default.PickAsync(new PickOptions
                {
                    PickerTitle = "Choose the estate CA .pem"
                });

                if (picked == null)
                    return;

                string pem;

                await using (Stream stream = await picked.OpenReadAsync())
                using (StreamReader reader = new StreamReader(stream))
                    pem = await reader.ReadToEndAsync();

                if (string.IsNullOrWhiteSpace(pem) || !pem.Contains("-----BEGIN CERTIFICATE-----"))
                {
                    CaStatus.Text = "that file is not a PEM certificate — expected a -----BEGIN CERTIFICATE----- block";
                    CaStatus.TextColor = Colors.Red;

                    return;
                }

                using X509Certificate2 cert = X509Certificate2.CreateFromPem(pem);

                bool isCa = cert.Extensions["2.5.29.19"] is X509BasicConstraintsExtension constraints
                            && constraints.CertificateAuthority;

                CaRoot.Text = pem.Trim();
                Profile.CaRootPem = pem.Trim();
                _profiles.Save();

                CaStatus.Text = $"{(isCa ? "CA" : "leaf — NOT a CA")} · {cert.Subject} · expires {cert.NotAfter:yyyy-MM-dd}";
                CaStatus.TextColor = isCa ? Colors.Green : Colors.Orange;

                Describe();
            }
            catch (Exception exc)
            {
                CaStatus.Text = "import failed: " + exc.Message;
                CaStatus.TextColor = Colors.Red;
            }
        }

        private async void OnSaveClicked(object sender, EventArgs e)
        {
            Profile.CaRootPem = CaRoot.Text?.Trim();
            Profile.CertificateName = CertName.Text?.Trim();

            SetRow(ServiceKind.Engine, EngineEnd.Text);
            SetRow(ServiceKind.Routine, RoutineEnd.Text);
            SetRow(ServiceKind.LlmProxy, ProxyEnd.Text);
            SetRow(ServiceKind.ProjectBoard, BoardEnd.Text);
            SetRow(ServiceKind.KnowledgeBase, KbEnd.Text);

            _profiles.Save();

            // The profile changed under the host: drop cached channels so the next dial uses the new addresses and
            // the new trust anchor. A stale channel here is a page that keeps talking to the old box.
            foreach (ServiceKind kind in ServiceKinds.All)
                foreach (ConsoleService row in DeviceProfileStore.Rows(Profile, kind))
                    _host.Invalidate(row);

            await _host.PrepareAsync();

            Status.Text = "saved";
            Status.TextColor = Colors.Green;

            await Shell.Current.GoToAsync("//console");
        }

        /// <summary>Replace the single row a kind keeps, because setup is where a phone gets its addresses.</summary>
        private void SetRow(ServiceKind kind, string endpoint)
        {
            List<ConsoleService> rows = DeviceProfileStore.Rows(Profile, kind);

            if (string.IsNullOrWhiteSpace(endpoint))
            {
                rows.Clear();
                return;
            }

            int colon = endpoint.LastIndexOf(':');

            if (colon <= 0 || !int.TryParse(endpoint[(colon + 1)..], out int port) || port <= 0)
            {
                Status.Text = $"{kind}: expected host:port, got [{endpoint}]";
                Status.TextColor = Colors.Red;

                return;
            }

            string host = endpoint[..colon].Trim();

            // One row per kind on a phone: this screen is "where is home", not a service directory.
            rows.Clear();
            rows.Add(new ConsoleService { Label = host, Host = host, Port = port, Enabled = true });
        }
    }
}
