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
