using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace ES.Engine.Service
{
    /// <summary>
    /// The five facts a default system prompt states about the machine the engine runs on — operating
    /// system, memory available, CPU architecture, IP address, hostname — and, for each, HOW THE ENGINE
    /// KNOWS IT (the machine's own answer, or a container's answer standing in for the machine's).
    ///
    /// ⚠️ WHY THE LABEL IS AS IMPORTANT AS THE VALUE. A container answers every one of these questions
    /// with the CONTAINER's answer and presents it as the box's:
    ///   * the IP address is the container's on the compose network (172.18.0.x), not the address of the
    ///     host the owner calls the machine — an agent handed that address reasons about the estate
    ///     wrongly, as an ssh target, a firewall rule or a vhost;
    ///   * MEMORY AVAILABLE read naively is /proc/meminfo, which is the HOST's total and is not
    ///     namespaced, so a 2 GiB cgroup limit inside a 64 GiB box reads as 64 GiB;
    ///   * the hostname is the container id (8c5ffc5f0320) unless compose names it;
    ///   * the OS is the image's — right in kind, wrong in detail — while the KERNEL is the host's.
    /// A fact an agent cannot check is a fact it will act on confidently, so each fact is reported as a
    /// value PLUS an origin (<see cref="ORIGIN_BOX"/> / <see cref="ORIGIN_CONTAINER"/> /
    /// <see cref="ORIGIN_UNKNOWN"/>), and a value that could not be read becomes
    /// <see cref="UNKNOWN_VALUE"/> rather than an exception — the prompt must still build on a box with
    /// no /etc, no route, or an odd container.
    ///
    /// ⚠️ THE SPLIT: <see cref="Assemble"/> and <see cref="Describe"/> are PURE — they are functions of a
    /// <see cref="MachineReadings"/> and nothing else, so every rule (the cgroup limit that differs from
    /// the host's total, the container labels, a fact that is missing) is exercised by the unit suite with
    /// no box around it, in the AgentLimits.cs / EngineMemory.cs style. Exactly ONE place reads the
    /// machine: <see cref="Read"/>, whose whole body is try/catch — a fact's absence may never break a
    /// run — and the one line the prompt builds from is <see cref="ForPrompt"/>.
    ///
    /// ⚠️ FRAMEWORK: ES.Engine targets netstandard2.0, checked before choosing an API. What the runtime
    /// GIVES here: <see cref="RuntimeInformation.OSArchitecture"/> and
    /// <see cref="RuntimeInformation.OSDescription"/> (System.Runtime.InteropServices),
    /// <see cref="Environment.MachineName"/> and <see cref="NetworkInterface"/>.GetAllNetworkInterfaces
    /// (System.Net.NetworkInformation). What it does NOT give: <c>GC.GetGCMemoryInfo</c> is .NET Core
    /// only (CS0117 on netstandard2.0 — verified by compiling it), so there is no total-RAM API from the
    /// runtime; <see cref="Environment.WorkingSet"/> is this PROCESS's working set and
    /// <see cref="GC.GetTotalMemory"/> is the managed heap, neither of which is memory AVAILABLE. So the
    /// total is read from /proc/meminfo and the limit from the cgroup files, and on a non-Linux box the
    /// memory fact is an explicit unknown rather than a wrong number. No new package reference.
    /// </summary>
    internal static class EngineBoxFacts
    {
        /// <summary>The value every fact carries when it could not be read.</summary>
        internal const string UNKNOWN_VALUE = "unknown";

        /// <summary>The value is the machine's own — true of the box the engine runs on.</summary>
        internal const string ORIGIN_BOX = "box";

        /// <summary>The value is the container's, standing in for the machine's.</summary>
        internal const string ORIGIN_CONTAINER = "container";

        /// <summary>Nothing could be read, or nothing could be concluded — say so, do not guess.</summary>
        internal const string ORIGIN_UNKNOWN = "unknown";

        /// <summary>The evidence line when no container marker was found.</summary>
        internal const string EVIDENCE_NONE = "no container marker found";

        // ---------------------------------------------------------------------------------------------
        // The answer
        // ---------------------------------------------------------------------------------------------

        /// <summary>One fact: the value, who it describes, and why the engine believes it.</summary>
        internal sealed class BoxFact
        {
            private BoxFact(string value, string origin, string note)
            {
                Value = value;
                Origin = origin;
                Note = note ?? string.Empty;
            }

            /// <summary>The fact itself, or <see cref="UNKNOWN_VALUE"/>.</summary>
            internal string Value { get; }

            /// <summary><see cref="ORIGIN_BOX"/>, <see cref="ORIGIN_CONTAINER"/> or <see cref="ORIGIN_UNKNOWN"/>.</summary>
            internal string Origin { get; }

            /// <summary>Why — the qualifier a reader needs before believing the value.</summary>
            internal string Note { get; }

            /// <summary>Whether this fact has no value at all.</summary>
            internal bool IsUnknown => Origin == ORIGIN_UNKNOWN || Value == UNKNOWN_VALUE;

            internal static BoxFact Box(string value, string note) =>
                string.IsNullOrEmpty(value) ? Unknown("the machine did not say") : new BoxFact(value, ORIGIN_BOX, note);

            internal static BoxFact Container(string value, string note) =>
                string.IsNullOrEmpty(value) ? Unknown("the container did not say") : new BoxFact(value, ORIGIN_CONTAINER, note);

            internal static BoxFact Unknown(string note) => new BoxFact(UNKNOWN_VALUE, ORIGIN_UNKNOWN, note);

            /// <summary>The one line this fact renders as inside the prompt's description.</summary>
            internal string Line(string key)
            {
                StringBuilder sb = new StringBuilder();
                sb.Append(key).Append(": ").Append(Value).Append(" [").Append(Origin);
                if (!string.IsNullOrWhiteSpace(Note))
                    sb.Append(": ").Append(Note);
                sb.Append(']');

                return sb.ToString();
            }
        }

        /// <summary>The assembled answer: the container verdict, its evidence, and the five facts.</summary>
        internal sealed class BoxFacts
        {
            /// <summary>Whether this process is running inside a container.</summary>
            internal bool InContainer { get; set; }

            /// <summary>
            /// Whether the container verdict could be reached at all. ⚠️ An answer with nothing read
            /// says "unknown", not "no": "no container marker found" and "could not look" are different
            /// claims, and only one of them is true of a box that could not be read.
            /// </summary>
            internal bool ContainerVerdictKnown { get; set; } = true;

            /// <summary>How that was concluded — a marker, or <see cref="EVIDENCE_NONE"/>.</summary>
            internal string ContainerEvidence { get; set; }

            internal BoxFact OperatingSystem { get; set; }
            internal BoxFact MemoryAvailable { get; set; }
            internal BoxFact CpuArchitecture { get; set; }
            internal BoxFact IpAddress { get; set; }
            internal BoxFact Hostname { get; set; }
        }

        /// <summary>
        /// The raw readings from this machine, and nothing but strings and numbers — the seam that lets
        /// <see cref="Assemble"/> be tested against a 64 GiB box with a 2 GiB cgroup limit, a box with no
        /// /etc, or a container with no address, without any of those existing.
        /// </summary>
        internal sealed class MachineReadings
        {
            /// <summary>/.dockerenv exists (docker's and podman's marker).</summary>
            internal bool DockerEnvFile { get; set; }

            /// <summary>/.containerenv or /run/.containerenv exists (podman's, systemd-nspawn's).</summary>
            internal bool ContainerEnvFile { get; set; }

            /// <summary>The content of /proc/self/cgroup.</summary>
            internal string ProcSelfCgroup { get; set; }

            /// <summary>The environment variable <c>container</c> (systemd sets it: docker, podman, lxc…).</summary>
            internal string ContainerEnv { get; set; }

            /// <summary>The environment variable <c>DOTNET_RUNNING_IN_CONTAINER</c>.</summary>
            internal string DotnetRunningInContainer { get; set; }

            /// <summary>The content of /proc/meminfo — the HOST's totals, not namespaced.</summary>
            internal string Meminfo { get; set; }

            /// <summary>The content of the cgroup v2 <c>memory.max</c> this process is under, when there is one.</summary>
            internal string CgroupMemoryMax { get; set; }

            /// <summary>The content of the cgroup v1 <c>memory.limit_in_bytes</c>, when there is one.</summary>
            internal string CgroupLimitV1 { get; set; }

            /// <summary>The content of /etc/os-release.</summary>
            internal string OsRelease { get; set; }

            /// <summary>The content of /proc/sys/kernel/osrelease — the running kernel release.</summary>
            internal string KernelRelease { get; set; }

            /// <summary><see cref="RuntimeInformation.OSArchitecture"/>.ToString(), or null.</summary>
            internal string OsArchitecture { get; set; }

            /// <summary><see cref="Environment.MachineName"/>, or null.</summary>
            internal string MachineName { get; set; }

            /// <summary>Every up, non-loopback interface's IPv4 addresses.</summary>
            internal IList<AddressCandidate> Addresses { get; set; }

            /// <summary>The content of /proc/net/route — used to pick the address on the default route.</summary>
            internal string ProcNetRoute { get; set; }
        }

        /// <summary>One IPv4 address and the interface it is on.</summary>
        internal sealed class AddressCandidate
        {
            internal AddressCandidate(string networkInterface, string address)
            {
                Interface = networkInterface ?? string.Empty;
                Address = address ?? string.Empty;
            }

            internal string Interface { get; }
            internal string Address { get; }
        }

        // ---------------------------------------------------------------------------------------------
        // The one line the prompt builds from, and the one place the machine is read
        // ---------------------------------------------------------------------------------------------

        /// <summary>
        /// THE LINE the default system prompt interpolates (#47): read this machine, assemble the facts,
        /// render them. Never throws — a fact that cannot be read is reported as
        /// <see cref="UNKNOWN_VALUE"/> and the prompt still builds.
        /// </summary>
        internal static string ForPrompt() => Describe(Assemble(Read()));

        /// <summary>
        /// ⚠️ THE ONE EDGE: the only code in this file that touches the machine. Every read is guarded —
        /// no route, no /etc, no cgroup filesystem, a missing or unreadable file, an odd container: the
        /// reading is simply absent and the fact becomes an explicit unknown. Nothing here may throw into
        /// the builder of a system prompt.
        /// </summary>
        internal static MachineReadings Read()
        {
            MachineReadings r = new MachineReadings();

            try
            {
                r.DockerEnvFile = FileExists("/.dockerenv");
                r.ContainerEnvFile = FileExists("/.containerenv") || FileExists("/run/.containerenv");
                r.ContainerEnv = SafeEnv("container");
                r.DotnetRunningInContainer = SafeEnv("DOTNET_RUNNING_IN_CONTAINER");

                r.ProcSelfCgroup = TryReadText("/proc/self/cgroup");
                r.Meminfo = TryReadText("/proc/meminfo");
                r.OsRelease = TryReadText("/etc/os-release");
                r.KernelRelease = TryReadText("/proc/sys/kernel/osrelease");
                r.ProcNetRoute = TryReadText("/proc/net/route");

                ReadCgroupMemory(r);

                r.OsArchitecture = ArchitectureText();
                r.MachineName = SafeMachineName();
                r.Addresses = ReadAddresses();
            }
            catch
            {
                // ⚠️ Deliberately swallowed: this runs while a prompt is being built, and a prompt that
                // cannot be built is a run that cannot start. Whatever was gathered so far stands, and
                // whatever was not reads back as unknown.
            }

            return r;
        }

        /// <summary>
        /// The cgroup memory limit: v2 <c>memory.max</c> and v1 <c>memory.limit_in_bytes</c>, looked for
        /// both at the process's own cgroup path (when the cgroup namespace is the host's) and at the
        /// mount root. Read-only here; the rule about whether it COUNTS is pure, in
        /// <see cref="CgroupLimitBytes"/>.
        /// </summary>
        private static void ReadCgroupMemory(MachineReadings r)
        {
            foreach (string path in CgroupMemoryFiles(r.ProcSelfCgroup))
            {
                string text = TryReadText(path);
                if (text == null)
                    continue;

                if (path.EndsWith("/memory.max", StringComparison.Ordinal))
                {
                    if (r.CgroupMemoryMax == null)
                        r.CgroupMemoryMax = text;
                }
                else if (r.CgroupLimitV1 == null)
                {
                    r.CgroupLimitV1 = text;
                }
            }
        }

        /// <summary>
        /// Where this process's memory limit may be written, most specific first: the cgroup path named in
        /// /proc/self/cgroup, then the mount root. Pure, so the path rule is testable too.
        /// </summary>
        internal static IList<string> CgroupMemoryFiles(string procSelfCgroup)
        {
            List<string> files = new List<string>();
            string v2Relative = null;
            string v1Relative = null;

            if (!string.IsNullOrEmpty(procSelfCgroup))
            {
                foreach (string raw in procSelfCgroup.Split('\n'))
                {
                    string line = raw.Trim();
                    if (line.Length == 0)
                        continue;

                    // "hierarchy:controllers:path" — e.g. "0::/" (v2) or "12:memory:/docker/abc" (v1).
                    string[] parts = line.Split(new[] { ':' }, 3);
                    if (parts.Length < 3)
                        continue;

                    string controllers = parts[1].Trim();
                    string path = parts[2].Trim();

                    if (controllers.Length == 0)
                        v2Relative = path;
                    else if (Array.IndexOf(controllers.Split(','), "memory") >= 0)
                        v1Relative = path;
                }
            }

            // cgroup v2: one hierarchy, the file is memory.max.
            AddIfNew(files, "/sys/fs/cgroup" + v2Relative + "/memory.max");
            AddIfNew(files, "/sys/fs/cgroup/memory.max");

            // cgroup v1: the memory controller has its own subtree.
            AddIfNew(files, "/sys/fs/cgroup/memory" + v1Relative + "/memory.limit_in_bytes");
            AddIfNew(files, "/sys/fs/cgroup/memory/memory.limit_in_bytes");

            return files;
        }

        // ---------------------------------------------------------------------------------------------
        // The pure assembly
        // ---------------------------------------------------------------------------------------------

        /// <summary>
        /// Assemble the five facts from the readings. PURE: no file, no route, no environment — the same
        /// three readings always give the same answer, on any machine.
        /// </summary>
        /// <param name="readings">The readings, or null — which assembles an all-unknown answer rather than failing.</param>
        internal static BoxFacts Assemble(MachineReadings readings)
        {
            if (readings == null)
                return AllUnknown("this machine could not be read");

            BoxFacts facts = new BoxFacts();
            facts.OperatingSystem = OperatingSystemFact(readings);
            facts.CpuArchitecture = CpuArchitectureFact(readings);
            facts.Hostname = HostnameFact(readings);

            // ⚠️ The container verdict is settled BEFORE the memory, IP and hostname facts, because each of
            // them is labelled by it: the same 172.18.0.6 is the machine's address on a bare-metal box and
            // the container's on a compose network.
            string evidence;
            facts.InContainer = DetectContainer(readings, out evidence);
            facts.ContainerEvidence = evidence;

            facts.MemoryAvailable = MemoryFact(readings, facts.InContainer);
            facts.IpAddress = IpAddressFact(readings, facts.InContainer);

            return facts;
        }

        /// <summary>An answer in which nothing could be said — five unknowns, and a reason.</summary>
        internal static BoxFacts AllUnknown(string reason)
        {
            string why = string.IsNullOrWhiteSpace(reason) ? "not read" : reason;

            return new BoxFacts()
            {
                InContainer = false,
                ContainerEvidence = why,
                OperatingSystem = BoxFact.Unknown(why),
                MemoryAvailable = BoxFact.Unknown(why),
                CpuArchitecture = BoxFact.Unknown(why),
                IpAddress = BoxFact.Unknown(why),
                Hostname = BoxFact.Unknown(why),
                // ⚠️ the container verdict itself is unknown too, so it is not reported as "no".
                ContainerVerdictKnown = false
            };
        }

        /// <summary>
        /// Render the answer for the system prompt. PURE, and a function of the answer alone.
        ///
        /// ⚠️ Every line carries its origin in brackets. "#47" words the prose and "#45" the panel, but
        /// whichever reads this must be able to say WHICH entity a value describes without re-deriving it.
        /// </summary>
        internal static string Describe(BoxFacts facts)
        {
            if (facts == null)
                facts = AllUnknown("this machine could not be read");

            StringBuilder sb = new StringBuilder();
            sb.Append("environment facts, read from this machine when this text was built:").Append('\n');

            if (facts.ContainerVerdictKnown)
            {
                sb.Append("container: ").Append(facts.InContainer ? "yes" : "no")
                  .Append(" (evidence: ").Append(string.IsNullOrWhiteSpace(facts.ContainerEvidence) ? "not recorded" : facts.ContainerEvidence).Append(')');
            }
            else
            {
                sb.Append("container: ").Append(UNKNOWN_VALUE)
                  .Append(" (evidence: ").Append(string.IsNullOrWhiteSpace(facts.ContainerEvidence) ? "not recorded" : facts.ContainerEvidence).Append(')');
            }

            sb.Append('\n').Append(Line(facts.OperatingSystem, "operating system"));
            sb.Append('\n').Append(Line(facts.MemoryAvailable, "memory available"));
            sb.Append('\n').Append(Line(facts.CpuArchitecture, "cpu architecture"));
            sb.Append('\n').Append(Line(facts.IpAddress, "ip address"));
            sb.Append('\n').Append(Line(facts.Hostname, "hostname"));

            return sb.ToString();
        }

        private static string Line(BoxFact fact, string key) =>
            (fact ?? BoxFact.Unknown("not read")).Line(key);

        // ---------------------------------------------------------------------------------------------
        // Container detection
        // ---------------------------------------------------------------------------------------------

        /// <summary>
        /// Whether this process is in a container, and the marker that says so. PURE.
        ///
        /// ⚠️ Only markers count: a negative verdict is the absence of evidence, and the evidence is
        /// REPORTED with it so that the prompt says "no marker found" rather than "not a container".
        /// The hostname looking like an id is deliberately NOT a signal here — it is a hint on the
        /// hostname line, where it cannot turn a bare-metal box into a container.
        /// </summary>
        internal static bool DetectContainer(MachineReadings readings, out string evidence)
        {
            evidence = EVIDENCE_NONE;

            if (readings == null)
            {
                evidence = "not read";
                return false;
            }

            if (readings.DockerEnvFile)
            {
                evidence = "/.dockerenv exists";
                return true;
            }

            if (readings.ContainerEnvFile)
            {
                evidence = "/run/.containerenv exists";
                return true;
            }

            string containerEnv = (readings.ContainerEnv ?? string.Empty).Trim();
            if (containerEnv.Length > 0)
            {
                evidence = "environment variable container=" + containerEnv;
                return true;
            }

            string dotnetEnv = (readings.DotnetRunningInContainer ?? string.Empty).Trim();
            if (string.Equals(dotnetEnv, "true", StringComparison.OrdinalIgnoreCase) || dotnetEnv == "1")
            {
                evidence = "environment variable DOTNET_RUNNING_IN_CONTAINER=" + dotnetEnv;
                return true;
            }

            // ⚠️ /proc/self/cgroup is only evidence when the cgroup namespace is the HOST's — inside a
            // container that has its own namespace it reads "0::/" and says nothing either way.
            string cgroup = readings.ProcSelfCgroup ?? string.Empty;
            foreach (string token in new[] { "docker", "kubepods", "containerd", "lxc", "podslice" })
            {
                if (cgroup.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    evidence = "/proc/self/cgroup names " + token;
                    return true;
                }
            }

            return false;
        }

        // ---------------------------------------------------------------------------------------------
        // The five facts
        // ---------------------------------------------------------------------------------------------

        /// <summary>
        /// The operating system: the distribution from /etc/os-release, plus the running kernel.
        ///
        /// ⚠️ The two parts do NOT come from the same place. In a container the distribution is the
        /// IMAGE's — right in kind, wrong in detail — while the kernel is the HOST's, because a
        /// container shares it. Saying which is which is the difference between a fact an agent can use
        /// and a fact it will act on confidently.
        /// </summary>
        private static BoxFact OperatingSystemFact(MachineReadings readings)
        {
            string distro = OsName(readings.OsRelease);
            string kernel = KernelRelease(readings.KernelRelease);

            bool inContainer = DetectContainer(readings, out _);

            if (string.IsNullOrEmpty(distro) && string.IsNullOrEmpty(kernel))
                return BoxFact.Unknown("neither /etc/os-release nor the kernel release could be read");

            string value = string.IsNullOrEmpty(distro)
                ? "unknown distribution, kernel " + kernel
                : string.IsNullOrEmpty(kernel) ? distro : distro + ", kernel " + kernel;

            if (inContainer)
                return BoxFact.Container(value, "the distribution is the container image's, not the host's; the kernel is the host's");

            return BoxFact.Box(value, "this machine's own distribution and kernel");
        }

        /// <summary>
        /// The distribution's name from /etc/os-release: PRETTY_NAME when it is there, otherwise NAME
        /// and VERSION_ID joined. PURE — the text is the input, so the parsing is testable, and an
        /// absent or malformed file is an empty string rather than an exception.
        /// </summary>
        internal static string OsName(string osRelease)
        {
            if (string.IsNullOrEmpty(osRelease))
                return string.Empty;

            string pretty = null, name = null, version = null;

            foreach (string raw in osRelease.Split('\n'))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;

                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim().Trim('"');

                if (key == "PRETTY_NAME")
                    pretty = val;
                else if (key == "NAME")
                    name = val;
                else if (key == "VERSION_ID")
                    version = val;
            }

            if (!string.IsNullOrWhiteSpace(pretty))
                return pretty;

            if (string.IsNullOrWhiteSpace(name))
                return string.Empty;

            return string.IsNullOrWhiteSpace(version) ? name : name + " " + version;
        }

        /// <summary>The kernel release ("6.8.0-45-generic"), first line only. PURE.</summary>
        internal static string KernelRelease(string osReleaseFile)
        {
            if (string.IsNullOrEmpty(osReleaseFile))
                return string.Empty;

            foreach (string raw in osReleaseFile.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length > 0)
                    return line;
            }

            return string.Empty;
        }

        /// <summary>
        /// The CPU architecture. PURE mapping from the runtime's name, because "X64" is not what a
        /// reader calls the architecture and "arm64" is.
        ///
        /// ⚠️ This is one of the facts a container gets RIGHT: the CPU is the host's even though
        /// everything above it is the image's — unless the container is running under emulation, in
        /// which case this is the emulated value, which is why it is labelled with the machine.
        /// </summary>
        private static BoxFact CpuArchitectureFact(MachineReadings readings)
        {
            string arch = ArchitectureName(readings.OsArchitecture);

            if (string.IsNullOrEmpty(arch))
                return BoxFact.Unknown("the runtime did not report the CPU architecture");

            return BoxFact.Box(arch, "the CPU this process runs on");
        }

        /// <summary>"X64" comes back as "x86_64" and "Arm64" as "arm64". PURE; unknown input gives "".</summary>
        internal static string ArchitectureName(string osArchitecture)
        {
            switch ((osArchitecture ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "x64": return "x86_64";
                case "x86": return "x86";
                case "arm64": return "arm64";
                case "arm": return "arm";
                case "wasm": return "wasm";
                default: return string.Empty;
            }
        }

        /// <summary>
        /// MEMORY AVAILABLE — the trap this card is mostly about.
        ///
        /// ⚠️ /proc/meminfo reports the HOST's total and is not namespaced, so a container with a 2 GiB
        /// cgroup limit inside a 64 GiB box reads 64 GiB. The cgroup limit is therefore the value
        /// whenever it is LOWER than the host's total, and the origin says which was used.
        /// </summary>
        private static BoxFact MemoryFact(MachineReadings readings, bool inContainer)
        {
            long? hostTotal = ParseMemTotalBytes(readings.Meminfo);
            long? limit = CgroupLimitBytes(readings.CgroupMemoryMax, readings.CgroupLimitV1, hostTotal);

            return ResolveMemory(hostTotal, limit, inContainer);
        }

        /// <summary>
        /// Which number IS the memory available, and where it came from. PURE, and the rule is the whole
        /// point: the cgroup limit wins when it is below the machine's total.
        /// </summary>
        internal static BoxFact ResolveMemory(long? hostTotalBytes, long? cgroupLimitBytes, bool inContainer)
        {
            if (cgroupLimitBytes.HasValue && cgroupLimitBytes.Value > 0
                && (!hostTotalBytes.HasValue || cgroupLimitBytes.Value < hostTotalBytes.Value))
            {
                string note = "the cgroup limit this container is held to";
                if (hostTotalBytes.HasValue)
                    note += "; the machine's total is " + FormatBytes(hostTotalBytes.Value) + ", which is NOT this container's share";

                return BoxFact.Container(FormatBytes(cgroupLimitBytes.Value), note);
            }

            if (hostTotalBytes.HasValue && hostTotalBytes.Value > 0)
            {
                return inContainer
                    ? BoxFact.Box(FormatBytes(hostTotalBytes.Value), "the machine's total, which this container sees; no lower cgroup limit is set")
                    : BoxFact.Box(FormatBytes(hostTotalBytes.Value), "this machine's total memory");
            }

            return BoxFact.Unknown("neither /proc/meminfo nor a cgroup memory limit could be read");
        }

        /// <summary>MemTotal from /proc/meminfo, in bytes. PURE; "" or a missing line gives null.</summary>
        internal static long? ParseMemTotalBytes(string meminfo)
        {
            if (string.IsNullOrEmpty(meminfo))
                return null;

            foreach (string raw in meminfo.Split('\n'))
            {
                string line = raw.Trim();
                if (!line.StartsWith("MemTotal:", StringComparison.Ordinal))
                    continue;

                string rest = line.Substring("MemTotal:".Length).Trim();
                string[] parts = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                    return null;

                long value;
                if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out value) || value <= 0)
                    return null;

                // the unit is on the same line: "MemTotal:  1950868 kB".
                if (parts.Length > 1 && parts[1].Equals("kB", StringComparison.OrdinalIgnoreCase))
                    return value * 1024L;

                return value;
            }

            return null;
        }

        /// <summary>
        /// The cgroup memory limit in bytes, or null when there is NO limit that counts: "max" in v2, the
        /// v1 "unlimited" sentinel (a number near long.MaxValue), a limit at or above the machine's own
        /// total, or a file that could not be read. PURE.
        /// </summary>
        internal static long? CgroupLimitBytes(string memoryMax, string limitV1, long? hostTotalBytes)
        {
            long? v2 = ParseByteCount(memoryMax);
            long? v1 = ParseByteCount(limitV1);

            long? limit = v2 ?? v1;

            if (!limit.HasValue || limit.Value <= 0)
                return null;

            // ⚠️ cgroup v1 writes "unlimited" as a huge number rather than "max", so a value near the top
            // of its range means NO limit — read as a number it would be petabytes of a memory the box
            // does not have.
            if (limit.Value >= (1L << 60))
                return null;

            // A limit above the machine's total cannot limit anything: report the machine's total.
            if (hostTotalBytes.HasValue && hostTotalBytes.Value > 0 && limit.Value >= hostTotalBytes.Value)
                return null;

            return limit;
        }

        /// <summary>One line of a cgroup memory file as a byte count; "max", "" and nonsense give null. PURE.</summary>
        internal static long? ParseByteCount(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;

            string trimmed = text.Trim();
            if (string.Equals(trimmed, "max", StringComparison.OrdinalIgnoreCase))
                return null;

            long value;
            if (!long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                return null;

            return value;
        }

        /// <summary>
        /// The IP address: the machine's only when it IS the machine's.
        ///
        /// ⚠️ In a container this is the container's address on the compose network (172.18.0.x). It is
        /// reported — the agent may need it to understand where its own service can be reached from —
        /// but it is labelled the container's, and the note says in as many words that it is not the
        /// host's, because an agent handed "your IP is 172.18.0.4" reasons about the estate wrongly.
        /// </summary>
        private static BoxFact IpAddressFact(MachineReadings readings, bool inContainer)
        {
            string route = DefaultRouteInterface(readings.ProcNetRoute);
            string address = PickAddress(readings.Addresses, route);

            if (string.IsNullOrEmpty(address))
                return BoxFact.Unknown("no up interface reported an IPv4 address");

            return inContainer
                ? BoxFact.Container(address, "the container's address on its container network, NOT the address of the host it runs on")
                : BoxFact.Box(address, route.Length > 0 ? "on the default route, interface " + route : "the address of an up interface");
        }

        /// <summary>
        /// The address to report, or "" — PURE. Loopback and link-local never count. The interface on the
        /// default route wins (that is the address of the box a caller reaches); failing that, a
        /// non-virtual interface; failing that, the first candidate by name, so the answer is stable.
        /// </summary>
        internal static string PickAddress(IList<AddressCandidate> candidates, string defaultRouteInterface)
        {
            if (candidates == null || candidates.Count == 0)
                return string.Empty;

            AddressCandidate onRoute = null, physical = null, first = null;

            foreach (AddressCandidate candidate in candidates)
            {
                if (candidate == null || string.IsNullOrWhiteSpace(candidate.Address))
                    continue;

                if (!IsReportableAddress(candidate.Address))
                    continue;

                if (first == null || string.CompareOrdinal(candidate.Interface + " " + candidate.Address, first.Interface + " " + first.Address) < 0)
                    first = candidate;

                if (!string.IsNullOrEmpty(defaultRouteInterface) && candidate.Interface == defaultRouteInterface)
                    onRoute = candidate;
                else if (!IsVirtualInterface(candidate.Interface) && (physical == null || string.CompareOrdinal(candidate.Interface, physical.Interface) < 0))
                    physical = candidate;
            }

            if (onRoute != null)
                return onRoute.Address;

            if (physical != null)
                return physical.Address;

            return first == null ? string.Empty : first.Address;
        }

        /// <summary>Whether an IPv4 address may be reported at all. PURE.</summary>
        internal static bool IsReportableAddress(string address)
        {
            string trimmed = (address ?? string.Empty).Trim();
            if (trimmed.Length == 0)
                return false;

            string[] octets = trimmed.Split('.');
            if (octets.Length != 4)
                return false;

            // 127.0.0.0/8 loopback, 169.254.0.0/16 link-local, 0.0.0.0 "any".
            if (octets[0] == "127" || octets[0] == "0")
                return false;

            if (octets[0] == "169" && octets[1] == "254")
                return false;

            return true;
        }

        /// <summary>A container-network or bridge interface, rather than a physical NIC. PURE.</summary>
        internal static bool IsVirtualInterface(string networkInterface)
        {
            string name = (networkInterface ?? string.Empty).Trim().ToLowerInvariant();
            if (name.Length == 0)
                return true;

            foreach (string prefix in new[] { "lo", "docker", "br-", "veth", "virbr", "vnet", "tun", "tap", "wg" })
            {
                if (name == prefix || name.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>The interface carrying the default route, from /proc/net/route. PURE; "" when none. </summary>
        internal static string DefaultRouteInterface(string procNetRoute)
        {
            if (string.IsNullOrEmpty(procNetRoute))
                return string.Empty;

            string[] lines = procNetRoute.Split('\n');
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0)
                    continue;

                string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 4)
                    continue;

                // Destination 00000000 is the default route; Flags is hex and 0x1 is RTF_UP.
                if (parts[1] != "00000000")
                    continue;

                if (!FlagsHasUp(parts[3]))
                    continue;

                return parts[0];
            }

            return string.Empty;
        }

        private static bool FlagsHasUp(string flagsHex)
        {
            int flags;
            if (!int.TryParse(flagsHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out flags))
                return false;

            return (flags & 0x1) != 0;
        }

        /// <summary>
        /// The hostname, and whether it is really a name at all.
        ///
        /// ⚠️ In a container the hostname is the container id (8c5ffc5f0320) unless compose names it, and
        /// an agent told that this is the machine's name will use it as an ssh target.
        /// </summary>
        private static BoxFact HostnameFact(MachineReadings readings)
        {
            string hostname = (readings.MachineName ?? string.Empty).Trim();
            if (hostname.Length == 0)
                return BoxFact.Unknown("the machine did not report a hostname");

            bool inContainer = DetectContainer(readings, out _);

            if (inContainer)
            {
                return LooksLikeContainerId(hostname)
                    ? BoxFact.Container(hostname, "a container id, NOT the name of the machine it runs on")
                    : BoxFact.Container(hostname, "the name this container was given, NOT the machine's name");
            }

            return BoxFact.Box(hostname, "this machine's hostname");
        }

        /// <summary>
        /// Whether a hostname is the shape docker gives a container with no name: twelve lowercase hex
        /// characters. PURE, and only ever a hint on a hostname line that is already labelled a
        /// container's — never a container signal on its own.
        /// </summary>
        internal static bool LooksLikeContainerId(string hostname)
        {
            string name = (hostname ?? string.Empty).Trim();
            if (name.Length != 12)
                return false;

            foreach (char c in name)
            {
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!hex)
                    return false;
            }

            return true;
        }

        /// <summary>A byte count as a person reads it, with the exact bytes beside it. PURE.</summary>
        internal static string FormatBytes(long bytes)
        {
            if (bytes < 1024)
                return bytes.ToString(CultureInfo.InvariantCulture) + " bytes";

            double value;
            string unit;

            if (bytes >= 1L << 30)
            {
                value = bytes / (double)(1L << 30);
                unit = "GiB";
            }
            else if (bytes >= 1L << 20)
            {
                value = bytes / (double)(1L << 20);
                unit = "MiB";
            }
            else
            {
                value = bytes / 1024d;
                unit = "KiB";
            }

            return value.ToString("0.##", CultureInfo.InvariantCulture) + " " + unit
                 + " (" + bytes.ToString(CultureInfo.InvariantCulture) + " bytes)";
        }

        // ---------------------------------------------------------------------------------------------
        // The edge's small helpers — every one of them returns "nothing" rather than throwing
        // ---------------------------------------------------------------------------------------------

        private static bool FileExists(string path)
        {
            try { return File.Exists(path); }
            catch { return false; }
        }

        private static string TryReadText(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : null; }
            catch { return null; }
        }

        private static string SafeEnv(string name)
        {
            try { return Environment.GetEnvironmentVariable(name) ?? string.Empty; }
            catch { return string.Empty; }
        }

        private static string ArchitectureText()
        {
            try { return RuntimeInformation.OSArchitecture.ToString(); }
            catch { return null; }
        }

        private static string SafeMachineName()
        {
            try { return Environment.MachineName; }
            catch { return null; }
        }

        private static IList<AddressCandidate> ReadAddresses()
        {
            List<AddressCandidate> list = new List<AddressCandidate>();

            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up)
                        continue;

                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;

                    IPInterfaceProperties properties;
                    try { properties = nic.GetIPProperties(); }
                    catch { continue; }

                    foreach (UnicastIPAddressInformation unicast in properties.UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                            continue;

                        list.Add(new AddressCandidate(nic.Name, unicast.Address.ToString()));
                    }
                }
            }
            catch
            {
                // ⚠️ No route, no interfaces, a sandbox without the netlink socket: the fact is unknown
                // and the prompt still builds. Listed addresses gathered before the failure stand.
            }

            return list;
        }

        private static void AddIfNew(IList<string> files, string path)
        {
            if (!files.Contains(path))
                files.Add(path);
        }
    }
}
