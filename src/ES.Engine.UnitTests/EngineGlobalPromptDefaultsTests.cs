using ES.Engine.Service;
using System.Collections.Generic;
using Xunit;
using MachineReadings = ES.Engine.Service.EngineBoxFacts.MachineReadings;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The DEFAULT TEXT of the global system prompt (card #47): the two defaults, the rule that picks
    /// between them, and the facts each one interpolates.
    ///
    /// ⚠️ ENGINE-FREE, deliberately. Nothing here reads the host's app-data directory and nothing calls
    /// <see cref="ESEngineImpl.ReadGlobalSystemPrompt"/> — a test that did would go red the moment the
    /// owner stored a real prompt, which is a build failure caused by using the feature. The facts
    /// arrive as a STRING and the choice arrives as a NAME, so both defaults and every partial-fact
    /// case are exercised with no box around them, in the EngineMemoryTests.cs / EngineBoxFactsTests.cs
    /// style.
    ///
    /// ⚠️ 4096 TOKENS IS NOT 4096 BYTES. Every size assertion here is in BYTES, by the engine's own
    /// measurement (<see cref="EngineMemory.ByteCount"/>), because that is the unit every other prompt
    /// cost in this engine is measured in and there is no tokenizer in it.
    /// </summary>
    public class EngineGlobalPromptDefaultsTests
    {
        const string CONTAINER = EngineGlobalPromptDefaults.CONTAINER_DEFAULT;
        const string BOX = EngineGlobalPromptDefaults.BOX_DEFAULT;

        // A facts block in the shape EngineBoxFacts.Describe produces, for a container.
        const string CONTAINER_FACTS =
            "environment facts, read from this machine when this text was built:\n"
            + "container: yes (evidence: /.dockerenv exists)\n"
            + "operating system: Debian GNU/Linux 12 (bookworm) [container: the distribution is the container image's, not the host's]\n"
            + "memory available: 1.86 GiB (1997635584 bytes) [box: the machine's total, which this container sees; no lower cgroup limit is set]\n"
            + "cpu architecture: x86_64 [box: the CPU this process runs on]\n"
            + "ip address: 172.18.0.7 [container: the container's address on its container network, NOT the address of the host it runs on]\n"
            + "hostname: 8c5ffc5f0320 [container: a container id, NOT the name of the machine it runs on]";

        // The same shape for a bare-metal box.
        const string BOX_FACTS =
            "environment facts, read from this machine when this text was built:\n"
            + "container: no (evidence: no container marker found)\n"
            + "operating system: Debian GNU/Linux 12 (bookworm), kernel 6.8.0-45-generic [box: the machine's own]\n"
            + "memory available: 64.00 GiB (68719476736 bytes) [box: the machine's total]\n"
            + "cpu architecture: x86_64 [box: the CPU this process runs on]\n"
            + "ip address: 192.168.1.20 [box: the machine's address on its network]\n"
            + "hostname: ecosystem-prod [box: the machine's own name]";

        // A facts block in which NOTHING could be read — every fact is an explicit unknown.
        const string ALL_UNKNOWN_FACTS =
            "environment facts, read from this machine when this text was built:\n"
            + "container: unknown (evidence: this machine could not be read)\n"
            + "operating system: unknown [unknown: this machine could not be read]\n"
            + "memory available: unknown [unknown: this machine could not be read]\n"
            + "cpu architecture: unknown [unknown: this machine could not be read]\n"
            + "ip address: unknown [unknown: this machine could not be read]\n"
            + "hostname: unknown [unknown: this machine could not be read]";

        // ---------------------------------------------------------------------------------------------
        // A. BOTH DEFAULTS COMPOSE
        // ---------------------------------------------------------------------------------------------

        [Fact]
        public void Both_defaults_compose_and_neither_is_blank()
        {
            string container = EngineGlobalPromptDefaults.Compose(CONTAINER_FACTS, CONTAINER);
            string box = EngineGlobalPromptDefaults.Compose(BOX_FACTS, BOX);

            Assert.False(string.IsNullOrWhiteSpace(container));
            Assert.False(string.IsNullOrWhiteSpace(box));

            // They are two different texts, not one text twice.
            Assert.NotEqual(container, box);

            // Neither leaves the substitution token behind: an uninterpolated template is a prompt that
            // tells the agent its environment is the literal string "{{ENVIRONMENT_FACTS}}".
            Assert.DoesNotContain(EngineGlobalPromptDefaults.FACTS_TOKEN, container);
            Assert.DoesNotContain(EngineGlobalPromptDefaults.FACTS_TOKEN, box);
        }

        [Fact]
        public void Each_default_interpolates_the_facts_it_was_given()
        {
            string container = EngineGlobalPromptDefaults.Compose(CONTAINER_FACTS, CONTAINER);
            string box = EngineGlobalPromptDefaults.Compose(BOX_FACTS, BOX);

            // The container's own facts are in the container text...
            Assert.Contains("172.18.0.7", container);
            Assert.Contains("8c5ffc5f0320", container);
            // ...and the box's are NOT: the facts are interpolated, not baked in.
            Assert.DoesNotContain("192.168.1.20", container);

            Assert.Contains("192.168.1.20", box);
            Assert.Contains("ecosystem-prod", box);
            Assert.DoesNotContain("172.18.0.7", box);
        }

        // ---------------------------------------------------------------------------------------------
        // B. THE CONTAINER LABEL — the trap this whole epic is about
        // ---------------------------------------------------------------------------------------------

        [Fact]
        public void The_container_default_says_it_is_a_container_and_warns_about_the_address()
        {
            string container = EngineGlobalPromptDefaults.Compose(CONTAINER_FACTS, CONTAINER);

            Assert.Contains("DOCKER CONTAINER", container);

            // The label is only useful if the reader acts on it, so the text says what to DO with the
            // container's answers rather than only that it is one.
            Assert.Contains("not the address of the host", container);
            Assert.Contains("container id", container);
        }

        [Fact]
        public void The_box_default_says_it_is_a_bare_metal_box()
        {
            string box = EngineGlobalPromptDefaults.Compose(BOX_FACTS, BOX);

            Assert.Contains("BARE-METAL BOX", box);
            Assert.DoesNotContain("DOCKER CONTAINER", box);
        }

        [Fact]
        public void The_two_defaults_share_one_body_so_a_wording_change_is_one_diff()
        {
            // The shared body is the same text in both, which is what makes a wording change a single
            // edit rather than two that can drift apart. Measured by the marker that opens it.
            const string marker = "## What the harness is";

            string container = EngineGlobalPromptDefaults.Compose(CONTAINER_FACTS, CONTAINER);
            string box = EngineGlobalPromptDefaults.Compose(BOX_FACTS, BOX);

            int ci = container.IndexOf(marker, System.StringComparison.Ordinal);
            int bi = box.IndexOf(marker, System.StringComparison.Ordinal);

            Assert.True(ci > 0);
            Assert.True(bi > 0);

            // From the shared body onward the two texts are identical, apart from the facts above it.
            Assert.Equal(container.Substring(ci), box.Substring(bi));
        }

        // ---------------------------------------------------------------------------------------------
        // C. NO FACT'S ABSENCE MAY BREAK A RUN
        // ---------------------------------------------------------------------------------------------

        [Fact]
        public void A_missing_facts_string_still_composes_and_says_unknown()
        {
            foreach (string which in new[] { CONTAINER, BOX })
            {
                foreach (string facts in new string[] { null, "", "   ", "\n\t\n" })
                {
                    string text = EngineGlobalPromptDefaults.Compose(facts, which);

                    Assert.False(string.IsNullOrWhiteSpace(text));
                    Assert.Contains(EngineGlobalPromptDefaults.NO_FACTS, text);
                    Assert.DoesNotContain(EngineGlobalPromptDefaults.FACTS_TOKEN, text);
                }
            }
        }

        [Fact]
        public void Facts_that_are_all_unknown_still_compose_and_are_carried_through_verbatim()
        {
            string container = EngineGlobalPromptDefaults.Compose(ALL_UNKNOWN_FACTS, CONTAINER);

            Assert.False(string.IsNullOrWhiteSpace(container));

            // The unknowns are the facts provider's, carried through rather than replaced by a guess.
            Assert.Contains("unknown", container);
            Assert.Contains("hostname: unknown", container);
        }

        [Fact]
        public void A_facts_string_with_braces_does_not_throw()
        {
            // ⚠️ The facts block is machine text. A brace in it must not be read as a format placeholder
            // — which is why the substitution is a Replace and not a string.Format.
            const string awkward = "environment facts:\nhostname: {0} {1} {not-a-placeholder}";

            string text = EngineGlobalPromptDefaults.Compose(awkward, CONTAINER);

            Assert.Contains("{not-a-placeholder}", text);
            Assert.DoesNotContain(EngineGlobalPromptDefaults.FACTS_TOKEN, text);
        }

        [Fact]
        public void An_unrecognised_default_name_falls_back_to_the_box_one_rather_than_failing()
        {
            foreach (string which in new string[] { null, "", "something-else", "CONTAINERISH" })
            {
                string text = EngineGlobalPromptDefaults.Compose(BOX_FACTS, which);

                Assert.False(string.IsNullOrWhiteSpace(text));
                Assert.Contains("BARE-METAL BOX", text);
            }
        }

        // ---------------------------------------------------------------------------------------------
        // D. THE CHOICE — detected, and the evidence travels with the text
        // ---------------------------------------------------------------------------------------------

        [Fact]
        public void A_container_verdict_picks_the_container_default_and_a_box_verdict_the_box_one()
        {
            EngineBoxFacts.BoxFacts container = EngineBoxFacts.Assemble(ThinContainer());
            EngineBoxFacts.BoxFacts box = EngineBoxFacts.Assemble(BareMetalBox());

            Assert.Equal(CONTAINER, EngineGlobalPromptDefaults.WhichDefault(container));
            Assert.Equal(BOX, EngineGlobalPromptDefaults.WhichDefault(box));
        }

        [Fact]
        public void An_unknown_container_verdict_picks_the_box_default_and_says_the_verdict_is_unknown()
        {
            // ⚠️ A machine that could not be read at all must not be reported as "not a container".
            EngineBoxFacts.BoxFacts unknown = EngineBoxFacts.AllUnknown("this machine could not be read");

            Assert.Equal(BOX, EngineGlobalPromptDefaults.WhichDefault(unknown));

            EngineGlobalPromptDefaults.Composed composed = EngineGlobalPromptDefaults.From(unknown);

            Assert.False(string.IsNullOrWhiteSpace(composed.Text));
            Assert.Equal(BOX, composed.Which);

            // The verdict being unknown is VISIBLE, not silently rounded to "no".
            Assert.Contains("container verdict unknown", composed.Evidence);
        }

        [Fact]
        public void The_composed_answer_carries_which_default_the_evidence_and_the_byte_count()
        {
            EngineBoxFacts.BoxFacts container = EngineBoxFacts.Assemble(ThinContainer());

            EngineGlobalPromptDefaults.Composed composed = EngineGlobalPromptDefaults.From(container);

            Assert.Equal(CONTAINER, composed.Which);

            // HOW IT KNOWS — the marker, not a guess. This is what #44/#45 show.
            Assert.Equal("/.dockerenv exists", composed.Evidence);

            // ⚠️ THE SIZE IS IN BYTES, by the engine's own measurement — not characters, not tokens.
            Assert.Equal(EngineMemory.ByteCount(composed.Text), composed.Bytes);
            Assert.True(composed.Bytes > 0);
        }

        [Fact]
        public void A_null_answer_does_not_throw_and_still_composes()
        {
            EngineGlobalPromptDefaults.Composed composed = EngineGlobalPromptDefaults.From(null);

            Assert.False(string.IsNullOrWhiteSpace(composed.Text));
            Assert.Equal(BOX, composed.Which);
            Assert.Equal(EngineMemory.ByteCount(composed.Text), composed.Bytes);
            Assert.False(string.IsNullOrWhiteSpace(composed.Evidence));
        }

        // ---------------------------------------------------------------------------------------------
        // E. WHAT THE WORDS MUST COVER — and what must not be in them
        // ---------------------------------------------------------------------------------------------

        [Fact]
        public void The_text_covers_the_harness_the_loop_and_what_the_agent_is_given()
        {
            string text = EngineGlobalPromptDefaults.Compose(CONTAINER_FACTS, CONTAINER);

            // What the harness is, and that a run is a thread with a job.
            Assert.Contains("Ecosystem harness", text);
            Assert.Contains("THREAD", text);

            // The loop: finish ends the run, and a turn with no tool call does not.
            Assert.Contains("finish", text);
            Assert.Contains("NO tool is not the end of the work", text);

            // What it is given and when: skills behind load_skill, memory and this text reaching new
            // sessions only, and why the head of a thread is expensive.
            Assert.Contains("load_skill", text);
            Assert.Contains("NEW SESSIONS ONLY", text);
            Assert.Contains("prefix", text);

            // The per-agent tool list and the explicit grant rule.
            Assert.Contains("EMPTY tool list does not mean", text);

            // The filesystem roots, and that they are not an OS boundary.
            Assert.Contains("ROOTS", text);
            Assert.Contains("not of the operating system", text);

            // One of several agents, and its memory file is its own.
            Assert.Contains("one of several agents", text);
            Assert.Contains("write_memory", text);

            // The estate tools, named only.
            Assert.Contains("LLM PROXY", text);
            Assert.Contains("ROUTINE MANAGER", text);
            Assert.Contains("KNOWLEDGE BASE", text);
            Assert.Contains("PROJECT BOARD", text);
        }

        [Fact]
        public void The_text_contains_nothing_that_must_not_be_in_it()
        {
            foreach (string which in new[] { CONTAINER, BOX })
            {
                string text = EngineGlobalPromptDefaults.Compose(CONTAINER_FACTS, which);

                // No "you are a helpful assistant" — the console already sets a new agent's own prompt.
                Assert.DoesNotContain("helpful assistant", text);

                // No credential path and no secret.
                Assert.DoesNotContain(".secrets", text);
                Assert.DoesNotContain("common.env", text);
                Assert.DoesNotContain("GITHUB_FEFILINGS_LLC_PAT", text);
                Assert.DoesNotContain("password", text);

                // No note-to-self: this text is instructions a model believes.
                Assert.DoesNotContain("TODO", text);
                Assert.DoesNotContain("FIXME", text);
                Assert.DoesNotContain("card #", text);
            }
        }

        [Fact]
        public void The_text_quotes_no_number_that_goes_stale()
        {
            // ⚠️ A cap, a budget or a deadline quoted here is a prompt that lies within the month. The
            // text names the SETTING instead. Checked against the numbers that are actually retuned.
            string text = EngineGlobalPromptDefaults.Compose(CONTAINER_FACTS, CONTAINER);

            Assert.DoesNotContain("4096", text);
            Assert.DoesNotContain("40 turns", text);
            Assert.DoesNotContain("900", text);
            Assert.DoesNotContain("32768", text);
        }

        // ---------------------------------------------------------------------------------------------
        // F. THE SIZE, IN BYTES
        // ---------------------------------------------------------------------------------------------

        [Fact]
        public void The_default_is_a_short_prompt_measured_in_bytes_not_tokens()
        {
            // ⚠️ The owner asked for ~4096 TOKENS, which is roughly 16,000-24,000 BYTES of English.
            // This asserts the ORDER OF MAGNITUDE that was asked for, in BYTES, and that the text has
            // not grown into an essay. It is a bound on the starting size, not a cap: the prompt is
            // uncapped (#41), so this text's length is the only bound there is.
            string text = EngineGlobalPromptDefaults.Compose(CONTAINER_FACTS, CONTAINER);

            int bytes = EngineMemory.ByteCount(text);

            Assert.True(bytes > 4000, $"The default global prompt is {bytes} bytes — that is a fragment, not a prompt.");
            Assert.True(bytes < 24000, $"The default global prompt is {bytes} bytes — past the ~4096-token size the owner asked for.");

            // The byte count is the estate's measurement, not a second one.
            Assert.Equal(EngineMemory.ByteCount(text), bytes);
        }

        // ---------------------------------------------------------------------------------------------
        // G. THE ONE EDGE — reads this machine, and never throws
        // ---------------------------------------------------------------------------------------------

        [Fact]
        public void Reading_this_machine_composes_a_default_and_never_throws()
        {
            // The ONLY test here that touches the machine. It asserts only what must be true on ANY
            // machine: it answers, it names which default it picked, and it never throws.
            EngineGlobalPromptDefaults.Composed composed = EngineGlobalPromptDefaults.Read();

            Assert.False(string.IsNullOrWhiteSpace(composed.Text));
            Assert.DoesNotContain(EngineGlobalPromptDefaults.FACTS_TOKEN, composed.Text);

            Assert.True(composed.Which == CONTAINER || composed.Which == BOX);
            Assert.False(string.IsNullOrWhiteSpace(composed.Evidence));

            Assert.Equal(EngineMemory.ByteCount(composed.Text), composed.Bytes);
            Assert.True(composed.Bytes > 0);
        }

        // ---------------------------------------------------------------------------------------------
        // The readings the choice is driven from — the same two boxes EngineBoxFactsTests uses
        // ---------------------------------------------------------------------------------------------

        static MachineReadings BareMetalBox() => new MachineReadings()
        {
            DockerEnvFile = false,
            ContainerEnvFile = false,
            ContainerEnv = string.Empty,
            DotnetRunningInContainer = string.Empty,
            ProcSelfCgroup = "12:memory:/\n",
            Meminfo = "MemTotal:       67108864 kB\n",
            OsRelease = "PRETTY_NAME=\"Debian GNU/Linux 12 (bookworm)\"\n",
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
    }
}
