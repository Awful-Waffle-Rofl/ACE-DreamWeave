using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.WorldObjects;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The shipped content of the Quest Stamp Reward Crates: the three stamp_crate_* profiles in rewards.json, the crate and pack weenies,
    /// and the milestones.json rungs that grant them. Everything is read from the shipped files, so a drifted table or ladder fails here.
    /// </summary>
    [TestClass]
    public class QuestStampRewardContentTests
    {
        private static readonly uint[] Bags = { 1001755, 1001756, 1001752, 1008002 };
        private static readonly uint[] Hammers = { 1001910, 1001911, 1001912, 1008001 };
        private static readonly string[] ProfileIds = { "stamp_crate_low", "stamp_crate_medium", "stamp_crate_high" };
        private static readonly uint[] CrateWcids = { 1000316, 1000317, 1000318 };
        private const uint PackWcid = 1000319;

        private static string FindRepoDir(string relative)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, relative.Replace('/', Path.DirectorySeparatorChar));

                if (Directory.Exists(candidate) || File.Exists(candidate))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Fail($"Could not find {relative} by walking up from {AppContext.BaseDirectory}.");
            return null;
        }

        private static string RewardsPath => FindRepoDir("Content/events/axes/rewards.json");

        private static WorldEventAxisStore Store()
        {
            var dir = Path.GetDirectoryName(RewardsPath);
            string Read(string name) => File.ReadAllText(Path.Combine(dir, name));
            return WorldEventAxisStore.Parse(Read("sources.json"), Read("families.json"), Read("goals.json"), Read("rewards.json"), Read("anchors.json"), Read("bosses.json"));
        }

        private static JsonElement RawProfile(string id)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(RewardsPath));
            return doc.RootElement.GetProperty("rewards").EnumerateArray().Single(r => r.GetProperty("id").GetString() == id).Clone();
        }

        private static int RawCount(string id, string array) =>
            RawProfile(id).TryGetProperty(array, out var a) ? a.GetArrayLength() : 0;

        private static IReadOnlyList<MilestoneRow> Ladder()
        {
            var rows = QuestStampMilestones.Parse(File.ReadAllText(FindRepoDir("Content/quest-stamps/milestones.json")), out var errors);
            Assert.IsNotNull(rows, string.Join("; ", errors));
            return rows;
        }

        private static string WeenieSql(uint wcid)
        {
            var files = Directory.GetFiles(FindRepoDir("Content/sql/weenies"), wcid + " *.sql");
            Assert.AreEqual(1, files.Length, $"exactly one weenie file for wcid {wcid}");
            return File.ReadAllText(files[0]);
        }

        private static IEnumerable<uint> AllWcids(RewardPoolEntryDef e) => e.Wcid != 0 ? new[] { e.Wcid } : e.Wcids;

        private static IEnumerable<RewardPoolEntryDef> AllEntries(RewardDef r) => r.Pool.Concat(r.Bundle);

        private static bool Same(RewardPoolEntryDef e, uint[] group, int qty) =>
            e.Wcid == 0 && e.Wcids.OrderBy(x => x).SequenceEqual(group.OrderBy(x => x)) && e.Qty == qty;

        private static bool Same(RewardPoolEntryDef e, uint wcid, int qty) => e.Wcid == wcid && e.Wcids.Count == 0 && e.Qty == qty;

        // ---- profiles --------------------------------------------------------------------------------

        [TestMethod]
        public void StampProfiles_AreLoaded_WithoutDiagnostics()
        {
            var store = Store();

            foreach (var id in ProfileIds)
                Assert.IsTrue(store.Rewards.ContainsKey(id), id + " is loaded");

            Assert.IsFalse(store.Diagnostics.Any(d => d.Contains("stamp_crate")), string.Join("\n", store.Diagnostics.Where(d => d.Contains("stamp_crate"))));
        }

        [TestMethod]
        public void StampProfiles_PoolWeightsSumToTheApprovedTotals()
        {
            var store = Store();

            // Weights are relative. The Diamond Scarab entry left low (12) and medium (6); high never carried one.
            var totals = new Dictionary<string, double> { { "stamp_crate_low", 88.0 }, { "stamp_crate_medium", 94.0 }, { "stamp_crate_high", 100.0 } };

            foreach (var id in ProfileIds)
                Assert.AreEqual(totals[id], store.Rewards[id].Pool.Sum(e => e.Weight), 1e-9, id);
        }

        [TestMethod]
        public void StampProfiles_ParsedCountsEqualRawJsonCounts()
        {
            // the loader drops a bad pool entry silently, so a typo would shrink a pool and still load
            var store = Store();

            foreach (var id in ProfileIds)
            {
                Assert.AreEqual(RawCount(id, "pool"), store.Rewards[id].Pool.Count, id + " pool");
                Assert.AreEqual(RawCount(id, "bundle"), store.Rewards[id].Bundle.Count, id + " bundle");
            }
        }

        [TestMethod]
        public void StampProfiles_DrawsAre2_3_4()
        {
            var store = Store();
            Assert.AreEqual(2, store.Rewards["stamp_crate_low"].Draws);
            Assert.AreEqual(3, store.Rewards["stamp_crate_medium"].Draws);
            Assert.AreEqual(4, store.Rewards["stamp_crate_high"].Draws);
        }

        [TestMethod]
        public void StampProfiles_DisplayNamesAreTheCrateNames()
        {
            var store = Store();
            Assert.AreEqual("Low Quest Reward Crate", store.Rewards["stamp_crate_low"].DisplayName);
            Assert.AreEqual("Medium Quest Reward Crate", store.Rewards["stamp_crate_medium"].DisplayName);
            Assert.AreEqual("High Quest Reward Crate", store.Rewards["stamp_crate_high"].DisplayName);
        }

        [TestMethod]
        public void StampProfiles_BundlesAreExactlyTheApprovedTables()
        {
            var store = Store();
            var low = store.Rewards["stamp_crate_low"].Bundle;
            var med = store.Rewards["stamp_crate_medium"].Bundle;
            var high = store.Rewards["stamp_crate_high"].Bundle;

            // Low: three separate qty-1 bag entries (each rolls its own type), 5 trade notes, 10 promissory notes
            Assert.AreEqual(5, low.Count);
            Assert.AreEqual(3, low.Count(e => Same(e, Bags, 1)), "three separate bag entries");
            Assert.AreEqual(1, low.Count(e => Same(e, 20630u, 5)));
            Assert.AreEqual(1, low.Count(e => Same(e, 43901u, 10)));

            // Medium: one Hammer, 15 and 25
            Assert.AreEqual(3, med.Count);
            Assert.AreEqual(1, med.Count(e => Same(e, Hammers, 1)));
            Assert.AreEqual(1, med.Count(e => Same(e, 20630u, 15)));
            Assert.AreEqual(1, med.Count(e => Same(e, 43901u, 25)));

            // High: two separate Hammer entries, five separate bag entries, 30 and 50
            Assert.AreEqual(9, high.Count);
            Assert.AreEqual(2, high.Count(e => Same(e, Hammers, 1)), "two separate Hammer entries");
            Assert.AreEqual(5, high.Count(e => Same(e, Bags, 1)), "five separate bag entries");
            Assert.AreEqual(1, high.Count(e => Same(e, 20630u, 30)));
            Assert.AreEqual(1, high.Count(e => Same(e, 43901u, 50)));

            foreach (var e in low.Concat(med).Concat(high))
                Assert.AreEqual(RewardPoolEntryDef.ScaleStack, e.Scale);
        }

        [TestMethod]
        public void StampProfiles_PoolsCarryTheApprovedWeightsAndKnotItems()
        {
            var store = Store();
            Assert.AreEqual(12, store.Rewards["stamp_crate_low"].Pool.Count);
            Assert.AreEqual(18, store.Rewards["stamp_crate_medium"].Pool.Count);
            Assert.AreEqual(21, store.Rewards["stamp_crate_high"].Pool.Count);

            foreach (var id in ProfileIds)
            {
                var pool = store.Rewards[id].Pool;
                Assert.IsTrue(pool.Any(e => e.Wcid == 1007000 && e.KnotItem == RewardPoolEntryDef.KnotFiber), id + " fiber knot");
                Assert.IsTrue(pool.Any(e => e.Wcid == 1007003 && e.KnotItem == RewardPoolEntryDef.KnotPattern), id + " pattern knot");
                Assert.IsTrue(pool.All(e => e.Scale == RewardPoolEntryDef.ScaleStack), id + " scale");
                Assert.IsTrue(store.Rewards[id].Bundle.All(e => e.Weight == 0), id + " bundle weights unused");
            }

            var perennial = store.Rewards["standard"].Pool.Single(e => e.Wcids.Count == 25).Wcids.OrderBy(x => x).ToList();

            foreach (var id in ProfileIds)
                Assert.IsTrue(store.Rewards[id].Pool.Any(e => e.Wcids.OrderBy(x => x).SequenceEqual(perennial)), id + " carries the standard Perennial group");

            Assert.AreEqual(0.5, store.Rewards["stamp_crate_low"].Pool.Single(e => e.Wcids.Count == 25).Weight, 1e-9);
            Assert.AreEqual(1.2, store.Rewards["stamp_crate_medium"].Pool.Single(e => e.Wcids.Count == 25).Weight, 1e-9);
            Assert.AreEqual(2.0, store.Rewards["stamp_crate_high"].Pool.Single(e => e.Wcids.Count == 25).Weight, 1e-9);

            var highAet = store.Rewards["stamp_crate_high"].Pool.Where(e => e.Wcids.Contains(42635)).OrderBy(e => e.ItemMaxLevel).ToList();
            Assert.AreEqual(2, highAet.Count);
            Assert.AreEqual(4, highAet[0].ItemMaxLevel);
            Assert.AreEqual(5, highAet[1].ItemMaxLevel);
        }

        private static readonly uint[] Dyes = { 7975, 7976, 7977, 8641, 8642, 8643, 11469, 11470, 11471 };
        private static readonly uint[] Lures = { 1008706, 1008707, 1008708, 1008709, 1008710 };
        private static readonly uint[] Atlan = { 1007400, 1007401, 1007402 };
        private static readonly uint[] Plumes = { 1006153, 1006154, 1006155, 1006156, 1006157, 1006158, 1006159, 1006160 };
        private static readonly uint[] Aetheria = { 42635, 42636, 42637 };
        private static readonly uint[] T3 = { 30250, 30251, 30252, 52034 };
        private static readonly uint[] T4 = Enumerable.Range(1008400, 28).Select(i => (uint)i).ToArray();

        private static string Key(uint[] group) => "[" + string.Join(",", group.OrderBy(x => x)) + "]";

        // (wcid or group key, qty, weight, knotItem, itemMaxLevel), typed from the owner-approved tables, in order
        private static string Row(object w, int qty, double weight, string knot = null, int? level = null) =>
            $"{(w is uint[] g ? Key(g) : w.ToString())}|{qty}|{weight.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{knot}|{level}";

        private static string Row(RewardPoolEntryDef e) =>
            Row(e.Wcid != 0 ? e.Wcid : (object)e.Wcids.ToArray(), e.Qty, e.Weight, e.KnotItem, e.ItemMaxLevel);

        [TestMethod]
        public void StampProfiles_PoolEntriesAreExactlyTheApprovedTables_InOrder()
        {
            var perennial = Store().Rewards["standard"].Pool.Single(e => e.Wcids.Count == 25).Wcids.ToArray();

            var low = new[]
            {
                Row(1007000, 1, 14, "fiber"), Row(1004101, 25, 14), Row(20630, 5, 12), Row(6331, 1, 10), Row(43901, 25, 10),
                Row(Dyes, 2, 8), Row(1007003, 1, 6, "pattern"), Row(19483, 1, 4), Row(Bags, 2, 4), Row(29295, 1, 3), Row(1006650, 10, 2.5), Row(perennial, 1, 0.5),
            };

            var medium = new[]
            {
                Row(1007000, 2, 13, "fiber"), Row(1004101, 40, 12), Row(20630, 10, 11), Row(1007003, 1, 8, "pattern"), Row(Lures, 1, 8), Row(43901, 40, 8),
                Row(Bags, 5, 6), Row(1006650, 15, 5), Row(Dyes, 3, 5), Row(Atlan, 1, 4), Row(Plumes, 1, 4), Row(29295, 1, 4),
                Row(Aetheria, 1, 3, null, 4), Row(perennial, 1, 1.2), Row(T3, 1, 1.0), Row(30258, 1, 0.4), Row(1008901, 1, 0.3), Row(T4, 1, 0.1),
            };

            var high = new[]
            {
                Row(1007000, 3, 12, "fiber"), Row(1007003, 1, 10, "pattern"), Row(20630, 20, 10), Row(Lures, 2, 9), Row(1004101, 60, 8), Row(43901, 50, 7.5),
                Row(Hammers, 1, 7), Row(1006650, 25, 5), Row(Atlan, 1, 5), Row(29295, 1, 4), Row(Plumes, 2, 3), Row(Aetheria, 1, 3, null, 4),
                Row(1007900, 1, 3), Row(1007901, 1, 3), Row(1008000, 1, 2.5), Row(Aetheria, 1, 2, null, 5), Row(perennial, 1, 2.0), Row(T3, 1, 1.2),
                Row(30258, 1, 1.0), Row(1008901, 1, 1.0), Row(T4, 1, 0.8),
            };

            var store = Store();
            CollectionAssert.AreEqual(low, store.Rewards["stamp_crate_low"].Pool.Select(Row).ToList());
            CollectionAssert.AreEqual(medium, store.Rewards["stamp_crate_medium"].Pool.Select(Row).ToList());
            CollectionAssert.AreEqual(high, store.Rewards["stamp_crate_high"].Pool.Select(Row).ToList());
        }

        [TestMethod]
        public void StampProfiles_CarryNoFoolproofSalvage()
        {
            var store = Store();
            var banned = new HashSet<uint>(FoolproofSalvage.Wcids);

            foreach (var id in ProfileIds)
                foreach (var e in AllEntries(store.Rewards[id]))
                    Assert.IsFalse(AllWcids(e).Any(banned.Contains), $"{id} lists a Foolproof wcid");
        }

        [TestMethod]
        public void StampProfiles_SalvageBagsAndHammersAreOnlyTheFourApprovedTypes()
        {
            var store = Store();
            var bagSet = new HashSet<uint>(Bags);
            var hammerSet = new HashSet<uint>(Hammers);

            foreach (var id in ProfileIds)
            {
                foreach (var e in AllEntries(store.Rewards[id]))
                {
                    var wcids = AllWcids(e).ToList();
                    var touchesBag = wcids.Any(bagSet.Contains);
                    var touchesHammer = wcids.Any(hammerSet.Contains);

                    if (touchesBag)
                        Assert.IsTrue(wcids.All(bagSet.Contains) && wcids.Count == 4, $"{id}: a bag entry lists exactly the four bags");

                    if (touchesHammer)
                        Assert.IsTrue(wcids.All(hammerSet.Contains) && wcids.Count == 4, $"{id}: a Hammer entry lists exactly the four Hammers");
                }
            }
        }

        [TestMethod]
        public void StampProfiles_EveryForkWcidHasAWeenieFile()
        {
            var store = Store();
            var fork = new SortedSet<uint>();

            foreach (var id in ProfileIds)
                foreach (var e in AllEntries(store.Rewards[id]))
                    foreach (var w in AllWcids(e).Where(w => w >= 1000000))
                        fork.Add(w);

            foreach (var w in CrateWcids.Append(PackWcid))
                fork.Add(w);

            foreach (var row in Ladder())
            {
                if (row.Crate != null && row.Crate.Wcid >= 1000000)
                    fork.Add(row.Crate.Wcid);

                if (row.Pack != null && row.Pack.Wcid >= 1000000)
                    fork.Add(row.Pack.Wcid);
            }

            var dir = FindRepoDir("Content/sql/weenies");
            var missing = fork.Where(w => Directory.GetFiles(dir, w + " *.sql").Length == 0).ToList();
            Assert.AreEqual(0, missing.Count, "fork wcids with no weenie file: " + string.Join(", ", missing));
        }

        // ---- ladder ----------------------------------------------------------------------------------

        [TestMethod]
        public void Ladder_CrateRungsAreEvery250_With_TierBoundaries()
        {
            var crateRows = Ladder().Where(r => r.Crate != null).ToList();
            CollectionAssert.AreEqual(Enumerable.Range(1, 20).Select(i => (uint)(i * 250)).ToList(), crateRows.Select(r => r.Threshold).ToList());

            foreach (var r in crateRows)
            {
                var (tier, profile, wcid) = r.Threshold <= 1000 ? ("low", ProfileIds[0], CrateWcids[0])
                    : r.Threshold <= 2000 ? ("medium", ProfileIds[1], CrateWcids[1])
                    : ("high", ProfileIds[2], CrateWcids[2]);

                Assert.AreEqual(tier, r.Crate.Tier, "tier at " + r.Threshold);
                Assert.AreEqual(profile, r.Crate.Profile, "profile at " + r.Threshold);
                Assert.AreEqual(wcid, r.Crate.Wcid, "wcid at " + r.Threshold);
            }
        }

        [TestMethod]
        public void Ladder_PackRungsAreEvery1000()
        {
            var packRows = Ladder().Where(r => r.Pack != null).ToList();
            CollectionAssert.AreEqual(new uint[] { 1000, 2000, 3000, 4000, 5000 }, packRows.Select(r => r.Threshold).ToList());
            Assert.IsTrue(packRows.All(r => r.Pack.Wcid == PackWcid));
        }

        [TestMethod]
        public void Ladder_EveryCrateRowNamesAnExistingProfile_AndTheCrateWeenieOfItsTier()
        {
            var store = Store();

            foreach (var r in Ladder().Where(r => r.Crate != null))
            {
                Assert.IsTrue(store.Rewards.ContainsKey(r.Crate.Profile), $"rung {r.Threshold} names profile {r.Crate.Profile}");
                Assert.IsTrue(WeenieSql(r.Crate.Wcid).Contains($"VALUES ({r.Crate.Wcid},"), $"rung {r.Threshold} crate weenie");
            }
        }

        [TestMethod]
        public void Ladder_CrateOnlyRungsKeepTheirEmptyLabel_AndTheLadderHas60Rows()
        {
            var rows = Ladder();
            Assert.AreEqual(60, rows.Count);

            foreach (var t in new uint[] { 1250, 1750, 2250, 2750, 3250, 3750, 4250, 4750 })
            {
                var r = rows.Single(x => x.Threshold == t);
                Assert.AreEqual("", r.Label);
                Assert.AreEqual(0, r.Effects.Count);
                Assert.IsNull(r.Gem);
                Assert.IsNotNull(r.Crate);
            }
        }

        // ---- the claim stamps a crate the reward store can open --------------------------------------

        private static uint nextGuid = 0x7D200000;

        private static WorldObject StandIn(uint wcid) =>
            new Stackable(new Weenie { WeenieClassId = wcid, WeenieType = WeenieType.Stackable }, new ObjectGuid(nextGuid++));

        /// <summary>Runs <paramref name="body"/> with <paramref name="store"/> published as WorldEventManager.Store (the one the crate opening reads), then restores the previous store and catalog.</summary>
        private static void WithStore(WorldEventAxisStore store, Action body)
        {
            var previousStore = WorldEventManager.Store;
            var previousCatalog = WorldEventManager.Catalog;

            WorldEventManager.InitializeWith(() => (store, new WorldEventCatalog(new Dictionary<string, IReadOnlyList<FamilyMember>>(), new List<string>())));

            try
            {
                body();
            }
            finally
            {
                WorldEventManager.InitializeWith(() => (previousStore, previousCatalog));
            }
        }

        private sealed class AnyRoom : IClaimRoom
        {
            public bool TryReserve(uint wcid) => true;
        }

        /// <summary>Every grant the planner makes at level 5000 on the shipped ladder: 20 crates and 5 packs.</summary>
        private static IReadOnlyList<StampGrant> AllShippedGrants() =>
            QuestStampRewardClaims.Plan(Ladder(), 5000, new HashSet<string>(), new AnyRoom()).Grants;

        [TestMethod]
        public void TheClaimCreatesNoCrate_WhenItsProfileIsNotLoadedInTheRewardStore()
        {
            var crate = AllShippedGrants().First(g => g.Kind == StampGrantKind.Crate);
            var created = 0;

            // the default store is empty: the profile is not there
            WithStore(WorldEventAxisStore.Empty, () =>
            {
                Assert.IsFalse(WorldEventHooks.RewardProfileOpens(crate.Profile));

                var made = QuestStampRewardClaims.CreateGrantObject(crate, w => { created++; return StandIn(w); });

                Assert.IsNull(made, "null routes to the retryable create-failed path, so no ledger key is recorded");
                Assert.AreEqual(0, created, "nothing is created for a crate that could not open");
            });
        }

        [TestMethod]
        public void TheClaimCreatesNoCrate_WhenOnlyThatCratesProfileIsMissingFromAnOtherwiseLoadedStore()
        {
            // a hot reload that drops ONE stamp profile (Step 1 drops a whole profile on one bad entry) while the rest of rewards.json loads
            var crates = AllShippedGrants().Where(g => g.Kind == StampGrantKind.Crate).ToList();
            var low = crates.First(g => g.Profile == "stamp_crate_low");
            var high = crates.First(g => g.Profile == "stamp_crate_high");

            var dir = Path.GetDirectoryName(RewardsPath);
            string Read(string name) => File.ReadAllText(Path.Combine(dir, name));

            var rewards = System.Text.Json.Nodes.JsonNode.Parse(Read("rewards.json"));
            var array = rewards["rewards"].AsArray();
            var lowNode = array.Single(n => n["id"].GetValue<string>() == "stamp_crate_low");
            array.Remove(lowNode);

            var partial = WorldEventAxisStore.Parse(Read("sources.json"), Read("families.json"), Read("goals.json"), rewards.ToJsonString(), Read("anchors.json"), Read("bosses.json"));
            Assert.IsFalse(partial.Rewards.ContainsKey("stamp_crate_low"), "premise: the low profile is gone");
            Assert.IsTrue(partial.Rewards.ContainsKey("stamp_crate_high"), "premise: the others loaded");

            var created = 0;

            WithStore(partial, () =>
            {
                Assert.IsNull(QuestStampRewardClaims.CreateGrantObject(low, w => { created++; return StandIn(w); }));
                Assert.AreEqual(0, created);

                // control: a crate whose profile IS loaded is created in the same store
                Assert.IsNotNull(QuestStampRewardClaims.CreateGrantObject(high, w => { created++; return StandIn(w); }));
                Assert.AreEqual(1, created);
            });
        }

        [TestMethod]
        public void ThePackIsCreatedWithoutAProfile_EvenWhenTheRewardStoreIsEmpty()
        {
            var pack = AllShippedGrants().First(g => g.Kind == StampGrantKind.Pack);

            WithStore(WorldEventAxisStore.Empty, () =>
            {
                var made = QuestStampRewardClaims.CreateGrantObject(pack, StandIn);

                Assert.IsNotNull(made);
                Assert.IsNull(made.GetProperty(PropertyString.WorldEventRewardProfile), "a pack is not stamped");
            });
        }

        [TestMethod]
        public void ProfileOpens_IsFalseForNullBlankAndUnknownIds_AndTrueForEveryShippedStampProfile()
        {
            WithStore(Store(), () =>
            {
                foreach (var id in ProfileIds)
                    Assert.IsTrue(WorldEventRewardCrate.ProfileOpens(id), id);

                Assert.IsFalse(WorldEventRewardCrate.ProfileOpens(null));
                Assert.IsFalse(WorldEventRewardCrate.ProfileOpens(""));
                Assert.IsFalse(WorldEventRewardCrate.ProfileOpens("no_such_profile"));
            });

            WithStore(WorldEventAxisStore.Empty, () => Assert.IsFalse(WorldEventRewardCrate.ProfileOpens("stamp_crate_low")));
        }

        [TestMethod]
        public void TheCrateOpening_AndTheClaim_ShareOneProfileTest()
        {
            var src = File.ReadAllText(FindRepoDir("Source/ACE.Server/WorldEvents/WorldEventRewardCrate.cs")).Replace("\r\n", "\n");
            var open = src.Substring(src.IndexOf("private static void Open(", StringComparison.Ordinal));

            StringAssert.Contains(open, "if (!ProfileOpens(profile))");
            Assert.IsFalse(open.Contains("reward.Pool.Count == 0"), "Open must not carry its own copy of the pool/bundle condition");

            var claims = File.ReadAllText(FindRepoDir("Source/ACE.Server/Entity/QuestStampRewardClaims.cs"));
            StringAssert.Contains(claims, "WorldEventHooks.RewardProfileOpens(grant.Profile)");
            StringAssert.Contains(File.ReadAllText(FindRepoDir("Source/ACE.Server/WorldEvents/WorldEventHooks.cs")), "WorldEventRewardCrate.ProfileOpens(id)");
        }

        [TestMethod]
        public void ACrateThatWillNotCreate_ReturnsNull_WithTheStoreLoaded()
        {
            var crate = AllShippedGrants().First(g => g.Kind == StampGrantKind.Crate);

            WithStore(Store(), () => Assert.IsNull(QuestStampRewardClaims.CreateGrantObject(crate, _ => null)));
        }

        // ---- the composition: what a claimed crate opens with, on the SHIPPED content ----------------

        /// <summary>
        /// A Random that DELEGATES every draw to an inner Random and counts NextDouble() only. It never derives behaviour from the base class: a derived
        /// Random's bounded Next(int) calls the virtual Sample() (CLAUDE.md), so counting there would also count integer draws. The roller takes exactly
        /// one NextDouble per weighted pick (the weights sum and the pick), and its wcid-group choice and the bundle use Next(int), which is not counted.
        /// </summary>
        private sealed class CountingRandom : Random
        {
            private readonly Random inner;

            public int Doubles;

            public CountingRandom(int seed) => inner = new Random(seed);

            public override double NextDouble() { Doubles++; return inner.NextDouble(); }
            public override int Next() => inner.Next();
            public override int Next(int maxValue) => inner.Next(maxValue);
            public override int Next(int minValue, int maxValue) => inner.Next(minValue, maxValue);
            public override long NextInt64() => inner.NextInt64();
            public override long NextInt64(long maxValue) => inner.NextInt64(maxValue);
            public override long NextInt64(long minValue, long maxValue) => inner.NextInt64(minValue, maxValue);
            public override float NextSingle() => inner.NextSingle();
            public override void NextBytes(byte[] buffer) => inner.NextBytes(buffer);
            public override void NextBytes(Span<byte> buffer) => inner.NextBytes(buffer);
        }

        private static readonly Dictionary<string, int> ExpectedPicks = new Dictionary<string, int>
        {
            ["stamp_crate_low"] = 2, ["stamp_crate_medium"] = 3, ["stamp_crate_high"] = 4,
        };

        /// <summary>The claim's own create-and-stamp step on the grant, then the multiplier and profile read back exactly as WorldEventRewardCrate.Open reads them.</summary>
        private static (double Multiplier, string Profile) StampAsTheClaimDoes(StampGrant grant)
        {
            var crate = QuestStampRewardClaims.CreateGrantObject(grant, StandIn);
            Assert.IsNotNull(crate, $"{grant.Key}: the claim could not create its crate");

            return (WorldEventRewardCrate.ResolveMultiplier(crate.GetProperty(PropertyFloat.WorldEventRewardMultiplier)),
                WorldEventRewardCrate.ResolveProfile(crate.GetProperty(PropertyString.WorldEventRewardProfile)));
        }

        [TestMethod]
        public void AClaimedCrate_OpensWithExactlyItsDraws_AndPaysItsBundle_OnTheShippedContent()
        {
            var store = Store();
            var crates = AllShippedGrants().Where(g => g.Kind == StampGrantKind.Crate).ToList();
            Assert.AreEqual(20, crates.Count);

            var picksSeen = new SortedSet<int>();

            WithStore(store, () =>
            {
                foreach (var grant in crates)
                {
                    var (multiplier, profile) = StampAsTheClaimDoes(grant);

                    Assert.AreEqual(grant.Profile, profile, $"{grant.Key} opens its own profile");

                    var def = store.Rewards[profile];
                    var expected = ExpectedPicks[profile];

                    Assert.AreEqual(expected, def.Draws, $"{profile}: the shipped draws");

                    for (var seed = 1; seed <= 25; seed++)
                    {
                        var rng = new CountingRandom(seed);
                        var rolled = WorldEventRewardCrate.RollRows(def, multiplier, rng, out var bundleKeys);

                        Assert.AreEqual(expected, rng.Doubles, $"{grant.Key} seed {seed}: pool picks");
                        picksSeen.Add(rng.Doubles);

                        AssertBundlePaid(def, rolled, bundleKeys, $"{grant.Key} seed {seed}");
                    }
                }
            });

            CollectionAssert.AreEqual(new[] { 2, 3, 4 }, picksSeen.ToList(), "all three tiers were exercised");
        }

        private static void AssertBundlePaid(RewardDef def, List<RolledReward> rolled, HashSet<(uint, int?, string)> bundleKeys, string where)
        {
            Assert.IsTrue(bundleKeys.Count > 0, where + ": bundle rows were rolled");

            long Total(IEnumerable<uint> wcids) => rolled.Where(r => wcids.Contains(r.Wcid)).Sum(r => (long)r.Qty);

            // every bundle entry is paid at least once at its full qty on top of whatever the draws added (rows merge by summing)
            foreach (var fixedEntry in def.Bundle.Where(e => e.Wcid != 0).GroupBy(e => e.Wcid))
                Assert.IsTrue(Total(new[] { fixedEntry.Key }) >= fixedEntry.Sum(e => (long)e.Qty), $"{where}: bundle wcid {fixedEntry.Key}");

            foreach (var group in def.Bundle.Where(e => e.Wcid == 0).GroupBy(e => string.Join(",", e.Wcids.OrderBy(x => x))))
                Assert.IsTrue(Total(group.First().Wcids) >= group.Sum(e => (long)e.Qty), $"{where}: bundle group [{group.Key}]");

            Assert.IsTrue(bundleKeys.All(k => rolled.Any(r => r.Wcid == k.Item1)), where + ": every bundle row survives into the payout");
        }

        [TestMethod]
        public void TheCrateCompositionTest_FailsWhenAClaimStampsAMultiplierOfTwo()
        {
            // the proof the composition test above has teeth: the same arithmetic with the stamp changed to 2.0 picks one extra time
            var store = Store();

            foreach (var (profile, draws) in ExpectedPicks)
            {
                var rng = new CountingRandom(1);
                WorldEventRewardCrate.RollRows(store.Rewards[profile], WorldEventRewardCrate.ResolveMultiplier(2.0), rng, out _);

                Assert.AreEqual(draws + 1, rng.Doubles, $"{profile} at 2.0 picks draws + 1");
                Assert.AreNotEqual(draws, rng.Doubles);
            }
        }

        [TestMethod]
        public void TheCountingRandom_CountsPicksOnly_NotIntegerDraws()
        {
            // the instrument itself: Next(int) and Next(int,int) are not counted, NextDouble is, and the stream equals new Random(seed)
            var counted = new CountingRandom(7);
            var plain = new Random(7);

            Assert.AreEqual(plain.Next(10), counted.Next(10));
            Assert.AreEqual(plain.Next(3, 9), counted.Next(3, 9));
            Assert.AreEqual(0, counted.Doubles);
            Assert.AreEqual(plain.NextDouble(), counted.NextDouble());
            Assert.AreEqual(1, counted.Doubles);
        }

        // ---- the crate text names its draws ----------------------------------------------------------

        [TestMethod]
        public void EachCrateWeenieLongDesc_NamesItsProfilesDrawCount()
        {
            var store = Store();
            var seen = new HashSet<uint>();

            foreach (var row in Ladder().Where(r => r.Crate != null))
            {
                if (!seen.Add(row.Crate.Wcid))
                    continue;

                var m = Regex.Match(WeenieSql(row.Crate.Wcid), @"plus (\d+) more rewards");
                Assert.IsTrue(m.Success, $"wcid {row.Crate.Wcid}: the LongDesc says 'plus N more rewards'");
                Assert.AreEqual(store.Rewards[row.Crate.Profile].Draws, int.Parse(m.Groups[1].Value), $"wcid {row.Crate.Wcid} ({row.Crate.Profile})");
            }

            CollectionAssert.AreEquivalent(CrateWcids, seen.ToList(), "every crate weenie was checked");
        }

        // ---- weenies ---------------------------------------------------------------------------------

        [TestMethod]
        public void CrateWeenies_AreRewardCrates_WithNoUseEmote_AndNoProfileStamp()
        {
            foreach (var w in CrateWcids)
            {
                var sql = WeenieSql(w);
                StringAssert.Contains(sql, $"({w}, 9078, True)", $"{w} carries PropertyBool 9078");
                StringAssert.Contains(sql, "-- @owner: quest-stamps");
                StringAssert.Contains(sql, ", 38, ");
                Assert.IsFalse(sql.Contains("weenie_properties_emote"), $"{w} has no emote set");
                Assert.IsFalse(sql.Contains($"({w}, 9028,") || sql.Contains($"({w},9028,"), $"{w} carries no PropertyString 9028");
                StringAssert.Contains(sql, $"({w},  11,     1) /* MaxStackSize */");
                StringAssert.Contains(sql, $"({w},  33,     1) /* Bonded */");
                StringAssert.Contains(sql, "'Use this crate to open it.'");
            }
        }

        [TestMethod]
        public void PackWeenie_Holds96_AndIsAttunedAndBonded()
        {
            var sql = WeenieSql(PackWcid);
            StringAssert.Contains(sql, "-- @owner: quest-stamps");
            StringAssert.Contains(sql, $"({PackWcid},   6,         96) /* ItemsCapacity */");
            StringAssert.Contains(sql, $"({PackWcid}, 114,          1) /* Attuned - Attuned */");
            StringAssert.Contains(sql, $"({PackWcid},  33,          1) /* Bonded - Bonded */");
            StringAssert.Contains(sql, "'Drift Pack'");
        }
    }
}
