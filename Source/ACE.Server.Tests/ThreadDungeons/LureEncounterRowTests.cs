using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.ThreadDungeons;
using ACE.Server.ThreadDungeons.Defs;
using ACE.Server.WorldObjects;

using static ACE.Server.Tests.ThreadDungeons.ThreadEncounterTestFixtures;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>
    /// Encounter Lures, Task 5: "taut" rows in encounters.json (ThreadEncounterTypeDef.Taut, the store's Validate and
    /// Parse rules) and ThreadEncounterLure.RowFor. A Taut row is the harder variant of a lureable kind, placed only
    /// through a Taut Lure or by admin, so it must be weight 0, of a lureable kind, and at most one per kind.
    ///
    /// Hand-built store JSON (no shipped taut rows exist yet). Pure: no world, no database, no PropertyManager read.
    /// </summary>
    [TestClass]
    public class LureEncounterRowTests
    {
        private const string PlainShrine = "{\"id\":\"shrine\",\"kind\":\"shrine\",\"weight\":1}";

        private static ThreadEncounterStore Parse(List<string> diagnostics, params string[] rows)
            => ThreadEncounterStore.Parse("{\"version\":1,\"types\":[" + string.Join(",", rows) + "]}", null, diagnostics);

        private static string Taut(string id, string kind, string weight = "0")
            => "{\"id\":\"" + id + "\",\"kind\":\"" + kind + "\",\"taut\":true" + (weight == null ? "" : ",\"weight\":" + weight) + "}";

        [TestMethod]
        public void A_taut_row_with_weight_above_zero_is_skipped()
        {
            var diagnostics = new List<string>();
            var store = Parse(diagnostics, PlainShrine, Taut("shrine_taut", "shrine", "0.5"));

            CollectionAssert.AreEqual(new[] { "shrine" }, store.Types.Select(t => t.Id).ToList(), "the plain row still loads");
            var d = diagnostics.Single();
            StringAssert.Contains(d, "type 'shrine_taut'");
            StringAssert.Contains(d, "a Taut row is placed only through a Lure or by admin");
            StringAssert.Contains(d, "skipped");

            // An absent weight defaults to 1, so it is refused too.
            diagnostics.Clear();
            Assert.AreEqual(0, Parse(diagnostics, Taut("shrine_taut", "shrine", null)).Types.Count);
            StringAssert.Contains(diagnostics.Single(), "a Taut row is placed only through a Lure or by admin");

            // Control: the same row at weight 0 loads, carrying Taut.
            diagnostics.Clear();
            var ok = Parse(diagnostics, Taut("shrine_taut", "shrine")).Types.Single();
            Assert.AreEqual(0, diagnostics.Count, string.Join("\n", diagnostics));
            Assert.IsTrue(ok.Taut);
            Assert.AreEqual(0.0, ok.Weight);
        }

        [TestMethod]
        public void A_taut_peddler_row_is_skipped()
        {
            var diagnostics = new List<string>();
            var store = Parse(diagnostics, PlainShrine, Taut("peddler_taut", PeddlerEncounterType.KindName), Taut("mystery_taut", "mystery"));

            CollectionAssert.AreEqual(new[] { "shrine" }, store.Types.Select(t => t.Id).ToList());
            Assert.AreEqual(2, diagnostics.Count, string.Join("\n", diagnostics));
            StringAssert.Contains(diagnostics[0], "type 'peddler_taut'");
            StringAssert.Contains(diagnostics[0], "lure-able");
            StringAssert.Contains(diagnostics[1], "type 'mystery_taut'");

            // Control: every lureable kind takes a taut row, and a plain peddler row is untouched.
            diagnostics.Clear();
            var rows = ThreadEncounterLure.LureableKinds.Select(k => Taut(k + "_taut", k))
                .Concat(new[] { "{\"id\":\"peddler\",\"kind\":\"peddler\",\"weight\":1}" }).ToArray();
            Assert.AreEqual(6, Parse(diagnostics, rows).Types.Count, string.Join("\n", diagnostics));
            Assert.AreEqual(0, diagnostics.Count, string.Join("\n", diagnostics));
        }

        [TestMethod]
        public void A_second_taut_row_of_a_kind_is_skipped()
        {
            var diagnostics = new List<string>();
            var store = Parse(diagnostics, Taut("shrine_taut", "shrine"), PlainShrine, Taut("shrine_taut_2", "shrine"), Taut("golem_taut", "golem"));

            CollectionAssert.AreEqual(new[] { "shrine_taut", "shrine", "golem_taut" }, store.Types.Select(t => t.Id).ToList(), "the first taut row stands, the rest of the file loads");
            var d = diagnostics.Single();
            StringAssert.Contains(d, "shrine_taut_2");
            StringAssert.Contains(d, "skipped");

            // Control: a second PLAIN row of a kind is still fine.
            diagnostics.Clear();
            Assert.AreEqual(2, Parse(diagnostics, PlainShrine, "{\"id\":\"shrine_b\",\"kind\":\"shrine\",\"weight\":1}").Types.Count);
            Assert.AreEqual(0, diagnostics.Count, string.Join("\n", diagnostics));
        }

        [TestMethod]
        public void RowFor_picks_the_plain_and_the_taut_row_separately()
        {
            var diagnostics = new List<string>();
            var types = Parse(diagnostics, Taut("shrine_taut", "shrine"), PlainShrine, "{\"id\":\"shrine_b\",\"kind\":\"shrine\",\"weight\":1}",
                "{\"id\":\"golem\",\"kind\":\"golem\",\"weight\":1}").Types;
            Assert.AreEqual(0, diagnostics.Count, string.Join("\n", diagnostics));

            Assert.AreEqual("shrine", ThreadEncounterLure.RowFor(types, "shrine", false).Id, "first plain row of the kind, past an earlier taut row");
            Assert.AreEqual("shrine_taut", ThreadEncounterLure.RowFor(types, "shrine", true).Id);
            Assert.AreEqual("golem", ThreadEncounterLure.RowFor(types, "golem", false).Id);
            Assert.IsNull(ThreadEncounterLure.RowFor(types, "golem", true), "no taut golem row");
            Assert.IsNull(ThreadEncounterLure.RowFor(types, "jump", false), "no row of the kind at all");
            Assert.IsNull(ThreadEncounterLure.RowFor(types, "Shrine", false), "kind match is ordinal");
            Assert.IsNull(ThreadEncounterLure.RowFor(types, null, false));
            Assert.IsNull(ThreadEncounterLure.RowFor(null, "shrine", false));
        }

        [TestMethod]
        public void A_weight_zero_taut_row_never_fills_a_random_slot()
        {
            var diagnostics = new List<string>();
            var store = Parse(diagnostics, PlainShrine, Taut("shrine_taut", "shrine"));
            Assert.AreEqual(2, store.Types.Count, string.Join("\n", diagnostics));

            var candidates = Enumerable.Range(0, 12)
                .Select(i => Candidate(Point(DungeonCell(), i * 31f, 0f, clearance: 4f, depth: 3)))
                .ToList();

            var plainPicks = 0;

            for (var seed = 0; seed < 200; seed++)
            {
                var plan = ThreadEncounterPicker.Pick(Request(store.Types, candidates, seed: seed, max: 3));

                Assert.IsFalse(plan.Picks.Any(p => p.Def.Id == "shrine_taut"), $"seed {seed} picked the taut row");
                Assert.IsFalse(plan.Fallbacks.Values.Any(list => list.Any(f => f.Def.Id == "shrine_taut")), $"seed {seed} queued the taut row as a fallback");
                plainPicks += plan.Picks.Count(p => p.Def.Id == "shrine");
            }

            // Positive control: the picker did fill slots over these seeds, with the plain row.
            Assert.IsTrue(plainPicks > 0, "the plain shrine was never picked, so the test proves nothing");

            // With a plain row beside it, ChooseByWeight alone never lands on weight 0, so that half cannot see the
            // weight gate in TypeUnavailable. A store holding ONLY the taut row reaches it: the weighted draw's
            // last-row fallback would return the taut row if the gate let it into the fitting set.
            var tautOnly = Parse(diagnostics, Taut("shrine_taut", "shrine"));
            Assert.AreEqual(1, tautOnly.Types.Count, string.Join("\n", diagnostics));

            for (var seed = 0; seed < 200; seed++)
            {
                var plan = ThreadEncounterPicker.Pick(Request(tautOnly.Types, candidates, seed: seed, max: 3));
                Assert.AreEqual(0, plan.Picks.Count, $"seed {seed} filled a random slot from a taut-only store");
            }
        }

        // ---- the shipped Taut rows (Encounter Lures Task 11) ---------------------------------------------------------

        private static List<ThreadEncounterTypeDef> ShippedTypes()
        {
            var text = File.ReadAllText(Path.Combine(ThreadDungeonStoreTests.FindDynamicDir(), ThreadEncounterStore.FileName));
            var diagnostics = new List<string>();
            var types = ThreadEncounterStore.Parse(text, null, diagnostics).Types.ToList();
            Assert.AreEqual(0, diagnostics.Count, string.Join("\n", diagnostics));
            return types;
        }

        private static ThreadEncounterInstance ShippedInstance(ThreadEncounterTypeDef def, IThreadEncounterType type, out ThreadDungeonRun run)
        {
            var point = Point(DungeonCell(), 0, 0);
            run = DungeonRun(new[] { point });
            return run.NewEncounterInstance(new ThreadEncounterPick(1, Type(def.Id, kind: def.Kind), Candidate(point), 7), type);
        }

        [TestMethod]
        public void Every_lureable_kind_ships_one_taut_row_at_weight_zero()
        {
            var types = ShippedTypes();

            foreach (var kind in ThreadEncounterLure.LureableKinds)
            {
                var taut = ThreadEncounterLure.RowFor(types, kind, true);
                Assert.IsNotNull(taut, kind + " has a shipped taut row");
                Assert.AreEqual(kind + "_taut", taut.Id);
                Assert.IsTrue(taut.Taut && taut.Enabled);
                Assert.AreEqual(0.0, taut.Weight);
                Assert.AreEqual(1, types.Count(t => t.Kind == kind && t.Taut), kind);
                Assert.IsFalse(ThreadEncounterLure.RowFor(types, kind, false).Taut, kind + " plain row is not the taut one");
            }
        }

        [TestMethod]
        public void A_taut_row_copies_its_plain_rows_placement_and_cap()
        {
            var types = ShippedTypes();

            foreach (var kind in ThreadEncounterLure.LureableKinds)
            {
                var plain = ThreadEncounterLure.RowFor(types, kind, false);
                var taut = ThreadEncounterLure.RowFor(types, kind, true);

                Assert.AreEqual(JsonSerializer.Serialize(plain.Placement), JsonSerializer.Serialize(taut.Placement), kind + " placement");
                Assert.AreEqual(plain.MaxPerRun, taut.MaxPerRun, kind + " maxPerRun");
            }

            Assert.AreEqual(1, ThreadEncounterLure.RowFor(types, "gamble", true).MaxPerRun, "the gamble cap carries");
        }

        [TestMethod]
        public void Shipped_taut_rows_reach_their_hooks_with_two_rolls()
        {
            var types = ShippedTypes();
            var two = new List<Player> { null, null };

            // Defense: 2 rolls x 2 winners.
            {
                var def = ThreadEncounterLure.RowFor(types, "defense", true);
                var config = DefenseEncounterType.ParseConfig(def.Config, null, out var error);
                Assert.IsNotNull(config, error);
                Assert.AreEqual(2, config.PrizeRolls);

                var instance = ShippedInstance(def, new DefenseEncounterType(), out var run);
                var view = new ACE.Server.WorldEvents.Hold.ThreadDefenseHoldView(ACE.Server.WorldEvents.Hold.ThreadDefenseHoldView.BuildTuning(240, 45));
                instance.State = new DefenseEncounterType.DefenseState(new ThreadEncounterPlaceRequest(run, null, instance, null), config, view, null);

                var savedMembers = DefenseEncounterType.MembersInside;
                var savedGrant = DefenseEncounterType.GrantPrize;
                var grants = 0;

                try
                {
                    DefenseEncounterType.MembersInside = _ => two;
                    DefenseEncounterType.GrantPrize = (r, p, kind) => { grants++; return true; };
                    DefenseEncounterType.OnDefenseSucceeded(instance, DefenseOutcome.Success);
                    Assert.AreEqual(4, grants, "defense");
                }
                finally
                {
                    DefenseEncounterType.MembersInside = savedMembers;
                    DefenseEncounterType.GrantPrize = savedGrant;
                }
            }

            // Jump: PayFinisher twice, 2 rolls each; the values the Taut Lure promises.
            {
                var def = ThreadEncounterLure.RowFor(types, "jump", true);
                var config = JumpEncounterType.ParseConfig(def.Config, out var error);
                Assert.IsNotNull(config, error);
                Assert.AreEqual(2, config.PrizeRolls);
                Assert.AreEqual(400u, config.DesignJumpSkill);
                Assert.AreEqual(12, config.Platforms);
                Assert.AreEqual(90L, config.TimeSeconds);

                var instance = ShippedInstance(def, new JumpEncounterType(), out _);
                instance.State = new JumpState(null, config);

                var saved = JumpEncounterType.GrantPrize;
                var grants = 0;

                try
                {
                    JumpEncounterType.GrantPrize = (r, p, kind) => { grants++; return true; };
                    JumpEncounterType.PayFinisher(instance, null);
                    JumpEncounterType.PayFinisher(instance, null);
                    Assert.AreEqual(4, grants, "jump");
                }
                finally
                {
                    JumpEncounterType.GrantPrize = saved;
                }
            }

            // Golem.
            {
                var def = ThreadEncounterLure.RowFor(types, "golem", true);
                var config = GolemEncounterType.ParseConfig(def.Config, null, out var error);
                Assert.IsNotNull(config, error);
                Assert.AreEqual(2, config.PrizeRolls);
                Assert.AreEqual(5, config.Rounds);

                var instance = ShippedInstance(def, new GolemEncounterType(), out var run);
                var state = new GolemState(new ThreadEncounterPlaceRequest(run, null, instance, run.EncounterContext), config, null);
                instance.State = state;

                var savedMembers = GolemEncounterType.MembersInside;
                var savedGrant = GolemEncounterType.GrantPrize;
                var grants = 0;

                try
                {
                    GolemEncounterType.MembersInside = _ => two;
                    GolemEncounterType.GrantPrize = (r, p, kind) => { grants++; return true; };
                    GolemEncounterType.PayWinners(instance, state);
                    Assert.AreEqual(4, grants, "golem");
                }
                finally
                {
                    GolemEncounterType.MembersInside = savedMembers;
                    GolemEncounterType.GrantPrize = savedGrant;
                }
            }

            // Gamble.
            {
                var def = ThreadEncounterLure.RowFor(types, "gamble", true);
                var config = GambleEncounterType.ParseConfig(def.Config, out var error);
                Assert.IsNotNull(config, error);
                Assert.AreEqual(2, config.PrizeRolls);
                Assert.IsTrue(config.Waves.Sum(w => w.PortalsMax * w.PerPortalMax) <= GambleConfig.MaxTotalEnemies, "gamble enemy total");
                Assert.IsTrue(config.Waves.Sum(w => w.PortalsMax * w.PerPortalMax) <= 24);

                var instance = ShippedInstance(def, new GambleEncounterType(), out var run);
                var state = new GambleState(new ThreadEncounterPlaceRequest(run, null, instance, run.EncounterContext), config, null);
                instance.State = state;

                var savedMembers = GambleEncounterType.MembersInside;
                var savedGrant = GambleEncounterType.GrantPrize;
                var grants = 0;

                try
                {
                    GambleEncounterType.MembersInside = _ => two;
                    GambleEncounterType.GrantPrize = (r, p, kind, waves) => { grants++; return true; };
                    GambleEncounterType.PayAndClose(instance, state, 3, "taken");
                    Assert.AreEqual(4, grants, "gamble");
                }
                finally
                {
                    GambleEncounterType.MembersInside = savedMembers;
                    GambleEncounterType.GrantPrize = savedGrant;
                }
            }

            // Shrine: the ambush pays 2 (1 roll x 2 members), the blessing cap and adds are the Taut ones.
            {
                var def = ThreadEncounterLure.RowFor(types, "shrine", true);
                var config = ShrineEncounterType.ParseConfig(def.Config, 1.25, new List<string>(), out var error);
                Assert.IsNotNull(config, error);
                Assert.AreEqual(1.5, config.BoonCap.Value, 1e-12);
                Assert.AreEqual(8, config.AddsMin);
                Assert.AreEqual(11, config.AddsMax);
                Assert.AreEqual(1, config.PrizeRolls);
                Assert.AreEqual(6, config.Boons.Count);
                Assert.IsTrue(config.Boons.All(b => Math.Abs(b.Magnitude - 1.5) < 1e-12), "all six boons at 1.5");

                var instance = ShippedInstance(def, new ShrineEncounterType(), out var run);
                var state = new ShrineEncounterType.ShrineState(new ThreadEncounterPlaceRequest(run, null, instance, null), config);
                instance.State = state;

                var savedMembers = ShrineEncounterType.MembersInside;
                var savedGrant = ShrineEncounterType.GrantPrize;
                var grants = 0;

                try
                {
                    ShrineEncounterType.MembersInside = _ => two;
                    ShrineEncounterType.GrantPrize = (r, p, kind) => { grants++; return true; };
                    Assert.AreEqual(2, ShrineEncounterType.PayAmbush(instance, state, "test"));
                    Assert.AreEqual(2, grants, "shrine");
                }
                finally
                {
                    ShrineEncounterType.MembersInside = savedMembers;
                    ShrineEncounterType.GrantPrize = savedGrant;
                }
            }
        }
    }
}
