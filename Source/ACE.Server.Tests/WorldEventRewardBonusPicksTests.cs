using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// RewardDef.BonusPickGroups: each named group draws exactly its count of items from its own weighted list, at full quantity,
    /// IN ADDITION to the pool rolls and the bundle, groups in array order, and a profile without groups rolls exactly what it always did.
    ///
    /// The golden rows below were produced by running origin/master's RollRows (commit 007c7fc5e, before the bonus fields existed)
    /// over <see cref="OldProfile"/>; they are text, not a call into the new code, so they cannot agree with a regression by being
    /// computed by it. Synthetic profiles only.
    /// </summary>
    [TestClass]
    public class WorldEventRewardBonusPicksTests
    {
        private static RewardPoolEntryDef Bonus(uint wcid, int qty = 1, double weight = 1, string scale = "stack") =>
            new RewardPoolEntryDef { Wcid = wcid, Qty = qty, Weight = weight, Scale = scale };

        // three lists of equal-weight, qty-1 entries, as the Christmas present uses them
        private static readonly uint[] Wearable = { 7101, 7102, 7103, 7104 };
        private static readonly uint[] Decor = { 7201, 7202, 7203 };
        private static readonly uint[] Consumable = { 7301, 7302, 7303, 7304, 7305 };
        private static readonly uint[] AllBonusWcids = Wearable.Concat(Decor).Concat(Consumable).ToArray();

        private static BonusPickGroupDef Group(string name, uint[] wcids, int count = 1) =>
            new BonusPickGroupDef { Name = name, Count = count, Entries = wcids.Select(w => Bonus(w)).ToList() };

        private static List<BonusPickGroupDef> ThreeGroups() => new List<BonusPickGroupDef>
        {
            Group("wearable", Wearable), Group("decor", Decor), Group("consumable", Consumable)
        };

        private static RewardDef WithGroups(bool withBundle, List<BonusPickGroupDef> groups = null)
        {
            var reward = OldProfile(withBundle);

            reward.BonusPickGroups = groups ?? ThreeGroups();

            return reward;
        }

        private static List<RolledReward> Rows(RewardDef reward, double m, int seed) =>
            WorldEventRewardCrate.RollRows(reward, m, new Random(seed), out _);

        private static int QtyOf(IEnumerable<RolledReward> rows, uint[] wcids) => rows.Where(r => wcids.Contains(r.Wcid)).Sum(r => r.Qty);

        private static string Text(IEnumerable<RolledReward> rows) => string.Join(",", rows.Select(WorldEventRewardCrate.DescribeRow));

        private static readonly (bool Bundle, double M, int Seed, string Rows)[] Golden =
        {
            (false, 1.0, 1, "101:10,102:1|0"),
            (false, 1.0, 2, "202:2(L3),101:5,201:2(L3)|0"),
            (false, 1.0, 3, "101:5,103:1,201:2(L3)|0"),
            (false, 1.0, 4, "203:2(L3),103:1,102:1|0"),
            (false, 1.0, 5, "101:15|0"),
            (false, 1.0, 6, "202:2(L3),203:4(L3)|0"),
            (false, 1.5, 1, "101:10,102:1,202:1(L3)|0"),
            (false, 1.5, 2, "202:2(L3),101:7,201:2(L3)|0"),
            (false, 1.5, 3, "101:5,103:1,201:2(L3),903:5|0"),
            (false, 1.5, 4, "203:2(L3),103:1,102:1,101:3|0"),
            (false, 1.5, 5, "101:15,903:5|0"),
            (false, 1.5, 6, "202:2(L3),203:4(L3),903:5|0"),
            (true, 1.0, 1, "101:10,102:1,301:2,404:1|2"),
            (true, 1.0, 2, "202:2(L3),101:5,201:2(L3),301:2,402:1|2"),
            (true, 1.0, 3, "101:5,103:1,201:2(L3),301:2,403:1|2"),
            (true, 1.0, 4, "203:2(L3),103:1,102:1,301:2,401:1|2"),
            (true, 1.0, 5, "101:15,301:2,403:1|2"),
            (true, 1.0, 6, "202:2(L3),203:4(L3),301:2,403:1|2"),
            (true, 1.5, 1, "101:10,102:1,202:1(L3),301:2,402:1|2"),
            (true, 1.5, 2, "202:2(L3),101:7,201:2(L3),301:2,402:1|2"),
            (true, 1.5, 3, "101:5,103:1,201:2(L3),903:5,301:2,401:1|2"),
            (true, 1.5, 4, "203:2(L3),103:1,102:1,101:3,301:2,403:1|2"),
            (true, 1.5, 5, "101:15,903:5,301:2,402:1|2"),
            (true, 1.5, 6, "202:2(L3),203:4(L3),903:5,301:2,402:1|2"),
        };

        /// <summary>
        /// A profile built only from fields that exist on origin/master (no bonus fields), so the same text compiles against the
        /// pre-change code that the golden rows were taken from.
        /// </summary>
        internal static RewardDef OldProfile(bool withBundle)
        {
            var reward = new RewardDef
            {
                Id = "golden",
                Draws = 3,
                Pool = new List<RewardPoolEntryDef>
                {
                    new RewardPoolEntryDef { Wcid = 101, Qty = 5, Weight = 10, Scale = "stack" },
                    new RewardPoolEntryDef { Wcid = 102, Qty = 1, Weight = 4, Scale = "chance" },
                    new RewardPoolEntryDef { Wcid = 103, Qty = 1, Weight = 6, Scale = "bags", BagWcid = 903, BagsPerUnit = 10 },
                    new RewardPoolEntryDef { Qty = 2, Weight = 8, Scale = "stack", Wcids = new List<uint> { 201, 202, 203 }, ItemMaxLevel = 3 },
                },
            };

            if (withBundle)
            {
                reward.Bundle = new List<RewardPoolEntryDef>
                {
                    new RewardPoolEntryDef { Wcid = 301, Qty = 2, Scale = "stack" },
                    new RewardPoolEntryDef { Qty = 1, Scale = "stack", Wcids = new List<uint> { 401, 402, 403, 404 } },
                };
            }

            return reward;
        }

        internal static string Dump(RewardDef reward, double multiplier, int seed)
        {
            var rows = WorldEventRewardCrate.RollRows(reward, multiplier, new Random(seed), out var keys);

            return string.Join(",", rows.Select(WorldEventRewardCrate.DescribeRow)) + "|" + keys.Count;
        }

        // ---- a profile without bonus picks rolls what origin/master rolled ----

        [TestMethod]
        public void WithoutBonusPicks_RollsTheRowsOriginMasterRolled()
        {
            foreach (var g in Golden)
                Assert.AreEqual(g.Rows, Dump(OldProfile(g.Bundle), g.M, g.Seed), $"bundle={g.Bundle} m={g.M} seed={g.Seed}");
        }

        [TestMethod]
        public void NoGroups_NullOrEmptyOrEmptyEntries_IsInert()
        {
            foreach (var g in Golden)
            {
                var reward = OldProfile(g.Bundle);

                reward.BonusPickGroups = new List<BonusPickGroupDef>();
                Assert.AreEqual(g.Rows, Dump(reward, g.M, g.Seed), $"empty list, bundle={g.Bundle} m={g.M} seed={g.Seed}");

                reward.BonusPickGroups = null;
                Assert.AreEqual(g.Rows, Dump(reward, g.M, g.Seed), $"null list, bundle={g.Bundle} m={g.M} seed={g.Seed}");
            }
        }

        [TestMethod]
        public void TheGroupRollsComeAfterThePoolAndBundle_SoTheirRowsAreExactlyTheOldOnes()
        {
            // The bonus wcids (71xx, 72xx, 73xx) are in no pool or bundle row, so removing them leaves the old rows verbatim.
            foreach (var g in Golden)
            {
                var rows = Rows(WithGroups(g.Bundle), g.M, g.Seed);
                var rest = string.Join(",", rows.Where(r => !AllBonusWcids.Contains(r.Wcid)).Select(WorldEventRewardCrate.DescribeRow));

                Assert.AreEqual(g.Rows.Split('|')[0], rest, $"bundle={g.Bundle} m={g.M} seed={g.Seed}");
            }
        }

        // ---- one guaranteed draw per group, each from its own list ----

        [TestMethod]
        public void EachGroupDrawsExactlyItsCount_FromItsOwnListOnly()
        {
            foreach (var counts in new[] { (1, 1, 1), (2, 1, 3), (1, 4, 2) })
            {
                var groups = new List<BonusPickGroupDef>
                {
                    Group("wearable", Wearable, counts.Item1), Group("decor", Decor, counts.Item2), Group("consumable", Consumable, counts.Item3)
                };

                for (var seed = 1; seed <= 60; seed++)
                {
                    var rows = Rows(WithGroups(true, groups), 1.0, seed);

                    // every entry is qty 1, so the qty total of a list is the number of draws that landed in it
                    Assert.AreEqual(counts.Item1, QtyOf(rows, Wearable), $"{counts} seed={seed} wearable");
                    Assert.AreEqual(counts.Item2, QtyOf(rows, Decor), $"{counts} seed={seed} decor");
                    Assert.AreEqual(counts.Item3, QtyOf(rows, Consumable), $"{counts} seed={seed} consumable");
                }
            }
        }

        [TestMethod]
        public void TheDefaultCountIsOne_PerGroup()
        {
            Assert.AreEqual(1, new BonusPickGroupDef().Count);

            for (var seed = 1; seed <= 30; seed++)
            {
                var rows = Rows(WithGroups(false), 1.0, seed);

                Assert.AreEqual(1, QtyOf(rows, Wearable), $"seed {seed}");
                Assert.AreEqual(1, QtyOf(rows, Decor), $"seed {seed}");
                Assert.AreEqual(1, QtyOf(rows, Consumable), $"seed {seed}");
            }
        }

        [TestMethod]
        public void IsDeterministicForASeed_AndEveryEntryOfEveryListIsReachable()
        {
            var seen = new HashSet<uint>();

            for (var seed = 1; seed <= 300; seed++)
            {
                var a = Text(Rows(WithGroups(true), 1.0, seed));
                var b = Text(Rows(WithGroups(true), 1.0, seed));

                Assert.AreEqual(a, b, $"seed {seed}");

                foreach (var r in Rows(WithGroups(true), 1.0, seed).Where(r => AllBonusWcids.Contains(r.Wcid)))
                    seen.Add(r.Wcid);
            }

            CollectionAssert.AreEquivalent(AllBonusWcids, seen.ToArray(), "equal weights within each list reach every entry");
        }

        [TestMethod]
        public void TwoGroups_PositiveControl_OnlyTheListedGroupsPay_AndGroupsAreIndependent()
        {
            for (var seed = 1; seed <= 60; seed++)
            {
                var both = Rows(WithGroups(false, new List<BonusPickGroupDef> { Group("wearable", Wearable), Group("decor", Decor) }), 1.0, seed);
                var first = Rows(WithGroups(false, new List<BonusPickGroupDef> { Group("wearable", Wearable) }), 1.0, seed);

                Assert.AreEqual(1, QtyOf(both, Wearable), $"seed {seed}");
                Assert.AreEqual(1, QtyOf(both, Decor), $"seed {seed}: the second group pays too");
                Assert.AreEqual(0, QtyOf(both, Consumable), $"seed {seed}: a group that is not in the profile pays nothing");

                // control: the one-group profile pays no decor, so the decor above came from the second group
                Assert.AreEqual(0, QtyOf(first, Decor), $"seed {seed}");

                // the first group is drawn before the second, so adding a second group never changes what the first paid
                CollectionAssert.AreEqual(first.Where(r => Wearable.Contains(r.Wcid)).ToList(), both.Where(r => Wearable.Contains(r.Wcid)).ToList(), $"seed {seed}");
            }
        }

        [TestMethod]
        public void GroupsAreAppliedInArrayOrder()
        {
            var differs = 0;

            for (var seed = 1; seed <= 60; seed++)
            {
                var ab = Rows(WithGroups(false, new List<BonusPickGroupDef> { Group("wearable", Wearable), Group("decor", Decor) }), 1.0, seed);
                var ba = Rows(WithGroups(false, new List<BonusPickGroupDef> { Group("decor", Decor), Group("wearable", Wearable) }), 1.0, seed);

                if (Text(ab.Where(r => Wearable.Contains(r.Wcid))) != Text(ba.Where(r => Wearable.Contains(r.Wcid))))
                    differs++;
            }

            Assert.IsTrue(differs > 0, "the second group in the array sees a later position of the same stream, so some seed pays a different wearable");
        }

        [TestMethod]
        public void PaysTheFullQuantity_EvenAtAFractionalMultiplier_AndForAChanceEntry()
        {
            var groups = new List<BonusPickGroupDef>
            {
                new BonusPickGroupDef { Name = "a", Count = 2, Entries = new List<RewardPoolEntryDef> { Bonus(7001, qty: 4), Bonus(7002, qty: 3, scale: "chance") } }
            };

            for (var seed = 1; seed <= 100; seed++)
            {
                foreach (var m in new[] { 0.3, 1.0, 2.0 })
                {
                    var bonus = Rows(WithGroups(false, groups), m, seed).Where(r => r.Wcid == 7001 || r.Wcid == 7002).ToList();

                    Assert.AreEqual(2, bonus.Sum(r => r.Qty / (r.Wcid == 7001 ? 4 : 3)), $"seed {seed} m={m}: two picks, each at its entry's full qty");
                    Assert.IsTrue(bonus.All(r => r.Qty % (r.Wcid == 7001 ? 4 : 3) == 0), $"seed {seed} m={m}: never a scaled-down quantity");
                }
            }
        }

        [TestMethod]
        public void ABonusPickOfAnItemTheCrateAlreadyPays_MergesIntoThatRow()
        {
            var reward = new RewardDef
            {
                Pool = new List<RewardPoolEntryDef> { Bonus(500, qty: 2) },
                Bundle = new List<RewardPoolEntryDef> { new RewardPoolEntryDef { Wcid = 600, Qty = 1 } },
                BonusPickGroups = new List<BonusPickGroupDef>
                {
                    new BonusPickGroupDef { Name = "a", Entries = new List<RewardPoolEntryDef> { Bonus(600, qty: 1) } }
                },
            };

            Assert.AreEqual("500:2,600:2", string.Join(",", Rows(reward, 1.0, 1).Select(r => $"{r.Wcid}:{r.Qty}")));
        }

        [TestMethod]
        public void AGroupOnlyProfile_StillRollsItsGroups()
        {
            var rows = Rows(new RewardDef { BonusPickGroups = ThreeGroups() }, 1.0, 9);

            Assert.AreEqual(3, rows.Sum(r => r.Qty));
            Assert.IsTrue(rows.All(r => AllBonusWcids.Contains(r.Wcid)));
        }

        [TestMethod]
        public void EveryBonusRowIsInTheRefuseOnSkipSet_ThePoolAndNoGroupRowsAreNot()
        {
            for (var seed = 1; seed <= 40; seed++)
            {
                var rows = WorldEventRewardCrate.RollRows(WithGroups(true), 1.0, new Random(seed), out var keys);

                foreach (var r in rows.Where(r => AllBonusWcids.Contains(r.Wcid)))
                    Assert.IsTrue(keys.Contains((r.Wcid, r.ItemMaxLevel, r.KnotItem)), $"seed {seed}: bonus row {r.Wcid} must refuse the open if it is skipped");

                // the two bundle rows are still there, and pool-only rows are not
                Assert.IsTrue(keys.Contains((301u, (int?)null, (string)null)), "the bundle rows stay in the set");
                Assert.IsFalse(keys.Contains((101u, (int?)null, (string)null)), "a pool row may be skipped without refusing the open");
            }
        }

        // ---- the runtime reaches it ----

        [TestMethod]
        public void CrateOpen_RollsThroughRollRows_AndProfileOpensCountsAGroupOnlyProfile()
        {
            var src = ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventRewardCrate.cs");

            // Open rolls through RollRows (the function every test above drives), and RollRows draws each group through the same Roll the pool uses.
            StringAssert.Contains(src, "var rolled = RollRows(reward, multiplier, new Random(), out var bundleKeys);");
            StringAssert.Contains(src, "WorldEventRewardRoller.Roll(group.Entries, Math.Max(1, group.Count), rng)");
            StringAssert.Contains(src, "def.BonusPickGroups != null && def.BonusPickGroups.Any(");
        }

        // ---- store validation ----

        private static string RewardJson(string extra) =>
            @"{ ""rewards"": [ { ""id"": ""r"", ""displayName"": ""R"", ""successCrateWcid"": 1, ""consolationCrateWcid"": 2, ""cacheWcid"": 3,
                ""participantsPerCache"": 8, ""claimWindowSeconds"": 300,
                ""pool"": [ { ""wcid"": 10, ""qty"": 1, ""weight"": 1, ""scale"": ""stack"" } ]" + extra + " } ] }";

        private static WorldEventAxisStore StoreWith(string extra) => WorldEventAxisStore.Parse(null, null, null, RewardJson(extra), null);

        private const string Entry = @"{ ""wcid"": 7001, ""qty"": 1, ""weight"": 1, ""scale"": ""stack"" }";

        private static string GroupJson(string name, string entries, string count = null) =>
            @"{ " + (name == null ? string.Empty : @"""name"": """ + name + @""", ") + (count == null ? string.Empty : @"""count"": " + count + ", ") + @"""entries"": [ " + entries + " ] }";

        private static string Groups(params string[] groups) => @", ""bonusPickGroups"": [ " + string.Join(", ", groups) + " ]";

        [TestMethod]
        public void Store_ReadsTheGroupShape()
        {
            var store = StoreWith(Groups(
                GroupJson("wearable", @"{ ""wcid"": 7001, ""qty"": 1, ""weight"": 2, ""scale"": ""STACK"" }, { ""wcids"": [ 7002, 7003 ], ""qty"": 1, ""weight"": 1, ""scale"": ""stack"" }"),
                GroupJson("decor", Entry, count: "2")));

            CollectionAssert.AreEqual(Array.Empty<string>(), store.Diagnostics.ToArray());

            var groups = store.Rewards["r"].BonusPickGroups;

            Assert.AreEqual(2, groups.Count);
            Assert.AreEqual("wearable", groups[0].Name);
            Assert.AreEqual(1, groups[0].Count, "count defaults to 1");
            Assert.AreEqual(2, groups[0].Entries.Count);
            Assert.AreEqual("stack", groups[0].Entries[0].Scale, "normalised like a pool entry");
            Assert.AreEqual("decor", groups[1].Name);
            Assert.AreEqual(2, groups[1].Count);
        }

        [TestMethod]
        public void Store_AProfileWithoutGroups_IsUnchanged()
        {
            Assert.AreEqual(0, StoreWith(string.Empty).Rewards["r"].BonusPickGroups.Count);
        }

        [TestMethod]
        public void Store_OneInvalidEntryInAnyGroup_DropsTheWholeProfile()
        {
            foreach (var bad in new[]
            {
                @"{ ""wcid"": 0, ""qty"": 1, ""weight"": 1, ""scale"": ""stack"" }",                 // no wcid
                @"{ ""wcid"": 7002, ""qty"": 0, ""weight"": 1, ""scale"": ""stack"" }",              // qty below 1
                @"{ ""wcid"": 7002, ""qty"": 1, ""weight"": 0, ""scale"": ""stack"" }",              // a POOL would drop just this entry; here it drops the PROFILE
                @"{ ""wcid"": 7002, ""qty"": 1, ""weight"": 1, ""scale"": ""sideways"" }",           // unknown scale
                @"{ ""wcid"": 7002, ""wcids"": [ 7003 ], ""qty"": 1, ""weight"": 1, ""scale"": ""stack"" }"
            })
            {
                var store = StoreWith(Groups(GroupJson("wearable", Entry), GroupJson("decor", Entry + ", " + bad)));

                Assert.IsFalse(store.Rewards.ContainsKey("r"), bad);
                Assert.IsTrue(store.Diagnostics.Any(d => d.Contains("group 'decor' entry 1") && d.Contains("profile dropped")), bad + ": " + string.Join("|", store.Diagnostics));
            }
        }

        [TestMethod]
        public void Store_AnInvalidGroup_DropsTheWholeProfile()
        {
            var cases = new (string Group, string Diagnostic)[]
            {
                (GroupJson(null, Entry), "has no name"),
                (GroupJson("  ", Entry), "has no name"),
                (GroupJson("decor", string.Empty), "has no entries"),
                (GroupJson("decor", Entry, count: "0"), "invalid count 0"),
                (GroupJson("decor", Entry, count: "11"), "invalid count 11"),
                (GroupJson("decor", Entry, count: "-1"), "invalid count -1"),
                ("null", "is null"),
            };

            foreach (var c in cases)
            {
                var store = StoreWith(Groups(GroupJson("wearable", Entry), c.Group));

                Assert.IsFalse(store.Rewards.ContainsKey("r"), c.Group);
                Assert.IsTrue(store.Diagnostics.Any(d => d.Contains(c.Diagnostic) && d.Contains("profile dropped")), c.Group + ": " + string.Join("|", store.Diagnostics));
            }

            Assert.IsTrue(StoreWith(Groups(GroupJson("decor", Entry, count: "1"))).Rewards.ContainsKey("r"), "control: count 1");
            Assert.IsTrue(StoreWith(Groups(GroupJson("decor", Entry, count: "10"))).Rewards.ContainsKey("r"), "control: count 10");
        }

        [TestMethod]
        public void Store_AKnotItemEntryInAGroup_DropsTheProfile_ButIsFineInAPool()
        {
            var knot = $@"{{ ""wcid"": {ACE.Server.Knots.KnotItems.FiberWcid}, ""qty"": 1, ""weight"": 1, ""scale"": ""stack"", ""knotItem"": ""fiber"" }}";

            var store = StoreWith(Groups(GroupJson("decor", knot)));

            Assert.IsFalse(store.Rewards.ContainsKey("r"));
            Assert.IsTrue(store.Diagnostics.Any(d => d.Contains("knotItem in a bonus group") && d.Contains("profile dropped")), string.Join("|", store.Diagnostics));

            // control: the same entry is a valid POOL entry, so the group rule is what refused it
            var pool = WorldEventAxisStore.Parse(null, null, null, RewardJson(string.Empty).Replace(@"""pool"": [", @"""pool"": [ " + knot + ", "), null);
            Assert.IsTrue(pool.Rewards.ContainsKey("r"), string.Join("|", pool.Diagnostics));
            Assert.AreEqual(2, pool.Rewards["r"].Pool.Count);
        }

        [TestMethod]
        public void Store_ARepeatedGroupName_DropsTheProfile_CaseInsensitively()
        {
            var store = StoreWith(Groups(GroupJson("decor", Entry), GroupJson(" DECOR ", Entry)));

            Assert.IsFalse(store.Rewards.ContainsKey("r"));
            Assert.IsTrue(store.Diagnostics.Any(d => d.Contains("repeats a group name")), string.Join("|", store.Diagnostics));

            Assert.IsTrue(StoreWith(Groups(GroupJson("decor", Entry), GroupJson("wearable", Entry))).Rewards.ContainsKey("r"), "control: distinct names");
        }

        [TestMethod]
        public void Store_APoolWithABadEntryKeepsTheProfile_TheGroupsDoNot()
        {
            // the contrast the bonus rule rests on: a bad POOL entry is dropped alone
            var pool = WorldEventAxisStore.Parse(null, null, null,
                RewardJson(string.Empty).Replace(@"""pool"": [", @"""pool"": [ { ""wcid"": 0, ""qty"": 1, ""weight"": 1, ""scale"": ""stack"" }, "), null);

            Assert.IsTrue(pool.Rewards.ContainsKey("r"));
        }
    }
}
