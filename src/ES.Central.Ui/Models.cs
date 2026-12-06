using System;
using System.Collections.Generic;

namespace ES.Central.Ui
{
    /// <summary>
    /// The five kinds of service the console fronts. They are independent: a box may run any subset, and
    /// binding them together made a routine-manager-only box impossible to add.
    /// </summary>
    public enum ServiceKind
    {
        Engine,
        Routine,
        LlmProxy,

        /// <summary>HTTP+JSON, not gRPC — probed with a GET on /health.</summary>
        ProjectBoard,

        /// <summary>HTTP+JSON on the box that owns the corpus.</summary>
        KnowledgeBase
    }

    /// <summary>
    /// One service instance the console can front. A plain data row: the pages render it, the host owns where
    /// it is stored and how it is reached.
    /// </summary>
    public class ConsoleService
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("n").Substring(0, 8);
        public string Label { get; set; } = "unnamed";
        public string Host { get; set; } = "127.0.0.1";
        public int Port { get; set; }

        /// <summary>Hidden from the picker when false, but kept — a box that is off is not a box that is gone.</summary>
        public bool Enabled { get; set; } = true;

        public string Note { get; set; } = string.Empty;

        /// <summary>
        /// Name of this service's bearer token, NOT the token. The value lives at
        /// ~/.secrets/harness/&lt;TokenSecret&gt;.token (0600), so several boards can each have their own
        /// credential while the console's list of addresses stays a list of addresses.
        /// </summary>
        public string TokenSecret { get; set; } = string.Empty;

        /// <summary>
        /// The keyed port, when this instance has one. Present means the console talks TLS and presents its
        /// own certificate; absent means the plaintext port, which is where every deployment starts.
        /// </summary>
        public int? TlsPort { get; set; }

        public string Endpoint => $"{Host}:{Port}";
        public string TlsEndpoint => TlsPort.HasValue ? $"{Host}:{TlsPort.Value}" : null;
    }

    /// <summary>What a probe found, in the words a table can show.</summary>
    public sealed record ProbeResult(string State, string CssClass, string Detail);

    /// <summary>
    /// One row in a directory listing. A copy of the engine's FileEntry, not the message itself: a page that
    /// renders a name and a date has no business holding a protobuf.
    /// </summary>
    public class FileRow
    {
        public string Name { get; set; } = string.Empty;

        /// <summary>The path to ask for this entry by — relative to the root it was listed under.</summary>
        public string Path { get; set; } = string.Empty;

        public bool IsDirectory { get; set; }

        /// <summary>Bytes for a file, 0 for a directory.</summary>
        public long Size { get; set; }

        /// <summary>Local time, already formatted by the service: the console shows it, nothing computes on it.</summary>
        public string Modified { get; set; } = string.Empty;

        /// <summary>True when the service refuses to let this path be read or written through the API.</summary>
        public bool Blocked { get; set; }

        public string BlockedReason { get; set; } = string.Empty;
    }

    /// <summary>One directory, as the service returned it. <see cref="Error"/> is set instead of throwing.</summary>
    public sealed record FileListing(string Path, string Parent, IReadOnlyList<FileRow> Entries,
                                     bool Truncated, int Total, IReadOnlyList<string> Roots = null,
                                     string Error = null)
    {
        public bool Ok => string.IsNullOrEmpty(Error);
    }

    /// <summary>The outcome of a write or a delete. A refusal is a result, not an exception.</summary>
    public sealed record FileOpResult(bool Ok, string Message);

    /// <summary>
    /// The board's bearer token as the host holds it. Write-only: the value is never returned, and the
    /// fingerprint is what lets two tokens be told apart without either being shown.
    /// </summary>
    public sealed record BoardTokenStatus(bool Set, string Fingerprint, string Path, string Mode, string Detail);

    /// <summary>
    /// Where an LLM connection actually points, and whether that is on this estate. The locality RULE is the
    /// estate's (ES.Proto.EndpointLocality), so it is answered by the host rather than re-implemented here —
    /// a page that guesses wrong tells a person their file stays local when it does not.
    /// </summary>
    public sealed record ConnectionLocality(string Url, bool IsLocal);

    /// <summary>
    /// How many of the active engine's skills have credentials configured. Absent (null) when it cannot be
    /// known — the overview renders nothing rather than claiming zero.
    /// </summary>
    public sealed record SkillSecretsSummary(int Configured, int Total);

    /// <summary>
    /// The per-kind facts a page needs that are not about transport: what to call the kind, and the port it
    /// listens on by default. Kept here so a page never has to know a port number.
    /// </summary>
    public static class ServiceKinds
    {
        public static string Title(ServiceKind kind) => kind switch
        {
            ServiceKind.Engine => "Engines",
            ServiceKind.Routine => "Routine managers",
            ServiceKind.LlmProxy => "LLM proxies",
            ServiceKind.ProjectBoard => "Project boards",
            _ => "Knowledge bases"
        };

        public static int DefaultPort(ServiceKind kind) => kind switch
        {
            ServiceKind.Engine => 9797,
            ServiceKind.Routine => 59797,
            ServiceKind.LlmProxy => 59898,
            ServiceKind.ProjectBoard => 59796,
            _ => 8711
        };

        /// <summary>These two speak HTTP+JSON, not gRPC — a Ping RPC would always fail.</summary>
        public static bool IsHttpKind(ServiceKind kind) =>
            kind == ServiceKind.ProjectBoard || kind == ServiceKind.KnowledgeBase;

        /// <summary>
        /// Each HTTP service publishes its liveness check at its own path: the board under /api/v1/health,
        /// the KB at /health. The path is part of the contract, so it lives beside the kind.
        /// </summary>
        public static string HealthPath(ServiceKind kind) =>
            kind == ServiceKind.ProjectBoard ? "/api/v1/health" : "/health";

        public static IReadOnlyList<ServiceKind> All { get; } = new[]
        {
            ServiceKind.Engine, ServiceKind.Routine, ServiceKind.LlmProxy,
            ServiceKind.ProjectBoard, ServiceKind.KnowledgeBase
        };
    }
}
