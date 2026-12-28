using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The Event Crate rare drops (owner ruling 2026-12-06, sized for 0.5% / 0.2% / 0.1%; since the Diamond Scarab's removal on
    /// 2026-12-17 and the Mule's Gem of Knowledge's addition on 2026-12-24 the same weights give about 0.56% / 0.23% / 0.11%): each REWARD ROLL of the standard profile can pay
    /// a random Perennial dye (the Skeleton Vault's set: 9 retail plus 1008650-1008665), a Drift Lock (1008901) or a random tier-4 rare armor or jewelry piece
    /// (1008400-1008427, the rare-reissue armor, clothing and jewelry, the Skeleton Vault's set). A full-presence crate
    /// (m = 2) makes two rolls, so it has about twice each chance. The pool's weights are relative (they do not sum to 100),
    /// so the rare-drop weights are solved against the pool total and the existing entries are left unchanged.
    /// </summary>
    [TestClass]
    public class EventCrateRareDropsTests
    {
        public static readonly uint[] PerennialDyes = ACE.Server.Entity.SkeletonVaultPayout.DyeWcids.ToArray();
        public const uint DriftLock = 1008901;
        public static readonly uint[] TierFourRareArmor = Enumerable.Range(1008400, 28).Select(i => (uint)i).ToArray();

        private static readonly HashSet<uint> AllRareDropWcids = new HashSet<uint>(PerennialDyes.Concat(TierFourRareArmor).Append(DriftLock));

        /// <summary>True for one of the three rare-drop entries (by the wcids it names).</summary>
        public static bool IsRareDrop(RewardPoolEntryDef e)
            => e != null && (e.Wcids != null && e.Wcids.Count > 0 ? e.Wcids.All(AllRareDropWcids.Contains) : AllRareDropWcids.Contains(e.Wcid));

        /// <summary>The same test over a raw rewards.json pool entry.</summary>
        public static bool IsRareDrop(JsonElement e)
        {
            if (e.TryGetProperty("wcids", out var list))
                return list.GetArrayLength() > 0 && list.EnumerateArray().All(w => AllRareDropWcids.Contains(w.GetUInt32()));

            return e.TryGetProperty("wcid", out var wcid) && AllRareDropWcids.Contains(wcid.GetUInt32());
        }

        private static string RepoDir(params string[] parts)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());

                if (Directory.Exists(candidate))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Fail($"Could not find {string.Join("/", parts)} by walking up from {AppContext.BaseDirectory}");
            return null;
        }

        private static WorldEventAxisStore ShippedStore()
        {
            var dir = RepoDir("Content", "events", "axes");

            string Read(string name) => File.ReadAllText(Path.Combine(dir, name));

            return WorldEventAxisStore.Parse(Read("sources.json"), Read("families.json"), Read("goals.json"), Read("rewards.json"), Read("anchors.json"), Read("bosses.json"));
        }

        private static IReadOnlyList<RewardPoolEntryDef> StandardPool()
        {
            var store = ShippedStore();

            CollectionAssert.AreEqual(Array.Empty<string>(), store.Diagnostics.ToArray(), "the shipped rewards validate clean");

            return store.Rewards[WorldEventRewardCrate.DefaultProfile].Pool;
        }

        [TestMethod]
        public void Each_rare_drop_is_one_chance_entry_at_the_shipped_weight()
        {
            var pool = StandardPool();

            void Check(uint[] wcids, double weight, string what)
            {
                var entries = pool.Where(e => IsRareDrop(e) && (e.Wcids != null && e.Wcids.Count > 0 ? e.Wcids.ToArray() : new[] { e.Wcid }).SequenceEqual(wcids)).ToList();

                Assert.AreEqual(1, entries.Count, $"{what}: exactly one entry with exactly these wcids, in order");
                Assert.AreEqual(1, entries[0].Qty, what);
                Assert.AreEqual(RewardPoolEntryDef.ScaleChance, entries[0].Scale, what);
                Assert.IsNull(entries[0].ItemMaxLevel, what);
                Assert.IsNull(entries[0].KnotItem, what);
                Assert.AreEqual(weight, entries[0].Weight, 1e-9, $"{what}: shipped weight");
            }

            // The weights were sized for a pool total of 96.6916 (0.5% / 0.2% / 0.1% per roll). Removing the Diamond Scarab
            // (weight 15) left the total at 81.6916 and, weights being relative, lifted the per-roll odds to about 0.59% / 0.24% / 0.12%.
            // The Mule's Gem of Knowledge (weight 4) then took the total to 85.6916: about 0.56% / 0.23% / 0.11%.
            Check(PerennialDyes, 0.4835, "Perennial dye");
            Check(new[] { DriftLock }, 0.1934, "Drift Lock");
            Check(TierFourRareArmor, 0.0967, "tier-4 rare armor");

            Assert.AreEqual(3, pool.Count(IsRareDrop), "no other entry pays a rare drop");
        }

        /// <summary>
        /// What the crate-open path actually receives: the shipped pool through WorldEventRewardRoller at full presence
        /// (m = 2, two full rolls). Seeded, so deterministic; the bands are wide enough that the seed is not load-bearing.
        /// </summary>
        [TestMethod]
        public void A_full_presence_crate_pays_each_rare_drop_at_about_twice_the_per_roll_odds()
        {
            var pool = StandardPool();
            var rng = new Random(20261206);
            const int crates = 200_000;

            int dyeCrates = 0, lockCrates = 0, armorCrates = 0;
            var dyesSeen = new HashSet<uint>();
            var armorSeen = new HashSet<uint>();

            for (var i = 0; i < crates; i++)
            {
                var rolled = WorldEventRewardRoller.Roll(pool, 2.0, rng);

                if (rolled.Any(r => PerennialDyes.Contains(r.Wcid))) dyeCrates++;
                if (rolled.Any(r => r.Wcid == DriftLock)) lockCrates++;
                if (rolled.Any(r => TierFourRareArmor.Contains(r.Wcid))) armorCrates++;

                foreach (var r in rolled)
                {
                    if (PerennialDyes.Contains(r.Wcid)) dyesSeen.Add(r.Wcid);
                    if (TierFourRareArmor.Contains(r.Wcid)) armorSeen.Add(r.Wcid);
                }
            }

            // P(at least one in two rolls) = 1 - (1 - p)^2
            void Band(int hits, double p, string what)
            {
                var expected = crates * (1 - (1 - p) * (1 - p));
                Assert.IsTrue(Math.Abs(hits - expected) < expected * 0.2, $"{what}: {hits} crates of {crates}, expected about {expected:0}");
            }

            var total = pool.Sum(e => e.Weight);
            Band(dyeCrates, 0.4835 / total, "Perennial dye");
            Band(lockCrates, 0.1934 / total, "Drift Lock");
            Band(armorCrates, 0.0967 / total, "tier-4 rare armor");

            CollectionAssert.AreEquivalent(PerennialDyes, dyesSeen.ToArray(), "every dye colour can drop");
            CollectionAssert.IsSubsetOf(armorSeen.ToArray(), TierFourRareArmor, "only rare-reissue pieces drop");
        }

        /// <summary>
        /// A partial-presence crate: the fractional roll pays a chance entry with probability f, and its redraw never lands on
        /// one, so the expected count is p * m (p = weight over the pool total). Seeded, wide bands.
        /// </summary>
        [DataTestMethod]
        [DataRow(1.5)]
        [DataRow(0.5)]
        public void A_partial_presence_crate_pays_each_rare_drop_at_the_per_roll_odds_times_m(double m)
        {
            var pool = StandardPool();
            var rng = new Random(20261207);
            const int crates = 400_000;

            int dyes = 0, locks = 0, armor = 0;

            for (var i = 0; i < crates; i++)
            {
                foreach (var r in WorldEventRewardRoller.Roll(pool, m, rng))
                {
                    if (PerennialDyes.Contains(r.Wcid)) dyes += r.Qty;
                    if (r.Wcid == DriftLock) locks += r.Qty;
                    if (TierFourRareArmor.Contains(r.Wcid)) armor += r.Qty;
                }
            }

            void Band(int hits, double p, string what)
            {
                var expected = crates * p * m;
                Assert.IsTrue(Math.Abs(hits - expected) < expected * 0.2, $"{what} at m={m}: {hits} of {crates} crates, expected about {expected:0}");
            }

            var total = pool.Sum(e => e.Weight);
            Band(dyes, 0.4835 / total, "Perennial dye");
            Band(locks, 0.1934 / total, "Drift Lock");
            Band(armor, 0.0967 / total, "tier-4 rare armor");
        }

        [TestMethod]
        public void Every_rare_drop_wcid_ships_a_weenie()
        {
            var weenies = Directory.GetFiles(RepoDir("Content", "sql", "weenies"), "*.sql")
                .Select(Path.GetFileName)
                .Select(n => n.Split(' ')[0])
                .ToHashSet();

            foreach (var wcid in AllRareDropWcids.Except(ACE.Server.Entity.PerennialDyes.RetailPerennialWcids))
                Assert.IsTrue(weenies.Contains(wcid.ToString()), $"wcid {wcid} has no Content/sql/weenies file");
        }
    }
}
