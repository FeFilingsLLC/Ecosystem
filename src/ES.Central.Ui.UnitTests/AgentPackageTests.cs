using System;
using System.Collections.Generic;
using System.Text;
using ES.Central.Ui;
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
        DispatchableAgentIds = new List<string> { "lead" }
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
    }
}
