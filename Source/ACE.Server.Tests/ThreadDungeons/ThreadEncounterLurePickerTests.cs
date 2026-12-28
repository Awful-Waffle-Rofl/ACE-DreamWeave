using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.ThreadDungeons;
using ACE.Server.ThreadDungeons.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.ThreadDungeons.ThreadEncounterTestFixtures;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>
    /// Encounter Lures in the pure picker (ThreadEncounterPicker): the forced Lure slot on top of the drawn count
    /// (typed, Taut and Wayward), conversion, fallback, loss, the ceiling exemption, the forced pick's alternates, and
    /// the Taut whole-kind upgrade. No world, no PropertyManager key.
    /// </summary>
    [TestClass]
    public class ThreadEncounterLurePickerTests
    {
        private const string Shrine = "shrine";
        private const string Defense = "defense";
        private const string Jump = "jump";
        private const string Golem = "golem";
        private const string Gamble = "gamble";
        private const string Peddler = "peddler";

        private static ThreadEncounterTypeDef Row(string id, string kind, double weight = 1.0, bool taut = false, Action<ThreadEncounterPlacementDef> placement = null, int? maxPerRun = null)
        {
            var t = Type(id, kind, weight, placement: placement);
            t.Taut = taut;
            t.MaxPerRun = maxPerRun;
            return t;
        }

        private static ThreadEncounterTypeDef Taut(string kind, Action<ThreadEncounterPlacementDef> placement = null, int? maxPerRun = null)
            => Row(kind + "_taut", kind, 0, true, placement, maxPerRun);

        private static List<ThreadEncounterCandidate> Line(int count, float step = 30f, int depth = 3, float clearance = 4f)
            => Enumerable.Range(0, count).Select(i => Candidate(Point(DungeonCell(), i * step, 0f, clearance: clearance, depth: depth))).ToList();

        private static double[] AllOn(int n)
        {
            var w = new double[n + 1];
            w[n] = 1;
            return w;
        }

        private static ThreadEncounterPickRequest Lured(IEnumerable<ThreadEncounterTypeDef> types, IEnumerable<ThreadEncounterCandidate> candidates, string kind, bool taut,
            int seed = 7, int max = 2, IReadOnlyList<double> countWeights = null, bool outdoor = false)
        {
            var r = Request(types, candidates, seed, max, outdoor: outdoor);
            r.CountWeights = countWeights;
            r.Lure = new ThreadEncounterLureRequest { Kind = kind, Taut = taut };
            return r;
        }

        private static IEnumerable<ThreadEncounterPick> RandomPicks(ThreadEncounterPlan plan, int max)
            => plan.Picks.Where(p => p.Slot != ThreadEncounterPicker.LureSlotIndex(max));

        private static string RandomFingerprint(IEnumerable<ThreadEncounterPick> picks, bool withRow = true)
            => string.Join("|", picks.Select(p => $"{p.Slot}:{(withRow ? p.Def.Id : "")}:{p.Point.Point.X}:{p.Seed}"));

        // ---- typed and taut -------------------------------------------------------------------------------------

        [TestMethod]
        public void A_typed_lure_places_its_plain_row_on_top_of_a_zero_count()
        {
            var types = new[] { Row(Defense, Defense), Taut(Defense), Row(Shrine, Shrine) };
            var plan = ThreadEncounterPicker.Pick(Lured(types, Line(6), Defense, false, max: 2, countWeights: new double[] { 1 }));

            Assert.AreEqual(1, plan.Picks.Count);
            Assert.AreEqual(2, plan.Picks[0].Slot);
            Assert.AreEqual(Defense, plan.Picks[0].Def.Id);
            Assert.AreEqual(LureResult.Picked, plan.Lure.Result);
            Assert.AreSame(plan.Picks[0].Def, plan.Lure.Row);
            Assert.AreEqual(2, plan.Lure.Slot);
            Assert.AreEqual(0, plan.SlotsActive);
            Assert.AreEqual(2, plan.SlotsRolled);
        }

        [TestMethod]
        public void A_taut_lure_uses_the_weight_zero_taut_row()
        {
            var types = new[] { Row(Defense, Defense), Taut(Defense), Row(Shrine, Shrine) };
            var plan = ThreadEncounterPicker.Pick(Lured(types, Line(6), Defense, true, countWeights: new double[] { 1 }));

            Assert.AreEqual(1, plan.Picks.Count);
            Assert.AreEqual("defense_taut", plan.Picks[0].Def.Id);
            Assert.AreEqual(0.0, plan.Picks[0].Def.Weight);
            Assert.AreEqual(LureResult.Picked, plan.Lure.Result);

            // Control: unlured, the weight-0 Taut row never appears.
            for (var s = 0; s < 50; s++)
            {
                var unlured = Request(types, Line(6), s, 2);
                unlured.CountWeights = AllOn(2);
                Assert.IsFalse(ThreadEncounterPicker.Pick(unlured).Picks.Any(p => p.Def.Taut));
            }
        }

        [TestMethod]
        public void A_gamblers_lure_never_doubles()
        {
            var types = new[] { Row(Gamble, Gamble, weight: 50, maxPerRun: 1), Row(Defense, Defense), Row(Shrine, Shrine) };
            var sawGambleUnlured = false;

            for (var s = 0; s < 200; s++)
            {
                var plan = ThreadEncounterPicker.Pick(Lured(types, Line(10), Gamble, false, seed: s, max: 3, countWeights: AllOn(3)));

                Assert.AreEqual(LureResult.Picked, plan.Lure.Result, $"seed {s}");
                Assert.AreEqual(1, plan.Picks.Count(p => p.Def.Kind == Gamble), $"seed {s}");
                Assert.AreEqual(4, plan.Picks.Count, $"seed {s}");

                var unlured = Request(types, Line(10), s, 3);
                unlured.CountWeights = AllOn(3);
                sawGambleUnlured |= ThreadEncounterPicker.Pick(unlured).Picks.Any(p => p.Def.Kind == Gamble);
            }

            // Discriminating control: the random draw does want gambles (weight 50), so the cap is what holds it to one.
            Assert.IsTrue(sawGambleUnlured);
        }

        [TestMethod]
        public void The_lured_slot_is_exempt_from_the_ceiling()
        {
            var types = new[] { Row(Defense, Defense), Row(Shrine, Shrine), Row(Golem, Golem) };

            foreach (var max in new[] { 8, 20 })
            {
                var plan = ThreadEncounterPicker.Pick(Lured(types, Line(12), Golem, false, max: max, countWeights: AllOn(8)));

                Assert.AreEqual(9, plan.Picks.Count, $"max {max}");
                Assert.AreEqual(ThreadEncounterPicker.MaxPerRunCeiling, plan.Lure.Slot);
                Assert.AreEqual(8, plan.Picks[0].Slot);
                Assert.AreEqual(Golem, plan.Picks[0].Def.Id);
                CollectionAssert.AreEqual(Enumerable.Range(0, 8).ToList(), plan.Picks.Skip(1).Select(p => p.Slot).ToList());
                Assert.AreEqual(8, plan.SlotsActive);
                Assert.AreEqual(8, plan.SlotsRolled);
                Assert.AreEqual(0, plan.Dropped.Count, string.Join("; ", plan.Dropped));
            }

            Assert.AreEqual(8, ThreadEncounterPicker.LureSlotIndex(8));
        }

        // ---- conversion, fallback, loss -------------------------------------------------------------------------

        [TestMethod]
        public void Jump_on_a_dungeon_run_converts_at_the_same_strength()
        {
            Action<ThreadEncounterPlacementDef> outdoorOnly = p => p.RunKinds = new List<string> { "outdoor" };
            var types = new[]
            {
                Row(Peddler, Peddler, weight: 100),
                Row(Jump, Jump, placement: outdoorOnly), Taut(Jump, outdoorOnly),
                Row(Defense, Defense), Taut(Defense),
                Row(Shrine, Shrine), Taut(Shrine),
                Row(Golem, Golem), Taut(Golem),
            };

            var seenPlain = new HashSet<string>();
            var seenTaut = new HashSet<string>();

            for (var s = 0; s < 60; s++)
            {
                foreach (var taut in new[] { false, true })
                {
                    var plan = ThreadEncounterPicker.Pick(Lured(types, Line(8), Jump, taut, seed: s, countWeights: new double[] { 1 }));

                    Assert.AreEqual(LureResult.Converted, plan.Lure.Result, $"seed {s}");
                    Assert.AreEqual(taut, plan.Lure.Row.Taut, $"seed {s}");
                    Assert.AreNotEqual(Jump, plan.Lure.Row.Kind);
                    Assert.AreNotEqual(Peddler, plan.Lure.Row.Kind);
                    Assert.IsTrue(ThreadEncounterLure.IsLureable(plan.Lure.Row.Kind));
                    Assert.AreSame(plan.Lure.Row, plan.Picks[0].Def);
                    (taut ? seenTaut : seenPlain).Add(plan.Lure.Row.Kind);
                }
            }

            // The draw is uniform over the pool: every other lure-able kind shows up.
            CollectionAssert.AreEquivalent(new[] { Shrine, Defense, Golem }, seenPlain.ToList());
            CollectionAssert.AreEquivalent(new[] { Shrine, Defense, Golem }, seenTaut.ToList());

            // Control: outdoors the same Jump Lure is placed as asked.
            var outdoor = ThreadEncounterPicker.Pick(Lured(types, new[] { Candidate(Point(OutdoorCell(0xA9B4, 50, 50), 50, 50, kind: "outdoor"), outdoor: true) },
                Jump, true, countWeights: new double[] { 1 }, outdoor: true));
            Assert.AreEqual(LureResult.Picked, outdoor.Lure.Result);
            Assert.AreEqual("jump_taut", outdoor.Lure.Row.Id);
        }

        [TestMethod]
        public void A_forced_kind_with_no_point_falls_back_keeping_taut()
        {
            var types = new[]
            {
                Row(Defense, Defense), Taut(Defense, p => p.MinClearance = 50),
                Row(Golem, Golem), Taut(Golem),
            };

            var plan = ThreadEncounterPicker.Pick(Lured(types, Line(6), Defense, true, countWeights: new double[] { 1 }));

            Assert.AreEqual(LureResult.FellBack, plan.Lure.Result);
            Assert.AreEqual("golem_taut", plan.Lure.Row.Id);
            Assert.AreSame(plan.Lure.Row, plan.Picks[0].Def);
            StringAssert.Contains(plan.Lure.Why, "defense_taut");
        }

        [TestMethod]
        public void A_taut_fallback_with_no_taut_row_fitting_takes_a_plain_row_and_says_so()
        {
            var types = new[]
            {
                Row(Defense, Defense), Taut(Defense, p => p.MinClearance = 50),
                Row(Golem, Golem), Taut(Golem, p => p.MinClearance = 50),
            };

            var kinds = new HashSet<string>();

            for (var s = 0; s < 40; s++)
            {
                var plan = ThreadEncounterPicker.Pick(Lured(types, Line(6), Defense, true, seed: s, countWeights: new double[] { 1 }));

                Assert.AreEqual(LureResult.FellBack, plan.Lure.Result);
                Assert.IsFalse(plan.Lure.Row.Taut);
                StringAssert.Contains(plan.Lure.Why, "plain");
                kinds.Add(plan.Lure.Row.Kind);
            }

            // The second pool is the plain row of ANY lure-able kind, the requested kind included.
            CollectionAssert.AreEquivalent(new[] { Defense, Golem }, kinds.ToList());
        }

        [TestMethod]
        public void Nothing_fits_and_the_lure_is_lost_with_reasons()
        {
            Action<ThreadEncounterPlacementDef> huge = p => p.MinClearance = 50;
            var types = new[] { Row(Defense, Defense, placement: huge), Taut(Defense, huge), Row(Golem, Golem, placement: huge), Row(Peddler, Peddler) };

            var typed = ThreadEncounterPicker.Pick(Lured(types, Line(6), Defense, true, countWeights: new double[] { 1 }));
            Assert.AreEqual(0, typed.Picks.Count);
            Assert.AreEqual(LureResult.Lost, typed.Lure.Result);
            Assert.IsNull(typed.Lure.Row);
            Assert.AreEqual(2, typed.Lure.Slot);
            StringAssert.Contains(typed.Lure.Why, "defense_taut");
            StringAssert.Contains(typed.Lure.Why, "clearance");
            Assert.IsFalse(typed.Fallbacks.ContainsKey(2));

            // Wayward: the peddler fits, so it is placed; take the peddler away and the Wayward Lure is lost too.
            var wayward = ThreadEncounterPicker.Pick(Lured(types.Take(3), Line(6), null, false, countWeights: new double[] { 1 }));
            Assert.AreEqual(LureResult.Lost, wayward.Lure.Result);
            StringAssert.Contains(wayward.Lure.Why, "clearance");
        }

        // ---- the random stream ----------------------------------------------------------------------------------

        [TestMethod]
        public void A_lure_that_constrains_nothing_leaves_the_random_picks_identical()
        {
            // The forced Golem only fits the far, deep point no random row can use; nothing is capped and nothing is spaced.
            var types = new[]
            {
                Row(Defense, Defense, placement: p => p.MaxDepth = 5),
                Row(Shrine, Shrine, weight: 2, placement: p => p.MaxDepth = 5),
                Row(Golem, Golem, weight: 0, placement: p => p.MinDepth = 10),
            };

            var candidates = Line(8);
            candidates.Add(Candidate(Point(DungeonCell(), 5000f, 0f, depth: 10)));

            var differs = 0;

            for (var s = 0; s < 50; s++)
            {
                var unlured = Request(types, candidates, s, 4);
                unlured.CountWeights = new double[] { 1, 1, 1, 1, 1 };
                var plain = ThreadEncounterPicker.Pick(unlured);
                var lured = ThreadEncounterPicker.Pick(Lured(types, candidates, Golem, false, seed: s, max: 4, countWeights: new double[] { 1, 1, 1, 1, 1 }));

                Assert.AreEqual(LureResult.Picked, lured.Lure.Result);
                Assert.AreEqual(5000f, lured.Picks[0].Point.Point.X);
                Assert.AreEqual(RandomFingerprint(plain.Picks), RandomFingerprint(RandomPicks(lured, 4)), $"seed {s}");
                CollectionAssert.AreEqual(plain.Dropped.ToList(), lured.Dropped.ToList(), $"seed {s}");

                if (RandomFingerprint(plain.Picks) != RandomFingerprint(ThreadEncounterPicker.Pick(Request(types, candidates, s + 1, 4)).Picks))
                    differs++;
            }

            // Control: the fingerprint is seed-sensitive, so equality above is not vacuous.
            Assert.IsTrue(differs > 10);
        }

        [TestMethod]
        public void An_unlured_request_has_no_lure_outcome_and_no_upgrades()
        {
            var plan = ThreadEncounterPicker.Pick(Request(new[] { Row(Defense, Defense) }, Line(4)));

            Assert.IsNull(plan.Lure);
            Assert.AreEqual(0, plan.UpgradedSlots.Count);
            Assert.AreNotEqual(ThreadEncounterPicker.StreamSalt, ThreadEncounterPicker.LureSalt);
            Assert.AreNotEqual(ThreadEncounterPicker.FallbackSalt, ThreadEncounterPicker.LureSalt);
            Assert.AreNotEqual(0x5A17E5EDu, ThreadEncounterPicker.LureSalt);
        }

        // ---- alternates -----------------------------------------------------------------------------------------

        [TestMethod]
        public void A_forced_picks_alternates_keep_its_strength()
        {
            var types = new[]
            {
                Row(Defense, Defense, weight: 5), Taut(Defense),
                Row(Shrine, Shrine, weight: 5), Taut(Shrine),
                Row(Golem, Golem, weight: 5), Taut(Golem),
                Row(Peddler, Peddler, weight: 50),
            };

            foreach (var taut in new[] { true, false })
            {
                for (var s = 0; s < 20; s++)
                {
                    var plan = ThreadEncounterPicker.Pick(Lured(types, Line(10), Defense, taut, seed: s, countWeights: new double[] { 1 }));
                    var alternates = plan.Fallbacks[2];

                    Assert.AreEqual(ThreadEncounterPicker.MaxSameRowFallbacks + ThreadEncounterPicker.MaxOtherKindFallbacks, alternates.Count, $"seed {s}");
                    Assert.IsTrue(alternates.All(a => a.Slot == 2));
                    Assert.IsTrue(alternates.All(a => a.Def.Taut == taut), $"seed {s} taut {taut}");
                    Assert.IsTrue(alternates.All(a => a.Def.Kind != Peddler));

                    var others = alternates.Skip(ThreadEncounterPicker.MaxSameRowFallbacks).ToList();
                    Assert.IsTrue(others.All(a => a.Def.Kind != Defense));
                    Assert.AreEqual(2, others.Select(a => a.Def.Kind).Distinct().Count());
                }
            }
        }

        // ---- wayward --------------------------------------------------------------------------------------------

        [TestMethod]
        public void Wayward_draws_a_normal_weighted_row_and_may_land_a_peddler()
        {
            var types = new[]
            {
                Row(Defense, Defense), Taut(Defense),
                Row(Shrine, Shrine), Taut(Shrine),
                Row(Peddler, Peddler, weight: 3),
            };

            var peddlers = 0;
            var others = 0;

            for (var s = 0; s < 100; s++)
            {
                var plan = ThreadEncounterPicker.Pick(Lured(types, Line(6), null, false, seed: s, countWeights: new double[] { 1 }));

                Assert.AreEqual(LureResult.Picked, plan.Lure.Result);
                Assert.IsTrue(plan.Lure.Row.Weight > 0);
                Assert.IsFalse(plan.Lure.Row.Taut);

                if (plan.Lure.Row.Kind == Peddler)
                    peddlers++;
                else
                    others++;
            }

            Assert.IsTrue(peddlers > 40 && others > 10, $"peddlers {peddlers}, others {others}");
        }

        // ---- the taut whole-kind upgrade ------------------------------------------------------------------------

        [TestMethod]
        public void A_taut_lure_upgrades_every_random_pick_of_its_kind()
        {
            var types = new[] { Row(Defense, Defense), Taut(Defense) };
            var plan = ThreadEncounterPicker.Pick(Lured(types, Line(8), Defense, true, max: 3, countWeights: AllOn(3)));

            Assert.AreEqual(4, plan.Picks.Count);
            Assert.IsTrue(plan.Picks.All(p => p.Def.Id == "defense_taut"));
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, plan.UpgradedSlots.ToList());
        }

        [TestMethod]
        public void A_taut_upgrade_keeps_the_random_stream()
        {
            var types = new[]
            {
                Row(Defense, Defense), Taut(Defense),
                Row(Shrine, Shrine), Taut(Shrine),
                Row(Golem, Golem),
            };

            var upgradedAny = false;

            for (var s = 0; s < 40; s++)
            {
                var plain = ThreadEncounterPicker.Pick(Lured(types, Line(10), Defense, false, seed: s, max: 4, countWeights: AllOn(4)));
                var taut = ThreadEncounterPicker.Pick(Lured(types, Line(10), Defense, true, seed: s, max: 4, countWeights: AllOn(4)));

                Assert.AreEqual(RandomFingerprint(RandomPicks(plain, 4), false), RandomFingerprint(RandomPicks(taut, 4), false), $"seed {s}");
                Assert.AreEqual(plain.Picks[0].Point.Point.X, taut.Picks[0].Point.Point.X);

                foreach (var (p, t) in RandomPicks(plain, 4).Zip(RandomPicks(taut, 4)))
                {
                    Assert.AreEqual(p.Def.Id == Defense ? "defense_taut" : p.Def.Id, t.Def.Id, $"seed {s} slot {p.Slot}");
                    Assert.AreEqual(p.Def.Id == Defense, taut.UpgradedSlots.Contains(p.Slot));
                }

                Assert.AreEqual(0, plain.UpgradedSlots.Count);
                upgradedAny |= taut.UpgradedSlots.Count > 0;
            }

            Assert.IsTrue(upgradedAny);
        }

        [TestMethod]
        public void A_plain_lure_upgrades_nothing()
        {
            var types = new[] { Row(Defense, Defense), Taut(Defense) };
            var plan = ThreadEncounterPicker.Pick(Lured(types, Line(8), Defense, false, max: 3, countWeights: AllOn(3)));

            Assert.AreEqual(4, plan.Picks.Count);
            Assert.IsTrue(plan.Picks.All(p => p.Def.Id == Defense));
            Assert.AreEqual(0, plan.UpgradedSlots.Count);
        }

        [TestMethod]
        public void A_taut_fallback_to_a_plain_row_upgrades_nothing()
        {
            var types = new[] { Row(Defense, Defense), Taut(Defense, p => p.MinClearance = 50) };
            var plan = ThreadEncounterPicker.Pick(Lured(types, Line(8), Defense, true, max: 3, countWeights: AllOn(3)));

            Assert.AreEqual(LureResult.FellBack, plan.Lure.Result);
            Assert.AreEqual(Defense, plan.Lure.Row.Id);
            Assert.IsTrue(plan.Picks.All(p => p.Def.Id == Defense));
            Assert.AreEqual(0, plan.UpgradedSlots.Count);
        }

        [TestMethod]
        public void A_taut_fallback_onto_another_taut_row_upgrades_that_kind()
        {
            var types = new[] { Row(Defense, Defense), Taut(Defense, p => p.MinClearance = 50), Row(Golem, Golem), Taut(Golem) };
            var sawUpgrade = false;

            for (var s = 0; s < 40; s++)
            {
                var plan = ThreadEncounterPicker.Pick(Lured(types, Line(10), Defense, true, seed: s, max: 3, countWeights: AllOn(3)));

                Assert.AreEqual(LureResult.FellBack, plan.Lure.Result, $"seed {s}");
                Assert.AreEqual("golem_taut", plan.Lure.Row.Id, $"seed {s}");

                var random = RandomPicks(plan, 3).ToList();
                Assert.IsFalse(random.Any(p => p.Def.Id == Golem), $"seed {s}");
                Assert.IsTrue(random.Where(p => p.Def.Kind == Defense).All(p => p.Def.Id == Defense), $"seed {s}");
                CollectionAssert.AreEqual(random.Where(p => p.Def.Id == "golem_taut").Select(p => p.Slot).ToList(), plan.UpgradedSlots.ToList(), $"seed {s}");
                sawUpgrade |= plan.UpgradedSlots.Count > 0;
            }

            Assert.IsTrue(sawUpgrade);
        }

        [TestMethod]
        public void A_taut_lured_runs_random_alternates_never_use_the_plain_row_of_its_kind()
        {
            var types = new[] { Row(Defense, Defense), Taut(Defense), Row(Shrine, Shrine), Row(Golem, Golem) };
            var tautAlternates = 0;

            for (var s = 0; s < 40; s++)
            {
                var plan = ThreadEncounterPicker.Pick(Lured(types, Line(12), Defense, true, seed: s, max: 3, countWeights: AllOn(3)));

                foreach (var (slot, alternates) in plan.Fallbacks)
                {
                    Assert.IsFalse(alternates.Any(a => a.Def.Kind == Defense && !a.Def.Taut), $"seed {s} slot {slot}");
                    tautAlternates += alternates.Count(a => a.Def.Id == "defense_taut" && slot != 3);
                }

                // Control: the same run lured plain does fall back to plain defense rows.
                if (s == 0)
                {
                    var plain = Enumerable.Range(0, 40).Select(x => ThreadEncounterPicker.Pick(Lured(types, Line(12), Defense, false, seed: x, max: 3, countWeights: AllOn(3))));
                    Assert.IsTrue(plain.Any(p => p.Fallbacks.Where(kv => kv.Key != 3).Any(kv => kv.Value.Any(a => a.Def.Id == Defense))));
                }
            }

            // The swap happened (random slots' other-kind alternates did land on defense_taut).
            Assert.IsTrue(tautAlternates > 0);
        }

        [TestMethod]
        public void A_forced_picks_alternates_respect_a_capped_kind_a_random_slot_took()
        {
            var types = new[] { Row(Defense, Defense), Row(Gamble, Gamble, weight: 50, maxPerRun: 1), Row(Shrine, Shrine), Row(Golem, Golem) };
            var lureSlot = ThreadEncounterPicker.LureSlotIndex(2);
            var gambleSeeds = 0;
            var gambleAlternateWithoutRandomGamble = 0;

            for (var s = 0; s < 80; s++)
            {
                var plan = ThreadEncounterPicker.Pick(Lured(types, Line(12), Defense, false, seed: s, max: 2, countWeights: new double[] { 0, 1, 1 }));
                var randomGamble = RandomPicks(plan, 2).Any(p => p.Def.Kind == Gamble);
                var forcedAlternates = plan.Fallbacks.TryGetValue(lureSlot, out var a) ? a : new List<ThreadEncounterPick>();

                if (randomGamble)
                {
                    gambleSeeds++;
                    Assert.IsFalse(forcedAlternates.Any(p => p.Def.Kind == Gamble), $"seed {s}");
                }

                // Control: the same seed with no random slot at all lets the forced pick fall back to the gamble.
                var alone = ThreadEncounterPicker.Pick(Lured(types, Line(12), Defense, false, seed: s, max: 2, countWeights: new double[] { 1 }));
                if (alone.Fallbacks.TryGetValue(lureSlot, out var b) && b.Any(p => p.Def.Kind == Gamble))
                    gambleAlternateWithoutRandomGamble++;
            }

            // Controls: random slots do take the gamble, and without one the forced pick may fall back to it.
            Assert.IsTrue(gambleSeeds > 10, $"gamble seeds {gambleSeeds}");
            Assert.IsTrue(gambleAlternateWithoutRandomGamble > 0);
        }

        [TestMethod]
        public void A_typed_lure_of_a_kind_that_is_not_lureable_is_lost()
        {
            var plan = ThreadEncounterPicker.Pick(Lured(new[] { Row(Peddler, Peddler), Row(Defense, Defense) }, Line(4), Peddler, false, countWeights: new double[] { 1 }));

            Assert.AreEqual(LureResult.Lost, plan.Lure.Result);
            Assert.AreEqual(0, plan.Picks.Count);
            StringAssert.Contains(plan.Lure.Why, "'peddler' is not a lure-able kind");
        }

        [TestMethod]
        public void A_converted_taut_jump_upgrades_the_converted_kind()
        {
            Action<ThreadEncounterPlacementDef> outdoorOnly = p => p.RunKinds = new List<string> { "outdoor" };
            var types = new[] { Row(Jump, Jump, placement: outdoorOnly), Taut(Jump, outdoorOnly), Row(Defense, Defense), Taut(Defense) };

            var plan = ThreadEncounterPicker.Pick(Lured(types, Line(8), Jump, true, max: 3, countWeights: AllOn(3)));

            Assert.AreEqual(LureResult.Converted, plan.Lure.Result);
            Assert.AreEqual("defense_taut", plan.Lure.Row.Id);
            Assert.AreEqual(4, plan.Picks.Count);
            Assert.IsTrue(plan.Picks.All(p => p.Def.Id == "defense_taut"));
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, plan.UpgradedSlots.ToList());
        }

        [TestMethod]
        public void An_upgrade_with_no_fitting_point_keeps_plain_and_says_so()
        {
            // The Taut row needs depth 5; only one point has it, and the forced pick takes it.
            var types = new[] { Row(Defense, Defense), Taut(Defense, p => p.MinDepth = 5) };
            var candidates = Line(6);
            candidates.Add(Candidate(Point(DungeonCell(), 900f, 0f, depth: 5)));

            var plan = ThreadEncounterPicker.Pick(Lured(types, candidates, Defense, true, max: 2, countWeights: AllOn(2)));

            Assert.AreEqual("defense_taut", plan.Picks[0].Def.Id);
            Assert.AreEqual(900f, plan.Picks[0].Point.Point.X);

            var random = RandomPicks(plan, 2).ToList();
            Assert.AreEqual(2, random.Count);
            Assert.IsTrue(random.All(p => p.Def.Id == Defense));
            Assert.AreEqual(0, plan.UpgradedSlots.Count);
            Assert.AreEqual(2, plan.Dropped.Count(d => d.Contains("upgrade skipped: ")), string.Join("; ", plan.Dropped));
        }

        [TestMethod]
        public void An_upgrade_whose_own_point_does_not_fit_moves_to_another_taut_point()
        {
            // The Taut row needs depth 5. Random defense picks land on depth-3 points, so each upgraded one moves to a
            // depth-5 point the forced pick did not take.
            var types = new[] { Row(Defense, Defense, placement: p => p.MaxDepth = 3), Taut(Defense, p => p.MinDepth = 5) };
            var candidates = Line(6);
            candidates.AddRange(Enumerable.Range(0, 4).Select(i => Candidate(Point(DungeonCell(), 900f + i * 30f, 0f, depth: 5))));

            var plan = ThreadEncounterPicker.Pick(Lured(types, candidates, Defense, true, max: 2, countWeights: AllOn(2)));
            var again = ThreadEncounterPicker.Pick(Lured(types, candidates, Defense, true, max: 2, countWeights: AllOn(2)));

            Assert.AreEqual(3, plan.Picks.Count);
            Assert.IsTrue(plan.Picks.All(p => p.Def.Id == "defense_taut"));
            Assert.IsTrue(plan.Picks.All(p => p.Point.Point.Depth == 5));
            Assert.AreEqual(3, plan.Picks.Select(p => p.Point).Distinct().Count());
            CollectionAssert.AreEqual(new[] { 0, 1 }, plan.UpgradedSlots.ToList());
            Assert.AreEqual(RandomFingerprint(plan.Picks), RandomFingerprint(again.Picks));
        }
    }
}
