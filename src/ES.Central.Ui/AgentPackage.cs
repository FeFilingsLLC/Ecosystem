using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ES.Central.Ui
{
    /// <summary>
    /// The result of reading an agent package. Nothing is written by <see cref="AgentPackage.Read"/>: the
    /// page shows what would be imported before the person confirms.
    /// </summary>
    public sealed class AgentPackageRead
    {
        public bool Ok { get; init; }
        public string Error { get; init; } = string.Empty;
        public AgentDefinition Agent { get; init; }
        public string ExportedAt { get; init; } = string.Empty;
    }

    /// <summary>
    /// The portable form of ONE agent definition: a small JSON document that carries every field the engine
    /// stores for the agent plus its memory note. It carries no provider keys and no engine-local secrets —
    /// proxy connections are named by id, never by key.
    ///
    /// ⚠️ VERSIONED ENVELOPE, not a bare definition. The person importing a file needs to know it came from
    /// this product and which shape it is before anything lands; a file that is not an agent package is
    /// refused rather than half-understood.
    /// </summary>
    public static class AgentPackage
    {
        public const string KIND = "ecosystem-agent";
        public const int FORMAT_VERSION = 1;
        public const int MAX_PACKAGE_BYTES = 4 * 1024 * 1024;

        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        /// <summary>
        /// The engine's own agent-id rule: letters, digits, dash, underscore and dot, and never "." or "..".
        /// The id becomes a filename for the memory note, so a package cannot smuggle a path through it.
        /// Mirrors <c>ESEngineImpl.IsPlainAgentId</c>.
        /// </summary>
        public static bool IsValidAgentId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return false;

            foreach (char c in id)
            {
                if (!char.IsLetterOrDigit(c) && c != '-' && c != '_' && c != '.')
                    return false;
            }

            return id != "." && id != "..";
        }

        public static string ToJson(AgentDefinition agent, DateTimeOffset? exportedAt = null)
        {
            if (agent == null)
                throw new ArgumentNullException(nameof(agent));

            Document document = new Document
            {
                Kind = KIND,
                FormatVersion = FORMAT_VERSION,
                ExportedAt = (exportedAt ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
                Agent = agent.Clone()
            };

            return JsonSerializer.Serialize(document, Options);
        }

        /// <summary>
        /// Parse and validate a package. Returns a refusal with a readable message rather than throwing for
        /// malformed input; a package is somebody else's file and must not be able to crash the page.
        /// </summary>
        public static AgentPackageRead Read(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
                return Refuse("The file is empty.");

            if (bytes.Length > MAX_PACKAGE_BYTES)
                return Refuse($"The file is larger than {MAX_PACKAGE_BYTES / (1024 * 1024)} MB.");

            Document document;

            try
            {
                document = JsonSerializer.Deserialize<Document>(bytes, Options);
            }
            catch (JsonException exc)
            {
                return Refuse("That file is not valid JSON: " + exc.Message);
            }
            catch (Exception exc)
            {
                return Refuse("That file could not be read: " + exc.Message);
            }

            if (document == null)
                return Refuse("The file contains no agent package.");

            if (!string.Equals(document.Kind, KIND, StringComparison.OrdinalIgnoreCase))
                return Refuse($"That is not an agent package (expected kind \"{KIND}\", found \"{document.Kind ?? string.Empty}\").");

            if (document.FormatVersion <= 0)
                return Refuse("The agent package has no format version.");

            if (document.FormatVersion > FORMAT_VERSION)
                return Refuse($"This package uses format version {document.FormatVersion}; this console understands version {FORMAT_VERSION}.");

            if (document.Agent == null)
                return Refuse("The package contains no agent definition.");

            AgentDefinition agent = document.Agent;

            if (!IsValidAgentId(agent.Id))
                return Refuse($"The agent id \"{agent.Id ?? string.Empty}\" is not usable: use letters, digits, dash, underscore or dot.");

            // ⚠️ A SEPARATE rule with its own message: IsValidAgentId mirrors ESEngineImpl.IsPlainAgentId
            // and stays unchanged. This is the engine's own check (ES.Proto.GlobalPromptId — the one
            // definition both components use): the id names the global system prompt's memory file, so
            // importing it would put the package's memory on the global prompt.
            if (ES.Proto.GlobalPromptId.IsReservedAgentId(agent.Id))
                return Refuse($"The agent id \"{agent.Id}\" belongs to the global system prompt, not to an agent: change the id in the package and import it again.");

            Normalize(agent);

            return new AgentPackageRead
            {
                Ok = true,
                Agent = agent,
                ExportedAt = document.ExportedAt ?? string.Empty
            };
        }

        private static AgentPackageRead Refuse(string error) => new AgentPackageRead { Ok = false, Error = error };

        private static void Normalize(AgentDefinition agent)
        {
            agent.Name ??= string.Empty;
            agent.Description ??= string.Empty;
            agent.Memory ??= string.Empty;

            // A loaded package is never left holding a null image connection: absent means "the engine's
            // own", which this type spells as the empty string, and a null here would go out on the wire on
            // the next save.
            agent.ImageProxyConnectionId ??= string.Empty;

            // Nothing to do for the numeric fields (MaxSteps, ... , MemoryMaxBytes): they are ints, a JSON
            // number always deserialises to one, and absent is already their meaningful zero — "use the
            // engine's own". No clamp is wanted either: clamping a cap here would rewrite somebody's file
            // on import, when the wire maps (both agent hosts) already clamp uint -> int at the edge.
            // MemoryMaxBytes is listed here so a reader looking for it finds it was considered, not missed.

            agent.SystemPrompt ??= new AgentPrompt();
            agent.SystemPrompt.Id ??= "sysPrompt";
            agent.SystemPrompt.Tag ??= "Assistant";
            agent.SystemPrompt.Text ??= string.Empty;
            agent.SystemPrompt.Parts = (agent.SystemPrompt.Parts ?? new List<PromptPart>())
                .Where(part => part != null)
                .ToList();

            agent.LlmProxy = (agent.LlmProxy ?? new List<AgentProxyChoice>())
                .Where(choice => choice != null)
                .Select(choice =>
                {
                    choice.Id ??= string.Empty;
                    choice.Url ??= string.Empty;
                    choice.Model ??= string.Empty;
                    choice.Tag ??= string.Empty;
                    choice.ProxyConnectionId ??= string.Empty;
                    return choice;
                })
                .ToList();

            agent.ToolIds = CleanList(agent.ToolIds);
            agent.SkillIds = CleanList(agent.SkillIds);
            agent.DispatchableAgentIds = CleanList(agent.DispatchableAgentIds);
        }

        private static List<string> CleanList(List<string> ids) =>
            (ids ?? new List<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToList();

        private sealed class Document
        {
            public string Kind { get; set; } = string.Empty;
            public int FormatVersion { get; set; }
            public string ExportedAt { get; set; } = string.Empty;
            public AgentDefinition Agent { get; set; }
        }
    }
}
