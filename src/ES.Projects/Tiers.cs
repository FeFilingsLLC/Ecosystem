using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ES.Projects
{
    /// <summary>
    /// How hard a card is to get right, in the owner's vocabulary — and the map from that class of work to
    /// the agents allowed to do it.
    ///
    /// ⚠️ THE POINT IS NOT "WHICH MODEL IS BIGGER". A tier records what the owner has decided to TRUST an
    /// agent with: a 27B that has not read the conventions will still produce a bad schema, and a 1.5B with
    /// the right brief is fine at a rename. So the vocabulary is about the cost of being wrong, not effort:
    ///
    ///   mechanical  the answer is already in the card; no judgement          (rename links, bump a version)
    ///   standard    implement to a written brief; the decisions are made     (add this filter to /blog)
    ///   design      the SHAPE is the work; a wrong answer costs months        (schema, protocol, where a
    ///                                                                        capability belongs)
    ///
    /// ⚠️ A CARD WITH NO TIER IS UNCHANGED. It goes where it went before — its explicit assignee, else the
    /// burn's orchestrator. Tiering is something the owner turns on per card, and it never lowers the
    /// default safety of an existing board.
    /// </summary>
    public static class TierRules
    {
        public const string Mechanical = "mechanical";
        public const string Standard = "standard";
        public const string Design = "design";

        public static readonly string[] Names = { Mechanical, Standard, Design };

        /// <summary>null/blank means "not labelled". Anything else must be one of the three.</summary>
        public static string Normalize(string tier, string what = "tier")
        {
            if (string.IsNullOrWhiteSpace(tier))
                return null;

            string wanted = tier.Trim().ToLowerInvariant();

            if (Names.Contains(wanted))
                return wanted;

            throw BoardStore.Refusal.Bad(
                $"[{tier.Trim()}] is not a {what} — use one of {string.Join(", ", Names)} "
                + "(mechanical: the answer is in the card; standard: implement a written brief; "
                + "design: the shape is the work).");
        }

        /// <summary>Higher is more consequential. -1 for "not labelled".</summary>
        public static int Rank(string tier) => Array.IndexOf(Names, tier ?? string.Empty);
    }

    /// <summary>
    /// One (engine, agent) pair in a tier.
    ///
    /// ⚠️ AN AGENT ID IS SCOPED TO AN ENGINE. Two engines can both have a `software-1`, and before this was
    /// recorded a single flat list could not tell them apart — ticking one would have ticked both, and a
    /// design card could have been routed to a stranger's 1.5B on the other box. `engine` is the engine id
    /// from engines.json; "default" is the one the service was started with.
    /// </summary>
    public sealed class TierAgent
    {
        public string Engine { get; set; } = EngineDirectory.DefaultId;
        public string Agent { get; set; } = string.Empty;

        public static string Key(string engine, string agent) =>
            (string.IsNullOrWhiteSpace(engine) ? EngineDirectory.DefaultId : engine.Trim().ToLowerInvariant())
            + "/" + (agent ?? string.Empty).Trim();
    }

    /// <summary>
    /// Which agents may do each class of work, per board service.
    ///
    /// ⚠️ WHY A FILE beside engines.json and not a table: this is launch policy, like the engine list — it
    /// is read on every launch, the owner curates it by hand, and it must be legible on the box with `cat`.
    /// The board stores and ENFORCES it; the console is where it should be EDITED, because the console is
    /// the only place that can show which model sits behind each agent id.
    /// </summary>
    public sealed class TierDirectory
    {
        static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };

        readonly object _sync = new object();
        readonly string _path;

        public TierDirectory(string dataDir)
        {
            _path = Path.Combine(dataDir, "tiers.json");
        }

        /// <summary>tier → (engine, agent) pairs, in the order the owner gave them (the tie-break on load).</summary>
        public Dictionary<string, List<TierAgent>> All()
        {
            lock (_sync)
                return Read();
        }

        /// <summary>
        /// The agent ids mapped to one tier ON ONE ENGINE. A card is launched on the engine it names, so the
        /// routing question is always "who may do this work here".
        /// </summary>
        public IReadOnlyList<string> AgentsFor(string tier, string engineId)
        {
            if (string.IsNullOrWhiteSpace(tier))
                return Array.Empty<string>();

            string engine = string.IsNullOrWhiteSpace(engineId) ? EngineDirectory.DefaultId : engineId.Trim();

            Dictionary<string, List<TierAgent>> map = All();

            if (!map.TryGetValue(tier.Trim().ToLowerInvariant(), out List<TierAgent> agents))
                return Array.Empty<string>();

            return agents
                   .Where(a => string.Equals(a.Engine, engine, StringComparison.OrdinalIgnoreCase))
                   .Select(a => a.Agent)
                   .Where(a => !string.IsNullOrWhiteSpace(a))
                   .ToList();
        }

        /// <summary>Every agent named by any tier on that engine — what the "is this agent tiered?" question needs.</summary>
        public bool IsMapped(string tier, string engineId, string agentId) =>
            AgentsFor(tier, engineId).Any(a => string.Equals(a, agentId, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Replace the whole map. Validated before anything is written: an unknown tier name, an engine this
        /// board does not have, or an agent that engine does not have would otherwise sit in the file looking
        /// authoritative and refuse every launch on that tier months later.
        /// </summary>
        public Dictionary<string, List<TierAgent>> Save(Dictionary<string, List<TierAgent>> map,
                                                        IReadOnlyDictionary<string, IReadOnlyCollection<string>> rostersByEngine)
        {
            if (map == null)
                throw BoardStore.Refusal.Bad("a tier map needs a body");

            Dictionary<string, List<TierAgent>> clean = new Dictionary<string, List<TierAgent>>(StringComparer.Ordinal);

            foreach (KeyValuePair<string, List<TierAgent>> pair in map)
            {
                string tier = TierRules.Normalize(pair.Key, "tier name");

                List<TierAgent> entries = new List<TierAgent>();
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (TierAgent entry in pair.Value ?? new List<TierAgent>())
                {
                    string engine = string.IsNullOrWhiteSpace(entry?.Engine)
                        ? EngineDirectory.DefaultId
                        : entry.Engine.Trim().ToLowerInvariant();

                    string agent = (entry?.Agent ?? string.Empty).Trim();

                    if (agent.Length == 0)
                        continue;

                    if (rostersByEngine == null || !rostersByEngine.TryGetValue(engine, out IReadOnlyCollection<string> roster))
                        throw BoardStore.Refusal.Bad(
                            $"tier [{tier}] names [{agent}] on engine [{engine}], which this board does not have");

                    if (roster == null)
                        throw BoardStore.Refusal.Conflict(
                            $"tier [{tier}] names [{agent}] but engine [{engine}] could not be asked for its roster, "
                            + "so it cannot be checked. Nothing was saved — retry.");

                    if (!roster.Any(a => string.Equals(a, agent, StringComparison.OrdinalIgnoreCase)))
                        throw BoardStore.Refusal.Bad(
                            $"engine [{engine}] has no agent [{agent}], so tier [{tier}] cannot name it");

                    if (seen.Add(TierAgent.Key(engine, agent)))
                        entries.Add(new TierAgent { Engine = engine, Agent = agent });
                }

                clean[tier] = entries;
            }

            lock (_sync)
            {
                File.WriteAllText(_path, JsonSerializer.Serialize(new { tiers = clean }, Json));
            }

            return clean;
        }

        Dictionary<string, List<TierAgent>> Read()
        {
            if (!File.Exists(_path))
                return new Dictionary<string, List<TierAgent>>(StringComparer.Ordinal);

            Dictionary<string, List<TierAgent>> map = new Dictionary<string, List<TierAgent>>(StringComparer.Ordinal);

            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(_path));

                if (!document.RootElement.TryGetProperty("tiers", out JsonElement tiers)
                    || tiers.ValueKind != JsonValueKind.Object)
                    return map;

                foreach (JsonProperty tier in tiers.EnumerateObject())
                {
                    if (tier.Value.ValueKind != JsonValueKind.Array)
                        continue;

                    List<TierAgent> entries = new List<TierAgent>();

                    foreach (JsonElement item in tier.Value.EnumerateArray())
                    {
                        // ⚠️ A plain string is the FIRST format — engine-less, which meant "the service's own
                        // engine". Read it that way so an existing file keeps its meaning after the upgrade.
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string id = item.GetString();

                            if (!string.IsNullOrWhiteSpace(id))
                                entries.Add(new TierAgent { Engine = EngineDirectory.DefaultId, Agent = id.Trim() });

                            continue;
                        }

                        if (item.ValueKind != JsonValueKind.Object)
                            continue;

                        string agent = item.TryGetProperty("agent", out JsonElement a) && a.ValueKind == JsonValueKind.String
                            ? a.GetString()
                            : null;

                        string engine = item.TryGetProperty("engine", out JsonElement e) && e.ValueKind == JsonValueKind.String
                            ? e.GetString()
                            : EngineDirectory.DefaultId;

                        if (!string.IsNullOrWhiteSpace(agent))
                            entries.Add(new TierAgent
                            {
                                Engine = string.IsNullOrWhiteSpace(engine) ? EngineDirectory.DefaultId : engine.Trim().ToLowerInvariant(),
                                Agent = agent.Trim()
                            });
                    }

                    map[tier.Name.Trim().ToLowerInvariant()] = entries;
                }

                return map;
            }
            catch (Exception)
            {
                // ⚠️ An unreadable file must not throw on every launch: the board works, just untiered, and the
                // next save rewrites it. A boot loop over a typo in a config file is worse than the typo.
                return new Dictionary<string, List<TierAgent>>(StringComparer.Ordinal);
            }
        }
    }

    /// <summary>
    /// The one place the tier policy becomes an agent id. Used by an explicit launch AND by the burn loop,
    /// so the two cannot disagree about who may do what.
    /// </summary>
    public static class TierRouter
    {
        /// <summary>
        /// The agent that should do this card, or a refusal in words. `mapped` is already scoped to the
        /// engine the card runs on.
        ///
        /// Order: an explicit assignee that the tier ALLOWS wins (routines name agents, and that must keep
        /// working); otherwise the mapped agent carrying the fewest live cards; otherwise a refusal. A tier
        /// with nobody mapped is refused rather than widened — silently using "some agent" is how a design
        /// card lands on a 1.5B.
        /// </summary>
        public static string Choose(string tier, string explicitAgent, IReadOnlyList<string> mapped,
                                    IReadOnlyDictionary<string, int> liveCards,
                                    IReadOnlyCollection<string> roster, out string refusal)
        {
            refusal = null;

            if (string.IsNullOrWhiteSpace(tier))
                return string.IsNullOrWhiteSpace(explicitAgent) ? null : explicitAgent.Trim();

            // ⚠️ A tier that names nobody is a REFUSAL, not "any agent". Widening here is exactly how a
            // design card ends up on the smallest model on the estate the first time a map is half-filled.
            if (mapped == null || mapped.Count == 0)
            {
                refusal = $"no agent is mapped to the [{tier}] tier on this card's engine — add one on the Tiers "
                          + "panel. Nothing was launched.";

                return null;
            }

            string wanted = explicitAgent?.Trim();

            if (!string.IsNullOrWhiteSpace(wanted))
            {
                if (mapped.Any(a => string.Equals(a, wanted, StringComparison.OrdinalIgnoreCase)))
                    return wanted;

                refusal = $"[{wanted}] is assigned this card, but it is not in the [{tier}] tier "
                          + $"({string.Join(", ", mapped)}). Clear the assignee, move the card to another tier, "
                          + "or add that agent on the Tiers panel — nothing was launched.";

                return null;
            }

            List<string> eligible = mapped
                .Where(a => roster == null || roster.Contains(a, StringComparer.OrdinalIgnoreCase))
                .ToList();

            if (eligible.Count == 0)
            {
                refusal = $"the [{tier}] tier names {string.Join(", ", mapped)}, and this engine has none of "
                          + "them. Add one on the Tiers panel — nothing was launched.";

                return null;
            }

            // Least-loaded wins; a tie keeps the owner's order, so the map reads as a preference list.
            return eligible
                .OrderBy(a => liveCards != null && liveCards.TryGetValue(a, out int count) ? count : 0)
                .First();
        }
    }
}
