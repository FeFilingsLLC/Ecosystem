using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ES.Central.Ui
{
    /// <summary>
    /// One certificate as the TLS page shows it. PUBLIC MATERIAL ONLY — <see cref="Pem"/> is the
    /// certificate, and no host ever puts a private key in here.
    /// </summary>
    public sealed record EngineTlsCertificate(string Subject, string CommonName, string Fingerprint,
                                              DateTime NotAfter, bool IsCa, string Pem)
    {
        public int DaysLeft => (int)Math.Floor((NotAfter.ToUniversalTime() - DateTime.UtcNow).TotalDays);
    }

    /// <summary>This engine's listener certificate and the CA that signed it.</summary>
    public sealed record EngineTlsIdentity(EngineTlsCertificate Server, EngineTlsCertificate Authority,
                                           bool RestartRequired);

    /// <summary>The peers the engine's TLS listener accepts, and what the last change did.</summary>
    public sealed record EngineTrustList(List<EngineTlsCertificate> Peers, bool RestartRequired, string Message);

    /// <summary>
    /// Import and export of the engine's TLS certificates as .pem files.
    ///
    /// ⚠️ THE ENGINE OWNS THIS. The keyring is on its box, so it reads its own certificate and edits its
    /// own trust list; the console only carries the bytes. A page that read the keyring directly would
    /// work in the container stack and fail on every real deployment.
    /// </summary>
    public interface IEngineTlsHost
    {
        /// <summary>The engine's own certificate and the estate TLS CA. Null fields when absent.</summary>
        Task<EngineTlsIdentity> GetAsync();

        /// <summary>The peers in the engine's .authorized file.</summary>
        Task<EngineTrustList> ListAsync();

        /// <summary>Append one or more PEM certificates. Takes effect after an engine restart.</summary>
        Task<EngineTrustList> AddAsync(string pem);

        /// <summary>Remove one peer by fingerprint. Takes effect after an engine restart.</summary>
        Task<EngineTrustList> RemoveAsync(string fingerprint);
    }
}
