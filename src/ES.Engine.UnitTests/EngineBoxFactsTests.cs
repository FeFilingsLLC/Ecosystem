using ES.Engine.Service;
using System.Collections.Generic;
using Xunit;
using MachineReadings = ES.Engine.Service.EngineBoxFacts.MachineReadings;
using AddressCandidate = ES.Engine.Service.EngineBoxFacts.AddressCandidate;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The five facts a default system prompt states about the machine it runs on, and — the point of the
    /// card — WHERE EACH ONE CAME FROM.
    ///
    /// ⚠️ A container answers every one of these with the container's answer and presents it as the box's:
    /// the IP is the compose network's, memory is the host's total rather than the cgroup limit, the
    /// hostname is the container id, the OS is the image's. So the rules under test are not "what is the
    /// memory" but "which number counts, and what does the answer say about it".
    ///
    /// ⚠️ EVERY TEST HERE IS PURE: the input is a MachineReadings and the output is the answer. No file, no
    /// route, no /etc — which is what lets a 64 GiB box with a 2 GiB limit, and a box with no /etc at all,
    /// be exercised by the suite instead of by finding such a box. Only the last test reads this machine,
    /// and it asserts only what must be true on ANY machine: it answers, and it never throws.
    /// </summary>
    public class EngineBoxFactsTests
    {
        // A bare-metal box: 64 GiB, no cgroup limit, an address on eth0, a real hostname.
        static MachineReadings BareMetalBox() => new MachineReadings()
        {
            DockerEnvFile = false,
            ContainerEnvFile = false,
            ContainerEnv = string.Empty,
            DotnetRunningInContainer = string.Empty,
            ProcSelfCgroup = "12:memory:/\n",
            Meminfo = "MemTotal:       67108864 kB\nMemFree:        1000000 kB\n",
            OsRelease = "PRETTY_NAME=\"Debian GNU/Linux 12 (bookworm)\"\nNAME=\"Debian GNU/Linux\"\nVERSION_ID=\"12\"\n",
            KernelRelease = "6.8.0-45-generic\n",
            OsArchitecture = "X64",
            MachineName = "ecosystem-prod",
            Addresses = new List<EngineBoxFacts.AddressCandidate>()
            {
                new EngineBoxFacts.AddressCandidate("eth0", "192.168.1.20")
            },
            ProcNetRoute = "Iface\tDestination\tGateway \tFlags\tRefCnt\tUse\tMetric\tMask\t\tMTU\tWindow\tIRTT\n"
                         + "eth0\t00000000\t0101A8C0\t0003\t0\t0\t0\t00000000\t0\t0\t0\n"
        };

        // The estate's real deployment: debian:bookworm-slim inside a 64 GiB host, a 2 GiB cgroup limit,
        // an address on the compose network, and the container id for a hostname.
        static MachineReadings ThinContainer() => new MachineReadings()
        {
            DockerEnvFile = true,
            ProcSelfCgroup = "0::/\n",
            Meminfo = "MemTotal:       67108864 kB\n",
            CgroupMemoryMax = "2147483648\n",
            OsRelease = "PRETTY_NAME=\"Debian GNU/Linux 12 (bookworm)\"\n",
            KernelRelease = "6.8.0-45-generic\n",
            OsArchitecture = "Arm64",
            MachineName = "8c5ffc5f0320",
            Addresses = new List<EngineBoxFacts.AddressCandidate>()
            {
                new EngineBoxFacts.AddressCandidate("eth0", "172.18.0.6")
            },
            ProcNetRoute = "Iface\tDestination\tGateway \tFlags\tRefCnt\tUse\tMetric\tMask\t\tMTU\tWindow\tIRTT\n"
                         + "eth0\t00000000\t050012AC\t0003\t0\t0\t0\t00000000\t0\t0\t0\n"
        };

        // ---------------------------------------------------------------------------------------------
        // The container labels — the trap this card exists for
        // ---------------------------------------------------------------------------------------------

        [Fact]
        public void In_a_container_the_hostname_is_labelled_the_containers_and_says_it_is_not_the_machines()
        {
            EngineBoxFacts.BoxFacts facts = EngineBoxFacts.Assemble(ThinContainer());

            Assert.True(facts.InContainer);
            Assert.Equal("/.dockerenv exists", facts.ContainerEvidence);
            Assert.Equal("8c5ffc5f0320", facts.Hostname.Value);
            Assert.Equal(EngineBoxFacts.ORIGIN_CONTAINER, facts.Hostname.Origin);

            // ⚠️ The note is the difference between a fact an agent can use and a fact it will act on:
            // a container id read as a machine name becomes an ssh target.
            Assert.Contains("container id", facts.Hostname.Note);
            Assert.Contains("NOT the name of the machine", facts.Hostname.Note);
        }

        [Fact]
        public void In_a_container_the_address_is_labelled_the_containers_and_says_it_is_not_the_hosts()
        {
            EngineBoxFacts.BoxFacts facts = EngineBoxFacts.Assemble(ThinContainer());

            Assert.Equal("172.18.0.6", facts.IpAddress.Value);
            Assert.Equal(EngineBoxFacts.ORIGIN_CONTAINER, facts.IpAddress.Origin);
            Assert.Contains("container network", facts.IpAddress.Note);
            Assert.Contains("NOT the address of the host", facts.IpAddress.Note);
        }

        [Fact]
        public void On_a_bare_metal_box_the_same_facts_are_the_boxes_own()
        {
            EngineBoxFacts.BoxFacts facts = EngineBoxFacts.Assemble(BareMetalBox());

            Assert.False(facts.InContainer);
            Assert.Equal("ecosystem-prod", facts.Hostname.Value);
            Assert.Equal(EngineBoxFacts.ORIGIN_BOX, facts.Hostname.Origin);
            Assert.Equal("192.168.1.20", facts.IpAddress.Value);
            Assert.Equal(EngineBoxFacts.ORIGIN_BOX, facts.IpAddress.Origin);
        }

        [Fact]
        public void In_a_container_the_operating_system_distribution_is_the_images_and_the_kernel_the_hosts()
        {
            EngineBoxFacts.BoxFacts facts = EngineBoxFacts.Assemble(ThinContainer());

            Assert.Equal(EngineBoxFacts.ORIGIN_CONTAINER, facts.OperatingSystem.Origin);
            Assert.Contains("Debian GNU/Linux 12 (bookworm)", facts.OperatingSystem.Value);

            // ⚠️ The kernel is shared with the host, so it is the one part of the OS line that is true of
            // the machine — and the note has to say the two parts differ.
            Assert.Contains("kernel 6.8.0-45-generic", facts.OperatingSystem.Value);
            Assert.Contains("container image's", facts.OperatingSystem.Note);
            Assert.Contains("the kernel is the host's", facts.OperatingSystem.Note);
        }

        [Fact]
        public void The_cpu_architecture_is_the_machines_even_in_a_container()
        {
            EngineBoxFacts.BoxFacts facts = EngineBoxFacts.Assemble(ThinContainer());

            // A container shares the CPU, so this one answer is true of the box: "Arm64" -> "arm64".
            Assert.Equal("arm64", facts.CpuArchitecture.Value);
            Assert.Equal(EngineBoxFacts.ORIGIN_BOX, facts.CpuArchitecture.Origin);
        }

        // ---------------------------------------------------------------------------------------------
        // Memory: the cgroup limit, not the host's total
        // ---------------------------------------------------------------------------------------------

        [Fact]
        public void A_cgroup_limit_below_the_hosts_total_is_the_memory_available()
        {
            EngineBoxFacts.BoxFacts facts = EngineBoxFacts.Assemble(ThinContainer());

            // ⚠️ THE TRAP: /proc/meminfo says 64 GiB and is not namespaced. A 2 GiB container inside a
            // 64 GiB box must read 2 GiB, or the agent plans work that will be OOM-killed.
            Assert.Contains("2 GiB", facts.MemoryAvailable.Value);
            Assert.Contains("2147483648 bytes", facts.MemoryAvailable.Value);
            Assert.Equal(EngineBoxFacts.ORIGIN_CONTAINER, facts.MemoryAvailable.Origin);

            // And the host's total is reported BESIDE it, so the reader sees why they differ.
            Assert.Contains("the machine's total is 64 GiB", facts.MemoryAvailable.Note);
            Assert.Contains("NOT this container's share", facts.MemoryAvailable.Note);
        }

        [Fact]
        public void A_cgroup_limit_above_the_hosts_total_is_no_limit_and_the_total_is_reported()
        {
            // A limit bigger than the box cannot limit anything — reporting it would claim a machine
            // with more memory than it has.
            EngineBoxFacts.BoxFact fact = EngineBoxFacts.ResolveMemory(64L << 30, 128L << 30, true);

            Assert.Contains("64 GiB", fact.Value);
            Assert.Equal(EngineBoxFacts.ORIGIN_BOX, fact.Origin);
        }

        [Fact]
        public void No_cgroup_limit_means_the_machines_total_and_says_so()
        {
            EngineBoxFacts.BoxFacts facts = EngineBoxFacts.Assemble(BareMetalBox());

            Assert.Contains("64 GiB", facts.MemoryAvailable.Value);
            Assert.Equal(EngineBoxFacts.ORIGIN_BOX, facts.MemoryAvailable.Origin);
        }

        [Theory]
        [InlineData("max")]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("not-a-number")]
        public void A_cgroup_file_that_states_no_limit_gives_null(string text)
        {
            Assert.Null(EngineBoxFacts.ParseByteCount(text));
        }

        [Fact]
        public void The_cgroup_v1_unlimited_sentinel_is_not_read_as_petabytes_of_memory()
        {
            // ⚠️ v1 writes "unlimited" as 9223372036854771712 rather than "max". Taken as a number that
            // is 8 EB of a memory the box does not have.
            long? limit = EngineBoxFacts.CgroupLimitBytes(null, "9223372036854771712\n", 64L << 30);

            Assert.Null(limit);
        }

        [Fact]
        public void The_cgroup_limit_is_read_from_the_v2_file_when_both_are_present()
        {
            long? limit = EngineBoxFacts.CgroupLimitBytes("2147483648\n", "1073741824\n", 64L << 30);

            Assert.Equal(2147483648L, limit);
        }

        [Fact]
        public void MemTotal_is_read_with_its_unit()
        {
            Assert.Equal(1997688832L, EngineBoxFacts.ParseMemTotalBytes("MemTotal:        1950868 kB\n"));
            Assert.Null(EngineBoxFacts.ParseMemTotalBytes("MemFree:  100 kB\n"));
            Assert.Null(EngineBoxFacts.ParseMemTotalBytes(null));
            Assert.Null(EngineBoxFacts.ParseMemTotalBytes("MemTotal: nonsense kB\n"));
        }

        // ---------------------------------------------------------------------------------------------
        // A fact that is missing is an explicit unknown, never an exception
        // ---------------------------------------------------------------------------------------------

        [Fact]
        public void A_box_with_no_etc_and_no_proc_yields_unknowns_and_still_assembles()
        {
            // No /etc/os-release, no /proc/meminfo, no interfaces, no hostname — an odd container, or a
            // sandbox with nothing mounted. ⚠️ Nothing here may throw: a fact's absence may not break a run.
            EngineBoxFacts.BoxFacts facts = EngineBoxFacts.Assemble(new MachineReadings());

            Assert.Equal(EngineBoxFacts.UNKNOWN_VALUE, facts.OperatingSystem.Value);
            Assert.Equal(EngineBoxFacts.ORIGIN_UNKNOWN, facts.OperatingSystem.Origin);
            Assert.Equal(EngineBoxFacts.UNKNOWN_VALUE, facts.MemoryAvailable.Value);
            Assert.Equal(EngineBoxFacts.UNKNOWN_VALUE, facts.IpAddress.Value);
            Assert.Equal(EngineBoxFacts.UNKNOWN_VALUE, facts.Hostname.Value);
            Assert.Equal(EngineBoxFacts.UNKNOWN_VALUE, facts.CpuArchitecture.Value);

            // And it still renders: the prompt must build.
            string described = EngineBoxFacts.Describe(facts);
            Assert.Contains("memory available: unknown [unknown:", described);
        }

        [Fact]
        public void Readings_that_could_not_be_taken_at_all_give_an_unknown_verdict_too()
        {
            // ⚠️ "no container marker found" and "could not look" are different claims. An answer with
            // nothing read must not report "container: no".
            EngineBoxFacts.BoxFacts facts = EngineBoxFacts.Assemble(null);

            Assert.False(facts.ContainerVerdictKnown);
            Assert.False(facts.InContainer);
            Assert.Contains("container: unknown", EngineBoxFacts.Describe(facts));
        }

        [Fact]
        public void Describe_renders_all_five_facts_when_the_answer_is_null()
        {
            string described = EngineBoxFacts.Describe(null);

            Assert.Contains("operating system:", described);
            Assert.Contains("memory available:", described);
            Assert.Contains("cpu architecture:", described);
            Assert.Contains("ip address:", described);
            Assert.Contains("hostname:", described);
        }

        [Fact]
        public void A_missing_hostname_alone_is_unknown_and_does_not_take_the_other_facts_with_it()
        {
            MachineReadings readings = BareMetalBox();
            readings.MachineName = string.Empty;

            EngineBoxFacts.BoxFacts facts = EngineBoxFacts.Assemble(readings);

            Assert.Equal(EngineBoxFacts.UNKNOWN_VALUE, facts.Hostname.Value);
            Assert.Equal("192.168.1.20", facts.IpAddress.Value);
            Assert.Contains("64 GiB", facts.MemoryAvailable.Value);
        }

        // ---------------------------------------------------------------------------------------------
        // The rendering: each line carries how it is known
        // ---------------------------------------------------------------------------------------------

        [Fact]
        public void Every_rendered_line_carries_its_origin_in_brackets()
        {
            string described = EngineBoxFacts.Describe(EngineBoxFacts.Assemble(ThinContainer()));

            Assert.Contains("container: yes (evidence: /.dockerenv exists)", described);
            Assert.Contains("operating system: Debian GNU/Linux 12 (bookworm), kernel 6.8.0-45-generic [container:", described);
            Assert.Contains("memory available: 2 GiB (2147483648 bytes) [container:", described);
            Assert.Contains("cpu architecture: arm64 [box:", described);
            Assert.Contains("ip address: 172.18.0.6 [container:", described);
            Assert.Contains("hostname: 8c5ffc5f0320 [container:", described);
        }

        [Fact]
        public void A_bare_metal_answer_says_no_container_and_names_no_marker_as_the_evidence()
        {
            string described = EngineBoxFacts.Describe(EngineBoxFacts.Assemble(BareMetalBox()));

            Assert.Contains("container: no (evidence: no container marker found)", described);
        }

        // ---------------------------------------------------------------------------------------------
        // Container detection: only markers count
        // ---------------------------------------------------------------------------------------------

        [Theory]
        [InlineData(true, false, "", "", "0::/\n", "/.dockerenv exists")]
        [InlineData(false, true, "", "", "0::/\n", "/run/.containerenv exists")]
        [InlineData(false, false, "docker", "", "0::/\n", "environment variable container=docker")]
        [InlineData(false, false, "", "true", "0::/\n", "environment variable DOTNET_RUNNING_IN_CONTAINER=true")]
        [InlineData(false, false, "", "", "0::/docker/abc\n", "/proc/self/cgroup names docker")]
        public void A_container_marker_is_found_and_named(bool dockerEnv, bool containerEnv, string containerVar,
                                                          string dotnetVar, string cgroup, string expected)
        {
            MachineReadings readings = new MachineReadings()
            {
                DockerEnvFile = dockerEnv,
                ContainerEnvFile = containerEnv,
                ContainerEnv = containerVar,
                DotnetRunningInContainer = dotnetVar,
                ProcSelfCgroup = cgroup
            };

            string evidence;
            Assert.True(EngineBoxFacts.DetectContainer(readings, out evidence));
            Assert.Equal(expected, evidence);
        }

        [Fact]
        public void A_host_cgroup_namespace_is_not_a_container_signal()
        {
            // ⚠️ Inside a container with its OWN cgroup namespace /proc/self/cgroup reads "0::/" — the same
            // as this box's host. It says nothing either way, so it must not be read as "not a container".
            MachineReadings readings = new MachineReadings() { ProcSelfCgroup = "0::/\n" };

            string evidence;
            Assert.False(EngineBoxFacts.DetectContainer(readings, out evidence));
            Assert.Equal(EngineBoxFacts.EVIDENCE_NONE, evidence);
        }

        [Fact]
        public void A_twelve_hex_hostname_is_only_a_hint_never_a_container_signal()
        {
            // The hint is drawn only on a hostname line that is already labelled a container's.
            Assert.True(EngineBoxFacts.LooksLikeContainerId("8c5ffc5f0320"));
            Assert.False(EngineBoxFacts.LooksLikeContainerId("ecosystem-prod"));
            Assert.False(EngineBoxFacts.LooksLikeContainerId("8c5ffc5f0320123"));
            Assert.False(EngineBoxFacts.LooksLikeContainerId("8C5FFC5F0320"));

            EngineBoxFacts.BoxFacts facts = EngineBoxFacts.Assemble(BareMetalBox());
            Assert.Equal("ecosystem-prod", facts.Hostname.Value);
            Assert.Equal(EngineBoxFacts.ORIGIN_BOX, facts.Hostname.Origin);
        }

        [Fact]
        public void A_compose_named_container_gets_a_name_but_is_still_the_containers()
        {
            MachineReadings readings = ThinContainer();
            readings.MachineName = "ecosystem-esengine";

            EngineBoxFacts.BoxFacts facts = EngineBoxFacts.Assemble(readings);

            Assert.Equal("ecosystem-esengine", facts.Hostname.Value);
            Assert.Equal(EngineBoxFacts.ORIGIN_CONTAINER, facts.Hostname.Origin);
            Assert.Contains("NOT the machine's name", facts.Hostname.Note);
        }

        // ---------------------------------------------------------------------------------------------
        // The small parsers
        // ---------------------------------------------------------------------------------------------

        [Theory]
        [InlineData("X64", "x86_64")]
        [InlineData("Arm64", "arm64")]
        [InlineData("X86", "x86")]
        [InlineData("", "")]
        [InlineData("something-new", "")]
        public void The_runtimes_architecture_name_is_mapped_to_what_a_reader_calls_it(string input, string expected)
        {
            Assert.Equal(expected, EngineBoxFacts.ArchitectureName(input));
        }

        [Fact]
        public void Os_release_falls_back_from_pretty_name_to_name_and_version()
        {
            Assert.Equal("Debian GNU/Linux 12 (bookworm)", EngineBoxFacts.OsName("PRETTY_NAME=\"Debian GNU/Linux 12 (bookworm)\"\n"));
            Assert.Equal("Debian GNU/Linux 12", EngineBoxFacts.OsName("NAME=\"Debian GNU/Linux\"\nVERSION_ID=\"12\"\n"));
            Assert.Equal("", EngineBoxFacts.OsName(null));
            Assert.Equal("", EngineBoxFacts.OsName("just some nonsense\n"));
        }

        [Fact]
        public void The_default_route_picks_the_address_a_caller_reaches()
        {
            List<EngineBoxFacts.AddressCandidate> candidates = new List<EngineBoxFacts.AddressCandidate>()
            {
                new EngineBoxFacts.AddressCandidate("lo", "127.0.0.1"),
                new EngineBoxFacts.AddressCandidate("docker0", "172.17.0.1"),
                new EngineBoxFacts.AddressCandidate("eth0", "192.168.1.20"),
                new EngineBoxFacts.AddressCandidate("eth1", "10.0.0.5")
            };

            // eth0 is on the default route, so it wins over the bridge and over eth1.
            Assert.Equal("192.168.1.20", EngineBoxFacts.PickAddress(candidates, "eth0"));
        }

        [Fact]
        public void Loopback_and_link_local_addresses_are_never_reported()
        {
            Assert.False(EngineBoxFacts.IsReportableAddress("127.0.0.1"));
            Assert.False(EngineBoxFacts.IsReportableAddress("169.254.1.1"));
            Assert.False(EngineBoxFacts.IsReportableAddress("0.0.0.0"));
            Assert.False(EngineBoxFacts.IsReportableAddress("not an address"));
            Assert.True(EngineBoxFacts.IsReportableAddress("172.18.0.6"));

            List<EngineBoxFacts.AddressCandidate> candidates = new List<EngineBoxFacts.AddressCandidate>()
            {
                new EngineBoxFacts.AddressCandidate("lo", "127.0.0.1")
            };

            Assert.Equal(string.Empty, EngineBoxFacts.PickAddress(candidates, "lo"));
        }

        [Fact]
        public void A_virtual_interface_loses_to_a_physical_one_with_no_default_route()
        {
            List<EngineBoxFacts.AddressCandidate> candidates = new List<EngineBoxFacts.AddressCandidate>()
            {
                new EngineBoxFacts.AddressCandidate("docker0", "172.17.0.1"),
                new EngineBoxFacts.AddressCandidate("eth0", "192.168.1.20")
            };

            Assert.Equal("192.168.1.20", EngineBoxFacts.PickAddress(candidates, string.Empty));
        }

        [Fact]
        public void The_cgroup_files_are_looked_for_at_the_process_path_and_at_the_mount_root()
        {
            IList<string> v2 = EngineBoxFacts.CgroupMemoryFiles("0::/\n");
            Assert.Contains("/sys/fs/cgroup/memory.max", v2);

            IList<string> v1 = EngineBoxFacts.CgroupMemoryFiles("12:memory:/docker/abc\n");
            Assert.Contains("/sys/fs/cgroup/memory/docker/abc/memory.limit_in_bytes", v1);
            Assert.Contains("/sys/fs/cgroup/memory/memory.limit_in_bytes", v1);

            // No /proc/self/cgroup still looks at the mount roots rather than giving up.
            Assert.Contains("/sys/fs/cgroup/memory.max", EngineBoxFacts.CgroupMemoryFiles(null));
        }

        [Fact]
        public void The_default_route_is_read_only_when_the_route_is_up()
        {
            string table = "Iface\tDestination\tGateway \tFlags\tRefCnt\tUse\tMetric\tMask\t\tMTU\tWindow\tIRTT\n"
                         + "eth0\t00000000\t0101A8C0\t0001\t0\t0\t0\t00000000\t0\t0\t0\n";

            Assert.Equal("eth0", EngineBoxFacts.DefaultRouteInterface(table));
            Assert.Equal(string.Empty, EngineBoxFacts.DefaultRouteInterface(null));
            Assert.Equal(string.Empty, EngineBoxFacts.DefaultRouteInterface("Iface\tDestination\n"));
        }

        // ---------------------------------------------------------------------------------------------
        // THIS machine — the only test here that reads a box, and it claims nothing about which box
        // ---------------------------------------------------------------------------------------------

        [Fact]
        public void On_whatever_box_runs_the_suite_the_provider_answers_and_never_throws()
        {
            string described = EngineBoxFacts.ForPrompt();

            // ⚠️ The one invariant that must hold on EVERY machine: the prompt builds. Which VALUES it
            // carries depends on the box, so none are asserted here — the acceptance evidence for this
            // box is recorded on card #49.
            Assert.Contains("container: ", described);
            Assert.Contains("operating system: ", described);
            Assert.Contains("memory available: ", described);
            Assert.Contains("cpu architecture: ", described);
            Assert.Contains("ip address: ", described);
            Assert.Contains("hostname: ", described);

            // Every line below the header carries its origin — the label is not optional. The container
            // verdict states its evidence in parentheses; each of the five FACTS states its origin in
            // brackets, and that is the claim this test makes.
            string[] lines = described.Split('\n');
            Assert.StartsWith("environment facts", lines[0]);
            Assert.StartsWith("container: ", lines[1]);
            for (int i = 2; i < lines.Length; i++)
                Assert.Contains("[", lines[i]);
        }
    }
}
