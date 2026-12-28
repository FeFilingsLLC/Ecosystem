using System;
using System.Collections.Generic;
using System.Text;
using ES.Central.Ui;
using ES.Proto.Agents;
using Xunit;

namespace ES.Central.Ui.UnitTests;

public sealed class AgentPackageTests
{
    static AgentDefinition SampleAgent() => new()
    {
        Id = "software-1",
        Name = "Software I",
        Description = "Small well-defined engineering work.",
        Memory = "Prefer a failing test first.\nSecond line.",
        MaxSteps = 40,
        MaxTotalSteps = 120,
        RunDeadlineSeconds = 900,
        RunWallCapSeconds = 3600,
        MaxConsecutiveFailures = 5,
        MemoryMaxBytes = 8192,
        SystemPrompt = new AgentPrompt
        {
            Id = "sysPrompt",
            Tag = "Assistant",
            Text = "You are Software Engineer I.\nShip small changes.",
            Parts = new List<PromptPart>
            {
                new PromptPart("/rt/appData/prompts/spec.md", "text/markdown", 1234, "file", "abc123")
            }
        },
        LlmProxy = new List<AgentProxyChoice>
        {
            new AgentProxyChoice
            {
                Id = "proxy-a",
                Url = "https://openrouter.ai/api/v1/chat/completions",
                Model = "deepseek/deepseek-v4.1-flash-1214",
                Tag = "harness",
                ProxyConnectionId = "1c388f01-c975-4689-bbe9-e81f7a3ed4bc"
            }
        },
        ToolIds = new List<string> { "run_command", "read_file" },
        SkillIds = new List<string> { "codebase-conventions", "code-review" },
        DispatchableAgentIds = new List<string> { "lead" },
        ImageProxyConnectionId = "a1b2c3d4-0000-4000-8000-000000000001"
    };

    [Fact]
    public void Round_trip_preserves_every_field_including_memory_and_prompt_parts()
    {
        AgentDefinition original = SampleAgent();
        string json = AgentPackage.ToJson(original, new DateTimeOffset(2026, 12, 20, 23, 0, 0, TimeSpan.Zero));

        AgentPackageRead read = AgentPackage.Read(Encoding.UTF8.GetBytes(json));

        Assert.True(read.Ok, read.Error);
        Assert.Equal("2026-12-20T23:00:00Z", read.ExportedAt);
        Assert.True(original.SameAs(read.Agent));
        Assert.Equal(original.Memory, read.Agent.Memory);
        Assert.Equal(original.SystemPrompt.Text, read.Agent.SystemPrompt.Text);
        Assert.Single(read.Agent.SystemPrompt.Parts);
        Assert.Equal("/rt/appData/prompts/spec.md", read.Agent.SystemPrompt.Parts[0].Path);
        Assert.Equal("abc123", read.Agent.SystemPrompt.Parts[0].Sha256);
        Assert.Equal("1c388f01-c975-4689-bbe9-e81f7a3ed4bc", read.Agent.LlmProxy[0].ProxyConnectionId);

        // (a) The image connection SURVIVES the round trip by name, not only through SameAs: a save that
        // drops it here is a save that silently takes an agent's image generation away.
        Assert.Equal("a1b2c3d4-0000-4000-8000-000000000001", read.Agent.ImageProxyConnectionId);

        // (c) The agent's OWN memory cap survives the file too. ⚠️ Losing it is not a loud failure: the field
        // comes back 0, which means "use the engine-level setting", so an owner who set a ceiling of their own
        // is quietly reverted and only hears about it at the next over-cap write. Same trap as (a), one hop on.
        Assert.Equal(8192, read.Agent.MemoryMaxBytes);
        Assert.Contains("\"formatVersion\": 1", json);
        Assert.Contains("\"kind\": \"ecosystem-agent\"", json);
        Assert.DoesNotContain("apikey", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rejects_files_that_are_not_agent_packages()
    {
        AgentPackageRead badJson = AgentPackage.Read(Encoding.UTF8.GetBytes("not json"));
        Assert.False(badJson.Ok);
        Assert.Contains("not valid JSON", badJson.Error);

        AgentPackageRead wrongKind = AgentPackage.Read(Encoding.UTF8.GetBytes("{\"kind\":\"something-else\",\"formatVersion\":1,\"agent\":{\"id\":\"a\"}}"));
        Assert.False(wrongKind.Ok);
        Assert.Contains("not an agent package", wrongKind.Error);

        AgentPackageRead newer = AgentPackage.Read(Encoding.UTF8.GetBytes("{\"kind\":\"ecosystem-agent\",\"formatVersion\":99,\"agent\":{\"id\":\"a\"}}"));
        Assert.False(newer.Ok);
        Assert.Contains("format version 99", newer.Error);

        AgentPackageRead noAgent = AgentPackage.Read(Encoding.UTF8.GetBytes("{\"kind\":\"ecosystem-agent\",\"formatVersion\":1}"));
        Assert.False(noAgent.Ok);
        Assert.Contains("no agent definition", noAgent.Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad id")]
    [InlineData("../escape")]
    [InlineData("..")]
    [InlineData(".")]
    public void Rejects_agent_ids_that_are_not_plain(string id)
    {
        string json = "{\"kind\":\"ecosystem-agent\",\"formatVersion\":1,\"agent\":{\"id\":\"" + id + "\"}}";
        AgentPackageRead read = AgentPackage.Read(Encoding.UTF8.GetBytes(json));
        Assert.False(read.Ok);
        Assert.Contains("not usable", read.Error);
    }

    [Fact]
    public void Rejects_a_package_whose_id_is_the_reserved_global_prompt_name()
    {
        // Card #43: the id names the global system prompt's memory file, which the engine and the
        // console share one definition of (ES.Proto.GlobalPromptId). The package is refused before
        // anything is written — the engine refuses the same id on create/save.
        AgentPackageRead read = AgentPackage.Read(Encoding.UTF8.GetBytes(
            "{\"kind\":\"ecosystem-agent\",\"formatVersion\":1,\"agent\":{\"id\":\"global-system-prompt\"}}"));

        Assert.False(read.Ok);
        Assert.Contains("global system prompt", read.Error);
    }

    [Fact]
    public void Accepts_a_plain_agent_id_and_defaults_missing_lists()
    {
        AgentPackageRead read = AgentPackage.Read(Encoding.UTF8.GetBytes(
            "{\"kind\":\"ecosystem-agent\",\"formatVersion\":1,\"agent\":{\"id\":\"agent-2\",\"name\":\"Two\"}}"));

        Assert.True(read.Ok, read.Error);
        Assert.Equal("agent-2", read.Agent.Id);
        Assert.Empty(read.Agent.ToolIds);
        Assert.Empty(read.Agent.SkillIds);
        Assert.NotNull(read.Agent.SystemPrompt);
        Assert.Empty(read.Agent.Memory);

        // (b) An agent with NO image connection is valid: the key is absent from the file and the field is
        // simply empty, which means "fall back to the engine's own" — never "cannot generate".
        Assert.Equal(string.Empty, read.Agent.ImageProxyConnectionId);
    }

    /// <summary>
    /// The console's definition -> proto -> definition path, for the fields the package file does not carry.
    ///
    /// The mapping itself lives in the two agent hosts (ServerEngineAgentHost in the web console,
    /// DeviceEngineAgentHost on the device), both MAUI/Browser assemblies a unit test cannot start. What IS
    /// testable — and is what fails when a field is forgotten — is the shape of the protobuf those mappings
    /// write: the field must exist, at a stable number, under a key a person can read. This test is the wire
    /// half of (a); the two hosts are the lines that feed it.
    /// </summary>
    public sealed class ImageProxyConnectionFieldTests
    {
        /// <summary>
        /// What BOTH agent hosts do with the cap going page -> proto. ⚠️ Clamped, not cast: the proto side is
        /// a uint32 and casting a negative straight across would give ~4 billion bytes of "override". This is
        /// the shape of ServerEngineAgentHost.ToWire / DeviceEngineAgentHost.ToWire.
        /// </summary>
        static uint CapToWire(int bytes)
        {
            if (bytes <= 0)
                return 0u;

            return bytes > int.MaxValue ? (uint)int.MaxValue : (uint)bytes;
        }

        /// <summary>And proto -> page, where a huge uint must not land on a NEGATIVE int cap.</summary>
        static int CapFromWire(uint bytes) => bytes > int.MaxValue ? int.MaxValue : (int)bytes;

        /// <summary>The cap alone, both directions — exactly the line each host adds beside its other fields.</summary>
        static Agent MemoryCapToProto(AgentDefinition agent) => new()
        {
            Id = agent.Id ?? string.Empty,
            Name = agent.Name ?? string.Empty,
            MemoryMaxBytes = CapToWire(agent.MemoryMaxBytes)
        };

        static AgentDefinition MemoryCapToDefinition(Agent agent) => new()
        {
            Id = agent.Id ?? string.Empty,
            Name = agent.Name ?? string.Empty,
            MemoryMaxBytes = CapFromWire(agent.MemoryMaxBytes)
        };

        /// <summary>Exactly what both hosts' ToProto set for this field.</summary>
        static Agent ToProto(AgentDefinition agent) => new()
        {
            Id = agent.Id ?? string.Empty,
            Name = agent.Name ?? string.Empty,
            ImageProxyConnectionId = agent.ImageProxyConnectionId ?? string.Empty
        };

        /// <summary>Exactly what both hosts do reading an Agent back (page -> definition).</summary>
        static AgentDefinition ToDefinition(Agent agent) => new()
        {
            Id = agent.Id ?? string.Empty,
            Name = agent.Name ?? string.Empty,
            ImageProxyConnectionId = agent.ImageProxyConnectionId ?? string.Empty
        };

        [Fact]
        public void A_save_does_not_delete_the_image_connection()
        {
            AgentDefinition original = new()
            {
                Id = "software-1",
                Name = "Software I",
                ImageProxyConnectionId = "a1b2c3d4-0000-4000-8000-000000000001"
            };

            // definition -> proto -> (the JSON agents.json writes) -> proto -> definition.
            AgentList list = new AgentList();
            list.Agents.Add(ToProto(original).Clone());

            AgentList reloaded = AgentList.Parser.ParseJson(list.ToString());
            AgentDefinition read = ToDefinition(reloaded.Agents[0]);

            Assert.Equal("a1b2c3d4-0000-4000-8000-000000000001", read.ImageProxyConnectionId);
            Assert.True(original.SameAs(read));
        }

        /// <summary>
        /// The memory cap's half of the same trap. ⚠️ A definition that loses <c>MemoryMaxBytes</c> anywhere
        /// between the form and the record comes back carrying 0, which does not fail loudly — it quietly
        /// reverts the agent to the ENGINE-level cap, and only the next over-cap write says anything at all.
        /// So the cap is pinned here at every hop it makes: JSON out, JSON in, then proto out and back.
        /// </summary>
        [Fact]
        public void A_save_does_not_delete_the_memory_cap()
        {
            AgentDefinition original = new()
            {
                Id = "software-1",
                Name = "Software I",
                MemoryMaxBytes = 8192
            };

            // export -> import (the package file), which is where Clone() could drop it.
            AgentPackageRead imported = AgentPackage.Read(
                Encoding.UTF8.GetBytes(AgentPackage.ToJson(original)));
            Assert.True(imported.Ok, imported.Error);
            Assert.Equal(8192, imported.Agent.MemoryMaxBytes);

            // then the wire: definition -> proto -> agents.json -> proto -> definition.
            AgentList list = new AgentList();
            list.Agents.Add(MemoryCapToProto(imported.Agent).Clone());

            AgentList reloaded = AgentList.Parser.ParseJson(list.ToString());
            AgentDefinition read = MemoryCapToDefinition(reloaded.Agents[0]);

            Assert.Equal(8192, read.MemoryMaxBytes);
            Assert.True(original.SameAs(read));
            Assert.Contains("\"memoryMaxBytes\": 8192", list.ToString());
        }

        /// <summary>An empty cap stays empty rather than becoming a nonsense uint32 on the way out.</summary>
        [Fact]
        public void No_memory_cap_means_no_cap_field_and_never_an_absurd_uint()
        {
            AgentDefinition original = new() { Id = "software-1", Name = "Software I" };

            // 0 means "use the engine-level memory cap" — it must NOT wrap to uint.MaxValue (-1 cast), which
            // the resolver would read as an enormous override instead of "say nothing".
            Agent message = MemoryCapToProto(original);
            Assert.Equal(0u, message.MemoryMaxBytes);
            Assert.DoesNotContain("memoryMaxBytes", message.ToString());
        }

        /// <summary>
        /// The cap lives at a stable proto number under a key a person can find in agents.json, which a
        /// hand-edited record depends on. Looked up by NAME so a rename breaks it rather than slipping past.
        /// </summary>
        [Fact]
        public void The_memory_cap_is_a_uint_named_memory_max_bytes_at_number_16()
        {
            var field = Agent.Descriptor.FindFieldByName("memory_max_bytes");

            Assert.NotNull(field);
            Assert.Equal(16, field!.FieldNumber);
            // A uint32 on the wire, which is what lets an agent's own cap exceed int.MaxValue at all; the
            // hosts clamp it on the way in rather than letting the engine see a negative.
            Assert.Equal(Google.Protobuf.Reflection.FieldType.UInt32, field.FieldType);
            Assert.Equal("memoryMaxBytes", field.JsonName);
        }

        [Fact]
        public void The_field_is_a_string_named_image_proxy_connection_id_at_number_15()
        {
            // Looked up by NAME through the descriptor rather than through the C# property: the assertion is
            // about what the PROTO says, which is what a renumber or a rename breaks.
            var field = Agent.Descriptor.FindFieldByName("image_proxy_connection_id");

            Assert.NotNull(field);
            var number = field!.FieldNumber;
            var name = field.Name;
            var jsonName = field.JsonName;

            Assert.Equal(15, number);
            Assert.Equal("image_proxy_connection_id", name);

            // agents.json is edited by hand, so the JSON key is what a person will actually look for.
            Assert.Equal("imageProxyConnectionId", jsonName);
        }
    }
}
