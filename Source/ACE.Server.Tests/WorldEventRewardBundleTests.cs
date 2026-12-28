using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Factories;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The fixed bundle of a reward profile (RewardDef.Bundle): rolled in full by WorldEventRewardRoller.Bundle,
    /// validated all-or-nothing by the axis store, and paid by WorldEventRewardCrate.Open after the pool roll.
    /// Synthetic profiles only.
    /// </summary>
    [TestClass]
    public class WorldEventRewardBundleTests
    {
        private static uint nextGuid = 0x7D200000;

        private static RewardPoolEntryDef B(uint wcid, int qty = 1) => new RewardPoolEntryDef { Wcid = wcid, Qty = qty };

        private static RewardPoolEntryDef Pool(uint wcid, int qty, double w) => new RewardPoolEntryDef { Wcid = wcid, Qty = qty, Weight = w, Scale = "stack" };

        private static string Rows(IEnumerable<RolledReward> rows) => string.Join(",", rows.Select(r => $"{r.Wcid}:{r.Qty}"));

        // ---- roller ----

        [TestMethod]
        public void Bundle_PaysEveryEntryAtFullQty_InOrder()
        {
            var rolled = WorldEventRewardRoller.Bundle(new[] { B(100, 3), B(200, 1), B(300, 25) }, new Random(5));

            Assert.AreEqual("100:3,200:1,300:25", Rows(rolled));
        }

        [TestMethod]
        public void Bundle_CarriesItemMaxLevelAndKnotItem()
        {
            var rolled = WorldEventRewardRoller.Bundle(new[]
            {
                new RewardPoolEntryDef { Wcid = 42635, Qty = 1, ItemMaxLevel = 4 },
                new RewardPoolEntryDef { Wcid = ACE.Server.Knots.KnotItems.FiberWcid, Qty = 1, KnotItem = "fiber" },
            }, new Random(1));

            Assert.AreEqual(2, rolled.Count);
            Assert.AreEqual(4, rolled[0].ItemMaxLevel);
            Assert.AreEqual("fiber", rolled[1].KnotItem);
        }

        [TestMethod]
        public void Bundle_WcidsEntry_PicksAMember_AndEveryMemberIsReachable()
        {
            var members = new List<uint> { 11, 22, 33 };
            var entry = new RewardPoolEntryDef { Qty = 2, Wcids = members };
            var seen = new HashSet<uint>();

            for (var seed = 0; seed < 200; seed++)
            {
                var rolled = WorldEventRewardRoller.Bundle(new[] { entry }, new Random(seed));

                Assert.AreEqual(1, rolled.Count);
                Assert.AreEqual(2, rolled[0].Qty);
                Assert.IsTrue(members.Contains(rolled[0].Wcid));
                seen.Add(rolled[0].Wcid);
            }

            Assert.AreEqual(3, seen.Count, "uniform over the list");
        }

        [TestMethod]
        public void Bundle_Empty_DrawsNothingFromTheRng()
        {
            var used = new Random(77);
            var fresh = new Random(77);

            Assert.AreEqual(0, WorldEventRewardRoller.Bundle(new List<RewardPoolEntryDef>(), used).Count);
            Assert.AreEqual(0, WorldEventRewardRoller.Bundle(null, used).Count);
            Assert.AreEqual(fresh.Next(), used.Next(), "the stream is untouched");
        }

        [TestMethod]
        public void Bundle_WithoutWcidsEntries_DrawsNothing_AndAfterThePoolRollLeavesThePoolRowsAlone()
        {
            var pool = new List<RewardPoolEntryDef> { Pool(1, 1, 1), Pool(2, 1, 1), Pool(3, 1, 1) };

            for (var seed = 0; seed < 50; seed++)
            {
                var alone = WorldEventRewardRoller.Roll(pool, 4.0, new Random(seed));
                var rng = new Random(seed);
                var withBundle = WorldEventRewardRoller.Roll(pool, 4.0, rng);
                WorldEventRewardRoller.Bundle(new[] { B(900, 2), new RewardPoolEntryDef { Qty = 1, Wcids = new List<uint> { 7, 8 } } }, rng);

                Assert.AreEqual(Rows(alone), Rows(withBundle), $"seed {seed}: pool rows are decided before the bundle draws");
            }
        }

        [TestMethod]
        public void Open_SourceOrder_BundleOnlyWhenNonEmpty_AndAfterThePoolRoll()
        {
            var src = File.ReadAllText(FindFile("Source/ACE.Server/WorldEvents/WorldEventRewardCrate.cs")).Replace("\r\n", "\n");
            // the pool roll and the bundle live in RollRows (extracted from Open so the quest stamp crates can be rolled in a test); Open calls it
            var open = src.Substring(src.IndexOf("internal static List<RolledReward> RollRows(", StringComparison.Ordinal));
            StringAssert.Contains(src, "var rolled = RollRows(reward, multiplier, new Random(), out var bundleKeys);");

            var pool = open.IndexOf("WorldEventRewardRoller.Roll(", StringComparison.Ordinal);
            var gate = open.IndexOf("if (reward.Bundle != null && reward.Bundle.Count > 0)", StringComparison.Ordinal);
            var bundle = open.IndexOf("WorldEventRewardRoller.Bundle(", StringComparison.Ordinal);

            Assert.IsTrue(pool >= 0 && gate > pool && bundle > gate, "pool roll, then the non-empty gate, then the bundle roll");
            StringAssert.Contains(open, "WorldEventRewardRoller.Bundle(reward.Bundle, rng)");
            StringAssert.Contains(open, "WorldEventRewardRoller.MergeRows(rolled.Concat(bundleRows))");
            StringAssert.Contains(open, "bundleKeys.Contains(");
            StringAssert.Contains(open, "WorldEventRewardRoller.Roll(reward.Pool, EffectiveRolls(reward.Draws, multiplier), rng)");
        }

        [TestMethod]
        public void Open_PlayerStrings_UseTheCrateName()
        {
            var src = File.ReadAllText(FindFile("Source/ACE.Server/WorldEvents/WorldEventRewardCrate.cs")).Replace("\r\n", "\n");

            StringAssert.Contains(src, "{crate.Name} will not open.");
            StringAssert.Contains(src, "pack space to open the {crate.Name}.");
            StringAssert.Contains(src, "You break open the {crate.Name}.");
            Assert.IsFalse(src.Contains("\"The Event Crate"), "no literal Event Crate left in a player string");
            Assert.IsFalse(src.Contains("open the Event Crate"));
            Assert.IsFalse(src.Contains("break open the Event Crate"));
        }

        // ---- validation ----

        private static WorldEventAxisStore ParseWithBundle(string bundleJson, string extra = "")
        {
            var json = @"{ ""rewards"": [ {
              ""id"": ""t"", ""displayName"": ""T"", ""successCrateWcid"": 1, ""consolationCrateWcid"": 2, ""cacheWcid"": 3,
              ""participantsPerCache"": 8, ""claimWindowSeconds"": 300, ""draws"": 4,
              ""pool"": [ { ""wcid"": 10, ""qty"": 1, ""weight"": 50, ""scale"": ""stack"" }, { ""wcid"": 11, ""qty"": 1, ""weight"": 50, ""scale"": ""stack"" } ]"
                + (bundleJson == null ? "" : @", ""bundle"": " + bundleJson) + extra + @"
            }, {
              ""id"": ""ok"", ""displayName"": ""OK"", ""successCrateWcid"": 1, ""consolationCrateWcid"": 2, ""cacheWcid"": 3,
              ""participantsPerCache"": 8, ""claimWindowSeconds"": 300
            } ] }";

            return WorldEventAxisStore.Parse(null, null, null, json, null);
        }

        [TestMethod]
        public void Parse_ValidBundle_IsKept_WithStackScaleDefault()
        {
            var store = ParseWithBundle(@"[ { ""wcid"": 100, ""qty"": 3 }, { ""wcids"": [5, 6], ""qty"": 1, ""scale"": ""Stack"", ""weight"": 0 }, { ""wcid"": 42635, ""qty"": 1, ""itemMaxLevel"": 4 } ]");

            Assert.IsTrue(store.Rewards.ContainsKey("t"), string.Join(" | ", store.Diagnostics));
            Assert.AreEqual(3, store.Rewards["t"].Bundle.Count);
            Assert.IsTrue(store.Rewards["t"].Bundle.All(e => e.Scale == "stack"));
            Assert.AreEqual(0, store.Diagnostics.Count, string.Join(" | ", store.Diagnostics));
        }

        [TestMethod]
        public void Parse_NoBundle_ProfileLoadsWithEmptyBundle()
        {
            var store = ParseWithBundle(null);

            Assert.IsTrue(store.Rewards.ContainsKey("t"));
            Assert.AreEqual(0, store.Rewards["t"].Bundle.Count);
            Assert.AreEqual(0, store.Rewards["ok"].Bundle.Count);
        }

        [DataTestMethod]
        [DataRow(@"[ { ""wcid"": 100, ""qty"": 1 }, { ""wcid"": 0, ""qty"": 1 } ]", "neither a wcid")]
        [DataRow(@"[ { ""wcid"": 100, ""qty"": 0 } ]", "qty below 1")]
        [DataRow(@"[ { ""wcid"": 100, ""qty"": 1, ""weight"": 5 } ]", "weight")]
        [DataRow(@"[ { ""wcid"": 100, ""qty"": 1, ""scale"": ""bogus"" } ]", "unknown scale")]
        [DataRow(@"[ { ""wcid"": 100, ""qty"": 1, ""scale"": ""chance"" } ]", "chance")]
        [DataRow(@"[ { ""wcid"": 100, ""qty"": 1, ""itemMaxLevel"": 9 } ]", "itemMaxLevel")]
        [DataRow(@"[ { ""wcid"": 100, ""wcids"": [1], ""qty"": 1 } ]", "both wcid and wcids")]
        [DataRow(@"[ { ""wcid"": 1001910, ""qty"": 1, ""scale"": ""bags"", ""bagWcid"": 1001755, ""bagsPerUnit"": 10 } ]", "scale bags in a bundle")]
        [DataRow(@"[ { ""wcid"": 1007000, ""qty"": 1, ""knotItem"": ""fiber"" } ]", "knotItem in a bundle")]
        [DataRow(@"[ null ]", "is null")]
        public void Parse_InvalidBundleEntry_DropsTheWholeProfile(string bundle, string diagnostic)
        {
            var store = ParseWithBundle(bundle);

            Assert.IsFalse(store.Rewards.ContainsKey("t"), "the profile is dropped, not just the entry");
            Assert.IsTrue(store.Rewards.ContainsKey("ok"), "other profiles are unaffected");
            Assert.IsTrue(store.Diagnostics.Any(d => d.Contains("reward 't' bundle entry") && d.Contains(diagnostic) && d.Contains("profile dropped")),
                string.Join(" | ", store.Diagnostics));
        }

        [TestMethod]
        public void Parse_InvalidPoolEntry_StillDropsOnlyThatEntry()
        {
            var json = @"{ ""rewards"": [ { ""id"": ""t"", ""displayName"": ""T"", ""successCrateWcid"": 1, ""consolationCrateWcid"": 2, ""cacheWcid"": 3,
              ""participantsPerCache"": 8, ""claimWindowSeconds"": 300,
              ""pool"": [ { ""wcid"": 10, ""qty"": 1, ""weight"": 50, ""scale"": ""stack"" }, { ""wcid"": 11, ""qty"": 0, ""weight"": 50, ""scale"": ""stack"" } ] } ] }";

            var store = WorldEventAxisStore.Parse(null, null, null, json, null);

            Assert.AreEqual(1, store.Rewards["t"].Pool.Count);
            Assert.IsTrue(store.Diagnostics.Any(d => d.Contains("pool entry 1 has qty below 1, dropped")));
        }

        // ---- a High-shaped crate against room ----

        private static WorldObject Create(uint wcid)
        {
            var stackable = wcid >= 5000;
            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                WeenieType = stackable ? WeenieType.Stackable : WeenieType.Generic,
                PropertiesInt = stackable
                    ? new Dictionary<PropertyInt, int> { { PropertyInt.StackSize, 1 }, { PropertyInt.MaxStackSize, 10 } }
                    : new Dictionary<PropertyInt, int> { { PropertyInt.ItemType, (int)ItemType.Gem } },
            };

            return stackable ? new Stackable(weenie, new ObjectGuid(nextGuid++)) : WorldObjectFactory.CreateWorldObject(weenie, new ObjectGuid(nextGuid++));
        }

        private static Container Pack(int itemCapacity)
        {
            var weenie = new Weenie
            {
                WeenieClassId = 136,
                WeenieType = WeenieType.Container,
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.ItemsCapacity, itemCapacity }, { PropertyInt.ContainersCapacity, 0 } },
            };

            return new Container(weenie, new ObjectGuid(nextGuid++));
        }

        [TestMethod]
        public void HighShapedCrate_OpensAtExactlyEnoughRoom_AndIsRefusedOneSlotShort()
        {
            // 8 bundle entries (one a 25-stack of a max-10 item = 3 objects) + 4 draws of qty 1 = 10 + 4 objects.
            var bundle = new List<RewardPoolEntryDef>
            {
                B(101), B(102), B(103), B(104), B(105), B(106), B(107), B(5001, 25),
            };
            var pool = new List<RewardPoolEntryDef> { Pool(201, 1, 1), Pool(202, 1, 1), Pool(203, 1, 1), Pool(204, 1, 1) };
            var rng = new Random(3);

            var rolled = WorldEventRewardRoller.Roll(pool, WorldEventRewardCrate.EffectiveRolls(4, 1.0), rng);
            rolled.AddRange(WorldEventRewardRoller.Bundle(bundle, rng));

            var objects = new List<WorldObject>();

            foreach (var row in rolled)
            {
                var built = WorldEventRewardCrate.BuildRowObjects(row, Create, null, 100, new Random(1), objects.Count);

                Assert.IsNull(built.Failure);
                objects.AddRange(built.Objects);
            }

            Assert.AreEqual(4 + 7 + 3, objects.Count, "four pool objects, seven single bundle objects, one 25-stack split three ways");

            Assert.IsTrue(Pack(objects.Count).CanAddToInventory(objects), "exactly enough room opens");
            Assert.IsFalse(Pack(objects.Count - 1).CanAddToInventory(objects), "one slot short refuses (the real Open then pays nothing)");
        }

        [TestMethod]
        public void MergeRows_SumsSameItemRows_AndDrawsNoRng()
        {
            var merged = WorldEventRewardRoller.MergeRows(new[] { new RolledReward(9001, 4), new RolledReward(9002, 1), new RolledReward(9001, 4), new RolledReward(9001, 1, 4) });

            Assert.AreEqual("9001:8,9002:1,9001:1", Rows(merged));
        }

        [TestMethod]
        public void PoolAndBundleOfTheSameItem_MergeToOneObject_AndOpenWithExactlyOneFreeSlot()
        {
            var pool = new List<RolledReward> { new RolledReward(5001, 4) };
            var bundle = WorldEventRewardRoller.Bundle(new[] { B(5001, 4) }, new Random(1));
            var rolled = WorldEventRewardRoller.MergeRows(pool.Concat(bundle));

            Assert.AreEqual("5001:8", Rows(rolled));

            var objects = new List<WorldObject>();

            foreach (var row in rolled)
                objects.AddRange(WorldEventRewardCrate.BuildRowObjects(row, Create, null, 100, new Random(1), objects.Count).Objects);

            Assert.AreEqual(1, objects.Count, "8 at max stack 10 is one stack");
            Assert.IsTrue(Pack(1).CanAddToInventory(objects), "exactly one free slot opens");
        }

        private static string FindFile(string rel)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, rel);

                if (File.Exists(candidate))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Fail($"could not find {rel} by walking up from the test assembly");
            return null;
        }
    }
}
