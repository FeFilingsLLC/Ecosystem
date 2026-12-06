using ES.Projects;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace ES.Projects.UnitTests
{
    /// <summary>
    /// The tier rules and the router. What is pinned here is the part that makes the feature safe: an
    /// unlabelled card is untouched, a labelled one cannot be given to an agent outside its tier, a tier with
    /// nobody mapped refuses rather than widening, and the least-loaded agent wins with the owner's order as
    /// the tie-break.
    /// </summary>
    public sealed class TierTests : IDisposable
    {
        readonly string _dir;

        public TierTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "tiers-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        static readonly string[] Roster = { "software-1", "software-3", "chiefTechnicalOfficer" };

        static readonly Dictionary<string, IReadOnlyCollection<string>> Rosters = new(StringComparer.OrdinalIgnoreCase)
        {
            ["default"] = Roster,
            ["dozen-prod"] = new[] { "software-1", "software-9" }
        };

        static TierAgent Agent(string id, string engineId = "default") => new TierAgent { Engine = engineId, Agent = id };

        // ---- the vocabulary ---------------------------------------------------------------------------

        [Fact]
        public void Blank_means_not_labelled_and_anything_else_must_be_a_tier()
        {
            Assert.Null(TierRules.Normalize(""));
            Assert.Null(TierRules.Normalize(null));
            Assert.Equal("design", TierRules.Normalize("DESIGN"));
            Assert.Equal("mechanical", TierRules.Normalize(" mechanical "));

            BoardStore.Refusal refusal = Assert.Throws<BoardStore.Refusal>(() => TierRules.Normalize("hard"));
            Assert.Equal(400, refusal.Status);
            Assert.Contains("mechanical, standard, design", refusal.Message);
        }

        [Fact]
        public void Rank_orders_them_and_missing_is_negative()
        {
            Assert.True(TierRules.Rank("design") > TierRules.Rank("standard"));
            Assert.True(TierRules.Rank("standard") > TierRules.Rank("mechanical"));
            Assert.True(TierRules.Rank(null) < 0);
        }

        // ---- the map ----------------------------------------------------------------------------------

        [Fact]
        public void The_map_round_trips_and_refuses_names_it_cannot_check()
        {
            TierDirectory tiers = new TierDirectory(_dir);

            Dictionary<string, List<TierAgent>> saved = tiers.Save(
                new Dictionary<string, List<TierAgent>>
                {
                    ["design"] = new List<TierAgent> { Agent("chiefTechnicalOfficer") },
                    ["mechanical"] = new List<TierAgent> { Agent("software-1"), Agent("software-1") }   // deduped
                }, Rosters);

            Assert.Equal(1, saved["mechanical"].Count);

            TierDirectory reopened = new TierDirectory(_dir);
            Assert.Equal("chiefTechnicalOfficer", reopened.AgentsFor("design", "default").Single());
            Assert.Empty(reopened.AgentsFor("standard", "default"));

            // Another engine's slice of the same tier is separate: an agent id belongs to one engine.
            Assert.Empty(reopened.AgentsFor("design", "dozen-prod"));
        }

        [Fact]
        public void The_map_refuses_an_unknown_tier_or_an_agent_the_engine_does_not_have()
        {
            TierDirectory tiers = new TierDirectory(_dir);

            BoardStore.Refusal badTier = Assert.Throws<BoardStore.Refusal>(() =>
                tiers.Save(new Dictionary<string, List<TierAgent>> { ["hard"] = new List<TierAgent> { Agent("software-1") } }, Rosters));
            Assert.Equal(400, badTier.Status);

            BoardStore.Refusal badAgent = Assert.Throws<BoardStore.Refusal>(() =>
                tiers.Save(new Dictionary<string, List<TierAgent>> { ["design"] = new List<TierAgent> { Agent("nobody") } }, Rosters));
            Assert.Equal(400, badAgent.Status);
            Assert.Contains("no agent [nobody]", badAgent.Message);

            BoardStore.Refusal badEngine = Assert.Throws<BoardStore.Refusal>(() =>
                tiers.Save(new Dictionary<string, List<TierAgent>> { ["design"] = new List<TierAgent> { Agent("software-1", "nowhere") } }, Rosters));
            Assert.Equal(400, badEngine.Status);
            Assert.Contains("which this board does not have", badEngine.Message);

            // An engine that could not be asked leaves a null roster: naming an agent on it is refused.
            Dictionary<string, IReadOnlyCollection<string>> unanswered = new(StringComparer.OrdinalIgnoreCase)
            {
                ["default"] = null
            };

            BoardStore.Refusal unchecked_ = Assert.Throws<BoardStore.Refusal>(() =>
                tiers.Save(new Dictionary<string, List<TierAgent>> { ["design"] = new List<TierAgent> { Agent("software-1") } }, unanswered));
            Assert.Equal(409, unchecked_.Status);
        }

        [Fact]
        public void The_same_agent_id_on_two_engines_is_two_entries()
        {
            TierDirectory tiers = new TierDirectory(_dir);

            tiers.Save(new Dictionary<string, List<TierAgent>>
            {
                ["design"] = new List<TierAgent> { Agent("chiefTechnicalOfficer"), Agent("software-9", "dozen-prod") }
            }, Rosters);

            TierDirectory reopened = new TierDirectory(_dir);

            Assert.Equal(new[] { "chiefTechnicalOfficer" }, reopened.AgentsFor("design", "default"));
            Assert.Equal(new[] { "software-9" }, reopened.AgentsFor("design", "dozen-prod"));
            Assert.Empty(reopened.AgentsFor("design", "somewhere-else"));
        }

        [Fact]
        public void The_old_plain_string_format_still_reads_as_the_default_engine()
        {
            // The first file format was a flat list of ids; it meant "this service's own engine".
            File.WriteAllText(Path.Combine(_dir, "tiers.json"),
                              "{\"tiers\":{\"design\":[\"chiefTechnicalOfficer\"]}}");

            TierDirectory tiers = new TierDirectory(_dir);

            Assert.Equal(new[] { "chiefTechnicalOfficer" }, tiers.AgentsFor("design", "default"));
            Assert.Empty(tiers.AgentsFor("design", "dozen-prod"));
        }

        [Fact]
        public void A_corrupt_file_reads_as_empty_rather_than_stopping_the_board()
        {
            File.WriteAllText(Path.Combine(_dir, "tiers.json"), "{ not json");

            Assert.Empty(new TierDirectory(_dir).All());
        }

        // ---- the router -------------------------------------------------------------------------------

        static Dictionary<string, int> Load(params (string Agent, int Cards)[] rows) =>
            rows.ToDictionary(r => r.Agent, r => r.Cards, StringComparer.OrdinalIgnoreCase);

        [Fact]
        public void An_unlabelled_card_is_untouched()
        {
            Assert.Equal("software-1", TierRouter.Choose(null, "software-1", new List<string>(), Load(), Roster, out _));
            Assert.Null(TierRouter.Choose(null, null, new List<string>(), Load(), Roster, out _));
        }

        [Fact]
        public void A_tier_with_nobody_mapped_refuses_rather_than_widening()
        {
            string chosen = TierRouter.Choose("design", null, new List<string>(), Load(), Roster, out string refusal);

            Assert.Null(chosen);
            Assert.Contains("no agent is mapped to the [design] tier", refusal);
            Assert.Contains("Nothing was launched", refusal);
        }

        [Fact]
        public void An_explicit_assignee_inside_the_tier_wins()
        {
            Assert.Equal("chiefTechnicalOfficer",
                TierRouter.Choose("design", "chiefTechnicalOfficer",
                                  new List<string> { "software-3", "chiefTechnicalOfficer" }, Load(), Roster, out _));
        }

        [Fact]
        public void An_explicit_assignee_outside_the_tier_is_refused_with_both_named()
        {
            string chosen = TierRouter.Choose("design", "software-1",
                                              new List<string> { "chiefTechnicalOfficer" }, Load(), Roster, out string refusal);

            Assert.Null(chosen);
            Assert.Contains("[software-1]", refusal);
            Assert.Contains("[design]", refusal);
            Assert.Contains("chiefTechnicalOfficer", refusal);
        }

        [Fact]
        public void The_least_loaded_mapped_agent_wins_and_a_tie_keeps_the_owners_order()
        {
            List<string> mapped = new List<string> { "software-3", "chiefTechnicalOfficer" };

            Assert.Equal("chiefTechnicalOfficer",
                TierRouter.Choose("design", null, mapped, Load(("software-3", 4)), Roster, out _));

            Assert.Equal("software-3",
                TierRouter.Choose("design", null, mapped, Load(), Roster, out _));
        }

        [Fact]
        public void A_map_naming_only_agents_this_engine_lacks_is_refused()
        {
            string chosen = TierRouter.Choose("standard", null, new List<string> { "kb-verifier" },
                                              Load(), Roster, out string refusal);

            Assert.Null(chosen);
            Assert.Contains("has none of them", refusal);
        }

        // ---- the card ---------------------------------------------------------------------------------

        [Fact]
        public void A_card_keeps_its_tier_through_an_edit_that_does_not_mention_it_and_clears_it_when_asked()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("probe", "Probe", "", "roger", "lan");
            BoardStore.Column todo = box.Store.CreateColumn(board.Id, "Todo", "roger", "lan");

            BoardStore.Card card = box.Store.CreateCard(board.Id, todo.Id, "Design the importer", "", null,
                                                        "default", "chiefTechnicalOfficer", "design", null, null,
                                                        Roster, "roger", "lan");

            Assert.Equal("design", card.Tier);

            // An edit from the CLI that never mentions the tier must not wipe the label.
            BoardStore.Card edited = box.Store.UpdateCard(card.Id, "Design the importer", "more words", "",
                                                          "default", "chiefTechnicalOfficer", null, false, null,
                                                          false, card.Version, Roster, "roger", "lan");
            Assert.Equal("design", edited.Tier);

            // …and an explicit blank clears it.
            BoardStore.Card cleared = box.Store.UpdateCard(edited.Id, "Design the importer", "more words", "",
                                                           "default", "chiefTechnicalOfficer", "", true, null,
                                                           false, edited.Version, Roster, "roger", "lan");
            Assert.Null(cleared.Tier);
        }

        [Fact]
        public void An_unknown_tier_on_a_card_is_refused()
        {
            using Sandbox box = new Sandbox();

            BoardStore.Board board = box.Store.CreateBoard("probe", "Probe", "", "roger", "lan");
            BoardStore.Column todo = box.Store.CreateColumn(board.Id, "Todo", "roger", "lan");

            BoardStore.Refusal refusal = Assert.Throws<BoardStore.Refusal>(() =>
                box.Store.CreateCard(board.Id, todo.Id, "x", "", null, "default", null, "hard", null, null,
                                     Roster, "roger", "lan"));

            Assert.Equal(400, refusal.Status);
        }
    }
}
