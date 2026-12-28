using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.DriftTiers;
using ACE.Server.Pinnacles;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.ThreadDungeons.Defs;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The optional site fields addPositions (one fixed point per add) and bossDisplayLevel (the level the boss shows).
    ///
    /// Census of post-spawn Creature.Level readers (re-grepped for Task 3; the full list is in task-3-report.md). None of them
    /// can tell 500 from 800 for a Drift summoned set: kill XP and luminance read XpOverride / LuminanceAward only; rare
    /// eligibility is pinned below (a level of 100 or more is always eligible); the level gate reads the player's level;
    /// ReflectEffect needs an authored MonsterCombatEffects string.
    /// </summary>
    [TestClass]
    public class DriftSummonerSiteFieldTests
    {
        private static uint nextGuid = 0x7F6C0000;
        private static uint nextWcid = 996500;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();
        }

        private static JsonObject Site(JsonObject root) => root["summonerSites"].AsArray()[0].AsObject();

        private static JsonObject Point(uint cell, double x) => new JsonObject { ["cell"] = cell, ["x"] = x, ["y"] = 2, ["z"] = 3 };

        private static JsonObject SiteAt(uint cell)
        {
            var o = DriftTierTestData.Good();
            var s = Site(o);
            s["position"] = Point(cell, 1);
            s["bossLevel"] = 500;
            s["addCount"] = 4;
            s["addLevel"] = 475;
            return o;
        }

        private static string Rejected(JsonObject o)
        {
            Assert.IsNull(DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out var d));
            return d;
        }

        private static DriftTierSummonerSiteDef CuratorLike(bool positions)
        {
            var site = new DriftTierSummonerSiteDef
            {
                SiteId = "c",
                Position = new DungeonSpawnPointDef { Cell = 0x59540141, X = 1, Y = 2, Z = 3 },
                BossWcid = 1, BossLevel = 500, BossDisplayLevel = 800, AddWcid = 2, AddCount = 4, AddLevel = 475,
                TetherRadius = 30, TtlSeconds = 900, RearmSeconds = 300,
            };

            if (positions)
                site.AddPositions = Enumerable.Range(0, 4).Select(i => new DungeonSpawnPointDef { Cell = 0x59540141, X = 10 + i, Y = 20 + i, Z = 3 }).ToList();

            return site;
        }

        private static DriftSummonPlan PlanOf(DriftTierSummonerSiteDef site) => DriftSummonerLogic.BuildPlan(new DriftTierDef { Id = "t", MinPlayerTargetLevel = 250 }, site);

        private static Creature NewCreature()
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Curator" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>
                {
                    [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 1000 },
                },
            };

            return new Creature(weenie, new ObjectGuid(nextGuid++));
        }

        [TestMethod]
        public void AddPositions_CountMustEqualAddCount()
        {
            var o = SiteAt(0x59540141);
            Site(o)["addPositions"] = new JsonArray(Point(0x59540141, 1), Point(0x59540141, 2), Point(0x59540141, 3));

            StringAssert.Contains(Rejected(o), "summonerSites[0].addPositions");

            var ok = SiteAt(0x59540141);
            Site(ok)["addPositions"] = new JsonArray(Enumerable.Range(0, 4).Select(i => (JsonNode)Point(0x59540141, i)).ToArray());
            var tier = DriftTierStore.ParseFile("testtier.json", ok.ToJsonString(), out var d);
            Assert.IsNotNull(tier, d);
            Assert.AreEqual(4, tier.SummonerSites[0].AddPositions.Count);
        }

        [TestMethod]
        public void AddPositions_OutsideTheSiteLandblock()
        {
            var o = SiteAt(0x59540141);
            Site(o)["addPositions"] = new JsonArray(Point(0x59540141, 1), Point(0x59540141, 2), Point(0x59540141, 3), Point(0x59550141, 4));

            StringAssert.Contains(Rejected(o), "summonerSites[0].addPositions");

            var zero = SiteAt(0x59540141);
            Site(zero)["addPositions"] = new JsonArray(Point(0x59540141, 1), Point(0x59540141, 2), Point(0x59540141, 3), Point(0, 4));
            StringAssert.Contains(Rejected(zero), "summonerSites[0].addPositions");
        }

        [TestMethod]
        public void BossDisplayLevel_BelowBossLevel_OrAbove1000()
        {
            foreach (var bad in new[] { 499, 1001 })
            {
                var o = SiteAt(0x59540141);
                Site(o)["bossDisplayLevel"] = bad;
                StringAssert.Contains(Rejected(o), "summonerSites[0].bossDisplayLevel", $"{bad}");
            }

            foreach (var good in new[] { 500, 800, 1000 })
            {
                var o = SiteAt(0x59540141);
                Site(o)["bossDisplayLevel"] = good;
                var tier = DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out var d);
                Assert.IsNotNull(tier, d);
                Assert.AreEqual(good, tier.SummonerSites[0].BossDisplayLevel);
            }

            var absent = DriftTierStore.ParseFile("testtier.json", SiteAt(0x59540141).ToJsonString(), out var d0);
            Assert.IsNotNull(absent, d0);
            Assert.IsNull(absent.SummonerSites[0].BossDisplayLevel);
            Assert.IsNull(absent.SummonerSites[0].AddPositions);
        }

        [TestMethod]
        public void BuildPlan_AddIStandsAtPointI()
        {
            var site = CuratorLike(true);
            var plan = PlanOf(site);

            Assert.AreEqual(5, plan.Spawns.Count);

            for (var i = 0; i < 4; i++)
            {
                Assert.AreSame(site.AddPositions[i], plan.Spawns[i + 1].FixedPosition);
                Assert.AreEqual(Vector2.Zero, plan.Spawns[i + 1].Offset);
            }

            Assert.IsNull(plan.Spawns[0].FixedPosition, "the boss stands at the site position");
        }

        [TestMethod]
        public void BuildPlan_NoAddPositions_KeepsTheRing()
        {
            // Golden: origin/master's BuildPlan, offset = (2.5 cos(2 pi i / n), 2.5 sin(2 pi i / n)), n = 4, as float literals.
            var plan = PlanOf(CuratorLike(false));
            var golden = new[] { new Vector2(2.5f, 0f), new Vector2(0f, 2.5f), new Vector2(-2.5f, 0f), new Vector2(0f, -2.5f) };

            for (var i = 0; i < 4; i++)
            {
                var o = plan.Spawns[i + 1].Offset;
                Assert.AreEqual(golden[i].X, o.X, 1e-5, $"add {i} x");
                Assert.AreEqual(golden[i].Y, o.Y, 1e-5, $"add {i} y");
                Assert.IsNull(plan.Spawns[i + 1].FixedPosition);
            }

            // n = 3 pins the non-axis angles: 2.5 cos(120 deg) = -1.25, 2.5 sin(120 deg) = 2.1650636.
            var three = CuratorLike(false);
            three.AddCount = 3;
            var o1 = PlanOf(three).Spawns[2].Offset;
            Assert.AreEqual(-1.25f, o1.X, 1e-5);
            Assert.AreEqual(2.1650636f, o1.Y, 1e-5);
        }

        [TestMethod]
        public void BuildPlan_ShownLevel()
        {
            var plan = PlanOf(CuratorLike(true));

            Assert.AreEqual(500, plan.Spawns[0].Level);
            Assert.AreEqual(800, plan.Spawns[0].DisplayLevel);

            foreach (var add in plan.Spawns.Skip(1))
            {
                Assert.AreEqual(475, add.Level);
                Assert.AreEqual(475, add.DisplayLevel);
            }

            var noDisplay = CuratorLike(false);
            noDisplay.BossDisplayLevel = null;
            Assert.AreEqual(500, PlanOf(noDisplay).Spawns[0].DisplayLevel, "absent = the boss level");
        }

        [TestMethod]
        public void ScaleToSpawnLevel_ScalesAt500_Shows800()
        {
            var original = DriftSummoner.Scale;
            var calls = new List<(int Level, PinnacleTier Tier)>();

            try
            {
                DriftSummoner.Scale = (c, level, tier, mult, o) => { calls.Add((level, tier)); c.Level = PinnacleScaling.TierLevel(tier, level); return true; };

                var boss = NewCreature();
                Assert.IsTrue(DriftSummoner.ScaleToSpawnLevel(boss, PlanOf(CuratorLike(true)).Spawns[0], new PinnacleScalingOptions()));

                CollectionAssert.AreEqual(new[] { (500, PinnacleTier.Boss) }, calls, "stats scale at bossLevel");
                Assert.AreEqual(800, boss.Level);
            }
            finally
            {
                DriftSummoner.Scale = original;
            }
        }

        [TestMethod]
        public void LevelsToWarm_UsesBossLevel_NotTheShownLevel()
        {
            CollectionAssert.AreEqual(new[] { 475, 500 },
                DriftSummoner.LevelsToWarmOf(new[] { new DriftTierDef { Id = "t", SummonerSites = new List<DriftTierSummonerSiteDef> { CuratorLike(true) } } }).ToList());
        }

        [TestMethod]
        public void ShownLevel_DoesNotChangeRareEligibility()
        {
            foreach (var killer in new[] { 250, 500, 799, 1000 })
            {
                var k = killer;
                Assert.AreEqual(
                    Creature.ResolveCanGenerateRare(false, 500, true, true, false, () => k),
                    Creature.ResolveCanGenerateRare(false, 800, true, true, false, () => k),
                    $"killer level {killer}");
            }
        }

        [TestMethod]
        public void FixedPointAdd_NeverFallsBackToTheSiteCentre()
        {
            var fixedPlan = PlanOf(CuratorLike(true));
            var ringPlan = PlanOf(CuratorLike(false));

            Assert.IsFalse(DriftSummoner.UsesSiteCentreFallback(fixedPlan.Spawns[0]), "boss (zero offset)");

            foreach (var add in fixedPlan.Spawns.Skip(1))
                Assert.IsFalse(DriftSummoner.UsesSiteCentreFallback(add), "fixed-point add");

            foreach (var add in ringPlan.Spawns.Skip(1))
                Assert.IsTrue(DriftSummoner.UsesSiteCentreFallback(add), "ring add keeps its centre retry");

            // A fixed add whose Offset is non-zero must still not fall back: only FixedPosition decides it.
            var odd = new DriftSummonSpawn(2, 475, PinnacleTier.Elite, false, new Vector2(1, 1), null, new DungeonSpawnPointDef { Cell = 0x59540141 });
            Assert.IsFalse(DriftSummoner.UsesSiteCentreFallback(odd));
        }

        [TestMethod]
        public void BuildPlan_ShortAddPositions_FailsLoudly()
        {
            var site = CuratorLike(true);
            site.AddPositions.RemoveAt(3);

            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PlanOf(site));
        }

        [TestMethod]
        public void PositionFor_FixedIndoorPoint_KeepsCellCoordsAndRotation()
        {
            var p = new DungeonSpawnPointDef { Cell = 1498677571, X = 12.5f, Y = -3.25f, Z = 6f, QW = 0.999954f, QZ = -0.009576f };

            var pos = DriftSummoner.PositionFor(p, Vector2.Zero, 7u);

            Assert.AreEqual(1498677571u, pos.Cell);
            Assert.AreEqual(12.5f, pos.PositionX);
            Assert.AreEqual(-3.25f, pos.PositionY);
            Assert.AreEqual(6f, pos.PositionZ);
            Assert.AreEqual(0.999954f, pos.RotationW);
            Assert.AreEqual(-0.009576f, pos.RotationZ);
            Assert.AreEqual(0f, pos.RotationX);
            Assert.AreEqual(0f, pos.RotationY);
        }
    }
}
