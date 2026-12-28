using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Avatars.Gauntlet;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;

namespace ACE.Server.Tests.Avatars.Gauntlet
{
    /// <summary>
    /// The gauntlet_t0 to gauntlet_t6 rows in rewards.json (Task 12): they parse clean, carry the Gauntlet's cache and crate, and
    /// stay out of World Events. The composer only ever picks its default reward id, so a profile added for the Gauntlet must
    /// never be what an event pays.
    /// </summary>
    [TestClass]
    public class GauntletRewardProfilesTests
    {
        private static string FindAxesDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "Content", "events", "axes");

                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "bosses.json")))
                    return candidate;

                dir = dir.Parent;
            }

            return null;
        }

        private static WorldEventAxisStore ShippedStore()
        {
            var dir = FindAxesDir();

            if (dir == null)
                Assert.Inconclusive("Could not locate Content/events/axes by walking up from the test assembly -- skipping.");

            string Read(string name) => File.ReadAllText(Path.Combine(dir, name));

            return WorldEventAxisStore.Parse(Read("sources.json"), Read("families.json"), Read("goals.json"), Read("rewards.json"), Read("anchors.json"), Read("bosses.json"));
        }

        [TestMethod]
        public void GauntletProfiles_ShippedForEveryTier_WithTheGauntletCacheAndCrate()
        {
            var store = ShippedStore();

            CollectionAssert.AreEqual(Array.Empty<string>(), store.Diagnostics.ToArray(), "the shipped rewards validate clean");

            for (var tier = 0; tier <= GauntletTuning.CrateMaxTierCeiling; tier++)
            {
                var id = GauntletCrateTier.ProfilePrefix + tier;

                Assert.IsTrue(store.Rewards.TryGetValue(id, out var reward), $"{id} is shipped");
                Assert.AreEqual(GauntletRewards.CrateWcid, reward.SuccessCrateWcid, id);
                Assert.AreEqual(GauntletRewards.CacheWcid, reward.CacheWcid, id);
                Assert.IsTrue(reward.Pool != null && reward.Pool.Count > 0, $"{id} has a pool, or its crate would refuse to open");
                Assert.AreEqual(store.Rewards["standard"].ClaimWindowSeconds, reward.ClaimWindowSeconds, $"{id} copies the standard claim window");
                Assert.IsTrue(reward.GateByCharacter && reward.GateByAccount && reward.GateByIp, $"{id} copies the standard gates");
                Assert.AreEqual(0, reward.CacheWcids.Count, $"{id} uses its one cache look");
            }
        }

        [TestMethod]
        public void GauntletProfiles_DrawsPerTier_AreExactly_1_2_3_4_4_5_6()
        {
            var store = ShippedStore();
            var expected = new int?[] { 1, 2, 3, 4, 4, 5, 6 };

            for (var tier = 0; tier < expected.Length; tier++)
                Assert.AreEqual(expected[tier], store.Rewards[GauntletCrateTier.ProfilePrefix + tier].Draws, $"tier {tier}");
        }

        [TestMethod]
        public void GauntletProfiles_PoolWeightsSumToTheApprovedTotals_PerDraw()
        {
            var store = ShippedStore();

            // Weights are relative. The Diamond Scarab entry (10 in t0-t1, 6 in t2-t3, 4 in t4-t6) left every pool.
            var totals = new[] { 90.0, 90.0, 94.0, 94.0, 96.0, 96.0, 96.0 };

            for (var tier = 0; tier <= 6; tier++)
            {
                var id = GauntletCrateTier.ProfilePrefix + tier;

                Assert.AreEqual(totals[tier], store.Rewards[id].Pool.Sum(e => e.Weight), 1e-9, id);
            }
        }

        [TestMethod]
        public void GauntletProfiles_LevelFiveAetheria_OnlyInTiers4To6()
        {
            var store = ShippedStore();

            for (var tier = 0; tier <= 6; tier++)
            {
                var id = GauntletCrateTier.ProfilePrefix + tier;
                var hasL5 = store.Rewards[id].Pool.Any(e => e.ItemMaxLevel == 5);

                Assert.AreEqual(tier >= 4, hasL5, id);
            }
        }

        [TestMethod]
        public void GauntletProfiles_PatternsAndFibers_OnlyInTiers2To6_NeverInStandard()
        {
            var store = ShippedStore();

            for (var tier = 0; tier <= 6; tier++)
            {
                var pool = store.Rewards[GauntletCrateTier.ProfilePrefix + tier].Pool;
                var hasPattern = pool.Any(e => e.KnotItem == "pattern");
                var hasFiber = pool.Any(e => e.KnotItem == "fiber");

                Assert.AreEqual(tier >= 2, hasPattern, $"tier {tier} pattern");
                Assert.AreEqual(tier >= 2, hasFiber, $"tier {tier} fiber");
            }

            Assert.IsTrue(store.Rewards["standard"].Pool.All(e => e.KnotItem == null));
        }

        /// <summary>
        /// Golden values computed by origin/master's ORIGINAL WorldEventRewardRoller.Roll (run from a throwaway harness built from
        /// `git show origin/master:...WorldEventRewardRoller.cs`) against the live standard pool, never derived from this branch's roller.
        /// A moved or extra rng draw anywhere on the standard path changes them. Four rows (m 1.5 and 2.0, seeds 42 and 2026) were
        /// re-taken from the roller (unchanged by that commit) after the Diamond Scarab left the standard pool; the other twelve are the original values.
        /// </summary>
        [TestMethod]
        public void StandardProfile_RollsMatchOriginMasterGoldenValues()
        {
            var golden = new (double M, int Seed, string Rows)[]
            {
                (1.0, 1, "1008001:1"), (1.0, 7, "6331:1"), (1.0, 42, "43901:25"), (1.0, 2026, "1001912:1"),
                (1.5, 1, "1008001:1,1001756:5"), (1.5, 7, "6331:1,20630:12"), (1.5, 42, "43901:25,1001756:5"), (1.5, 2026, "1001912:1,1008002:5"),
                (0.37, 1, "1008002:4"), (0.37, 7, "43901:10"), (0.37, 42, "43901:10"), (0.37, 2026, "1001752:4"),
                (2.0, 1, "1008001:1,1001911:1"), (2.0, 7, "6331:1,20630:25"), (2.0, 42, "43901:25,1001911:1"), (2.0, 2026, "1001912:1,1008001:1"),
            };

            // The goldens were taken against the standard pool as it stood before the 2026-12-06 rare drops (Perennial dyes,
            // Drift Lock, tier-4 rare armor) were appended; those entries are left out here so the pin stays on the roller's draws.
            // The Mule's Gem of Knowledge (1009355, added 2026-12-24) is left out for the same reason.
            var shipped = ShippedStore().Rewards["standard"].Pool;
            Assert.AreEqual(1, shipped.Count(e => e.Wcid == 1009355), "exactly the one later entry left out");
            var pool = shipped.Where(e => !EventCrateRareDropsTests.IsRareDrop(e) && e.Wcid != 1009355).ToList();

            Assert.AreEqual(23, pool.Count, "the pre-rare-drop standard pool, less the Diamond Scarab");

            foreach (var (m, seed, rows) in golden)
            {
                var rolled = WorldEventRewardRoller.Roll(pool, m, new Random(seed));

                Assert.AreEqual(rows, string.Join(",", rolled.Select(r => $"{r.Wcid}:{r.Qty}")), $"m={m} seed={seed}");
            }
        }

        [TestMethod]
        public void StandardProfile_UsesNoGauntletOnlyFields()
        {
            var standard = ShippedStore().Rewards["standard"];

            Assert.IsNull(standard.Draws);
            Assert.IsTrue(standard.Pool.Count > 0);
            Assert.IsTrue(standard.Pool.All(e => e.ItemMaxLevel == null && e.KnotItem == null));
            Assert.IsTrue(standard.Pool.All(e => e.Wcid != 0 || (e.Wcids != null && e.Wcids.Count > 0)), "every entry names an item");
            Assert.IsTrue(standard.Pool.Where(e => e.Wcids != null && e.Wcids.Count > 0).All(EventCrateRareDropsTests.IsRareDrop), "only the rare drops use a wcids list");
        }

        [TestMethod]
        public void GauntletProfiles_NotPickedByComposerDefault()
        {
            var store = ShippedStore();

            Assert.AreEqual("standard", WorldEventComposer.DefaultRewardId);

            var catalog = new WorldEventCatalog(new Dictionary<string, IReadOnlyList<FamilyMember>>
            {
                ["tusker"] = new List<FamilyMember> { new FamilyMember { Wcid = 9002, Name = "Tusker", Level = 100, Role = 0 } },
            }, new List<string>());

            WorldEventRequest Request() => new WorldEventRequest
            {
                SourceId = "ambush",
                FamilyId = "tusker",
                GoalId = "kill_count",
                AnchorPosition = new ACE.Entity.Position(0x016C019E, 10f, 10f, 0f, 0f, 0f, 0f, 1f, 0),
                AnchorLabel = "the test anchor",
                Invoker = "test",
            };

            // An ordinary request names no reward: it must resolve to standard, never to a Gauntlet profile.
            Assert.IsTrue(WorldEventComposer.TryCompose(store, catalog, Request(), out var composition, out var error), error);
            Assert.AreEqual("standard", composition.Reward.Id);

            // Many random compositions, none of which may land on a Gauntlet profile.
            for (var seed = 0; seed < 200; seed++)
            {
                var random = Request();
                random.Random = true;

                if (WorldEventComposer.TryCompose(store, catalog, random, out var composed, out _, new Random(seed)))
                    Assert.IsFalse(composed.Reward.Id.StartsWith(GauntletCrateTier.ProfilePrefix, StringComparison.Ordinal), $"seed {seed} composed {composed.Reward.Id}");
            }

            // And with the standard row gone the composer REFUSES a request that names no reward, rather than falling to a Gauntlet row.
            var dir = FindAxesDir();
            string Read(string name) => File.ReadAllText(Path.Combine(dir, name));
            var rewards = System.Text.Json.Nodes.JsonNode.Parse(Read("rewards.json"));
            var rows = rewards["rewards"].AsArray();

            for (var i = rows.Count - 1; i >= 0; i--)
                if ((string)rows[i]["id"] == "standard")
                    rows.RemoveAt(i);

            var noStandard = WorldEventAxisStore.Parse(Read("sources.json"), Read("families.json"), Read("goals.json"), rewards.ToJsonString(), Read("anchors.json"), Read("bosses.json"));
            Assert.AreEqual(11, noStandard.Rewards.Count);

            Assert.IsFalse(WorldEventComposer.TryCompose(noStandard, catalog, Request(), out _, out var refusal));
            StringAssert.Contains(refusal, "reward");
        }
    }
}
