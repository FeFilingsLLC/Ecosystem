using ES.Proto.Agents;
using Xunit;

namespace ES.Engine.UnitTests
{
    /// <summary>
    /// The image-generation connection an agent names, and how it travels through agents.json.
    ///
    /// The engine needs no code of its own for this field: LoadAgents parses the whole AgentList and
    /// SaveAgents writes each Agent's JSON, so a new proto field rides along for free. These tests pin the
    /// two properties that make that true and that would otherwise only be discovered in production:
    /// the key in the file is one a person can read (agents.json is edited by hand), and an agent written
    /// BEFORE this field existed still loads.
    /// </summary>
    public class AgentImageProxyConnectionTests
    {
        [Fact]
        public void A_saved_agent_carries_the_connection_under_a_readable_key()
        {
            Agent agent = new Agent { Id = "software-1", Name = "Software I" };
            agent.ImageProxyConnectionId = "a1b2c3d4-0000-4000-8000-000000000001";

            AgentList list = new AgentList();
            list.Agents.Add(agent.Clone());

            string json = list.ToString();

            // camelCase, as every other key in the file is: no [JsonName] is needed to keep it legible.
            Assert.Contains("\"imageProxyConnectionId\": \"a1b2c3d4-0000-4000-8000-000000000001\"", json);

            AgentList reloaded = AgentList.Parser.ParseJson(json);
            Assert.Single(reloaded.Agents);
            Assert.Equal("a1b2c3d4-0000-4000-8000-000000000001", reloaded.Agents[0].ImageProxyConnectionId);
        }

        [Fact]
        public void An_agent_with_the_key_absent_still_loads_and_its_field_is_empty()
        {
            // Hand-written exactly as agents.json looked before the field existed.
            string json = """
                { "agents": [ { "id": "software-1", "name": "Software I", "maxSteps": 40 } ] }
                """;

            AgentList list = AgentList.Parser.ParseJson(json);

            Assert.Single(list.Agents);
            Assert.Equal("software-1", list.Agents[0].Id);
            Assert.Equal(40, list.Agents[0].MaxSteps);

            // Empty means "fall back to the engine's own image connection" — NOT "may not generate", and
            // never the agent's chat connection. Absence must not be an error.
            Assert.Equal(string.Empty, list.Agents[0].ImageProxyConnectionId);
        }
    }
}
