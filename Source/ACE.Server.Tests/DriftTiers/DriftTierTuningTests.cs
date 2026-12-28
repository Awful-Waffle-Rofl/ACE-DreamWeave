using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.DriftTiers;
using ACE.Server.Pinnacles;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The 2026-12-03 Drift Tier tuning round: the per-site boss health override (lint, plan, and the health the spawned creature
    /// actually has after the scaling), the shipped numbers in both tier files, the commanders' Drift-tome-only loot, the renamed
    /// and glowing summon stone, and the Summoning's pedestal windows (a window on a turn-in tier, opened by the retail Raid
    /// Commanders, with the static placements retired).
    /// </summary>
    [TestClass]
    public class DriftTierTuningTests
    {
        private static uint nextGuid = 0x7F6C0000;
        private static uint nextWcid = 996500;

        [ClassInitialize]
        public static void Init(TestContext _) => TestGameTables.EnsureInitialized();

        private static DriftTierDef Shipped(string id)
        {
            var tier = DriftTierStore.ParseFile(id + ".json", PooledLootSourceText.ReadRaw($"Content/drift-tiers/{id}.json"), out var d);

            Assert.IsNotNull(tier, d);
            return tier;
        }

        private static JsonObject GoodSite(int? bossMaxHealth)
        {
            var o = DriftTierTestData.Good();
            var site = o["summonerSites"]!.AsArray()[0]!.AsObject();

            if (bossMaxHealth.HasValue)
                site["bossMaxHealth"] = bossMaxHealth.Value;

            return o;
        }

        private static Creature NewCreature()
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Drifted Raid Commander" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>
                {
                    [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 1000 },
                },
            };

            return new Creature(weenie, new ObjectGuid(nextGuid++));
        }

        // ---- 1. bossMaxHealth: lint and plan ------------------------------------------------------------------------

        [TestMethod]
        public void BossMaxHealth_IsOptional_AndLintedToAPositiveSaneRange()
        {
            Assert.IsNotNull(DriftTierStore.ParseFile("testtier.json", GoodSite(null).ToJsonString(), out var d0), d0);
            Assert.IsNull(DriftTierStore.ParseFile("testtier.json", GoodSite(null).ToJsonString(), out _).SummonerSites[0].BossMaxHealth, "absent = null");

            var ok = DriftTierStore.ParseFile("testtier.json", GoodSite(400000).ToJsonString(), out var d1);
            Assert.IsNotNull(ok, d1);
            Assert.AreEqual(400000, ok.SummonerSites[0].BossMaxHealth);
            Assert.IsNotNull(DriftTierStore.ParseFile("testtier.json", GoodSite(DriftTierStore.MaxBossMaxHealth).ToJsonString(), out var d2), d2);
            Assert.AreEqual(int.MaxValue / 2, DriftTierStore.MaxBossMaxHealth);

            foreach (var bad in new[] { 0, -1, DriftTierStore.MaxBossMaxHealth + 1 })
            {
                Assert.IsNull(DriftTierStore.ParseFile("testtier.json", GoodSite(bad).ToJsonString(), out var r), bad.ToString());
                StringAssert.Contains(r, "bossMaxHealth");
            }
        }

        [TestMethod]
        public void BuildPlan_GivesTheOverrideToTheBossOnly()
        {
            var tier = DriftTierStore.ParseFile("testtier.json", GoodSite(400000).ToJsonString(), out var d);
            Assert.IsNotNull(tier, d);

            var plan = DriftSummonerLogic.BuildPlan(tier, tier.SummonerSites[0]);

            Assert.AreEqual(400000, plan.Spawns.Single(s => s.IsBoss).MaxHealth);
            Assert.IsTrue(plan.Spawns.Where(s => !s.IsBoss).All(s => s.MaxHealth == null), "adds keep their scaled health");

            var plain = DriftTierStore.ParseFile("testtier.json", GoodSite(null).ToJsonString(), out _);
            Assert.IsNull(DriftSummonerLogic.BuildPlan(plain, plain.SummonerSites[0]).Spawns.Single(s => s.IsBoss).MaxHealth);
        }

        // ---- 1. bossMaxHealth: what the spawned creature receives ----------------------------------------------------

        /// <summary>
        /// The runtime path: ScaleToSpawnLevel with a Scale seam that does what PinnacleScaling.Apply does to health (sets it LAST
        /// through WorldEventSpawner.ApplyHealth), then reads the creature's own Health. Fails if the override is not applied, or is
        /// applied before the scaling (the scaling would then overwrite it).
        /// </summary>
        [TestMethod]
        public void SpawnedBoss_HasExactlyTheOverrideHealth_AfterTheScaling_CurrentEqualsMax()
        {
            var original = DriftSummoner.Scale;

            try
            {
                DriftSummoner.Scale = (c, level, tier, mult, o) =>
                {
                    c.Level = PinnacleScaling.TierLevel(tier, level);
                    WorldEventSpawner.ApplyHealth(c, 250000);   // the curve's health, set last, as PinnacleScaling.Apply does
                    return true;
                };

                var tier = DriftTierStore.ParseFile("testtier.json", GoodSite(400000).ToJsonString(), out var d);
                Assert.IsNotNull(tier, d);
                var plan = DriftSummonerLogic.BuildPlan(tier, tier.SummonerSites[0]);

                var boss = NewCreature();
                Assert.IsTrue(DriftSummoner.ScaleToSpawnLevel(boss, plan.Spawns.Single(s => s.IsBoss), tier.ScalingOptions));
                Assert.AreEqual(400000u, boss.Health.MaxValue, "the override, not the curve's 250000");
                Assert.AreEqual(400000u, boss.Health.Current, "current = max");

                var add = NewCreature();
                Assert.IsTrue(DriftSummoner.ScaleToSpawnLevel(add, plan.Spawns.First(s => !s.IsBoss), tier.ScalingOptions));
                Assert.AreEqual(250000u, add.Health.MaxValue, "no override: the scaled health stands");

                var plain = DriftTierStore.ParseFile("testtier.json", GoodSite(null).ToJsonString(), out _);
                var plainBoss = NewCreature();
                DriftSummoner.ScaleToSpawnLevel(plainBoss, DriftSummonerLogic.BuildPlan(plain, plain.SummonerSites[0]).Spawns.Single(s => s.IsBoss), plain.ScalingOptions);
                Assert.AreEqual(250000u, plainBoss.Health.MaxValue, "absent = unchanged behaviour");
            }
            finally
            {
                DriftSummoner.Scale = original;
            }
        }

        [TestMethod]
        public void SpawnedBoss_GetsTheOverride_EvenWhenTheScalingDidNotRun()
        {
            var original = DriftSummoner.Scale;

            try
            {
                DriftSummoner.Scale = (c, level, tier, mult, o) => false;

                var boss = NewCreature();
                boss.Level = 7;
                var spawn = new DriftSummonSpawn(1, 400, PinnacleTier.Boss, true, System.Numerics.Vector2.Zero, maxHealth: 1500000);

                Assert.IsFalse(DriftSummoner.ScaleToSpawnLevel(boss, spawn, new PinnacleScalingOptions()));
                Assert.AreEqual(7, boss.Level, "a scaling that did not run leaves the level as authored");
                Assert.AreEqual(1500000u, boss.Health.MaxValue);
                Assert.AreEqual(1500000u, boss.Health.Current);
            }
            finally
            {
                DriftSummoner.Scale = original;
            }
        }

        // ---- shipped numbers --------------------------------------------------------------------------------------------

        [TestMethod]
        public void ShippedCurator_Is5xRetailHealth()
        {
            // Retail Curator 51992: MaxHealth init 299750 + Endurance 500 / 2 = 300000; 5x = 1,500,000 (owner 2026-12-03).
            Assert.AreEqual(5 * (299750 + 500 / 2), Shipped("curator").SummonerSites.Single().BossMaxHealth);
        }

        [TestMethod]
        public void ShippedSummoning_Commanders400k_Tulmada5x_ArmedLine_StrikeBlock()
        {
            var t = Shipped("summoning");

            Assert.AreEqual(3, t.SummonerSites.Count);
            Assert.IsTrue(t.SummonerSites.All(s => s.BossMaxHealth == 400000), "Drift Commanders ~400k");

            Assert.AreEqual(450.0, t.DefenseDef.KnightUndefendedSeconds, "5x the old 90");
            Assert.AreEqual(150.0, t.DefenseDef.KnightMinDeathSeconds, "5x the old 30");

            Assert.AreEqual("Captain Tulmada has taken the Drifted rituals and means to turn them against the cult. Make for Patriarch's Valley and stand with him when the Drift tears open!",
                t.Announcements.Armed);

            var k = t.DefenseDef.KnightStrike;
            Assert.IsNotNull(k, "the Summoning sets knightStrike");
            Assert.AreEqual((3.0, 5.0, 0.05, 0.01), (k.IntervalSeconds, k.Range, k.DamageFraction, k.BossDamageFraction), "the defaults, written out (5 m = his sword's reach, owner 2026-12-04)");
            Assert.AreEqual((DriftKnightStrikeDef.DefaultIntervalSeconds, DriftKnightStrikeDef.DefaultRange, DriftKnightStrikeDef.DefaultDamageFraction, DriftKnightStrikeDef.DefaultBossDamageFraction),
                (k.IntervalSeconds, k.Range, k.DamageFraction, k.BossDamageFraction));
        }

        // ---- 2. commanders drop only the Drift tome ---------------------------------------------------------------------

        [TestMethod]
        public void Commanders_DropOnlyTheDriftTome_NeverTheRetailOne()
        {
            var retail = new Dictionary<uint, uint> { [1008759] = 40252, [1008760] = 40251, [1008761] = 40253 };

            foreach (var site in Shipped("summoning").SummonerSites)
            {
                var sql = WeenieSql(site.BossWcid);
                var rows = Regex.Matches(sql, $@"\({site.BossWcid}, 9, (\d+), \d+, \d+, \d+, False\)").Select(m => uint.Parse(m.Groups[1].Value)).ToList();

                Assert.AreEqual(1, rows.Count, $"{site.BossWcid}: one Treasure-destination row");
                Assert.IsFalse(Regex.IsMatch(sql, $@"\({site.BossWcid}, \d+, {retail[site.BossWcid]},"), $"{site.BossWcid}: no retail tome {retail[site.BossWcid]} row");
                StringAssert.Contains(sql, $"({site.BossWcid}, 2, 48102, 1, 0, 1, False)", "the wielded item row stays");
            }
        }

        // ---- 3 and 5. the summon stone ----------------------------------------------------------------------------------

        [TestMethod]
        public void SummonStone_IsRenamed_AndCarriesTheOrangeGlowScript()
        {
            var files = Directory.GetFiles(WeenieDir(), "1008750 *.sql");

            Assert.AreEqual(1, files.Length);
            Assert.AreEqual("1008750 Drift Summon Stone.sql", Path.GetFileName(files[0]));

            var sql = File.ReadAllText(files[0]).Replace("\r\n", "\n");

            StringAssert.Contains(sql, "(1008750,  1, 'Drift Summon Stone')");
            Assert.IsFalse(sql.Contains("'Drift Summoner'"), "the old name string is gone");
            Assert.IsTrue(Regex.IsMatch(sql, @"\(1008750,\s*9000,\s*0x33000C32\)"), "PropertyDataId 9000 VisualEffectScript = the large orange glow script");
            Assert.AreEqual(9000, (int)PropertyDataId.VisualEffectScript);
        }

        // ---- 4. the Summoning's pedestal windows ------------------------------------------------------------------------

        [TestMethod]
        public void SummoningSites_OpenOnTheirRetailRaidCommander_AtTheOldStaticPoints()
        {
            var t = Shipped("summoning");
            var expected = new Dictionary<string, (uint Wcid, uint Cell, float X, float Y)>
            {
                ["kazyk-ri"] = (88286, 0x00CB04B0, 212.5f, -262.0f),
                ["minik-ra"] = (88287, 0x00CB0494, 52.5f, -52.0f),
                ["nivinizk"] = (88288, 0x00CB04CC, 342.5f, -62.0f),
            };

            Assert.IsFalse(t.IsSummonerOnly, "a window on a tier with a turn-in and a defense loads");

            foreach (var site in t.SummonerSites)
            {
                var w = site.Window;
                var e = expected[site.SiteId];

                Assert.IsNotNull(w, site.SiteId);
                Assert.AreEqual(e.Wcid, w.OpenOnDeathOfWcid, site.SiteId);
                Assert.AreEqual(300, w.OpenSeconds);
                Assert.AreEqual(0, w.HoldEvents.Count, "nothing retail is held");
                Assert.AreEqual(0, w.HoldSignals.Count);

                foreach (var p in new[] { w.EggPosition, w.PedestalPosition })
                {
                    Assert.AreEqual(e.Cell, p.Cell, site.SiteId);
                    Assert.AreEqual((e.X, e.Y), (p.X, p.Y), "the egg stands on its pedestal, at the old static point");
                    Assert.AreEqual((0.901303f, 0.433189f), (p.QW, p.QZ));
                    Assert.IsTrue((p.Cell & 0xFFFF) >= 0x100, "an EnvCell: PositionFor uses the authored cell as-is");
                }

                Assert.AreEqual(24.01f, w.PedestalPosition.Z);
                Assert.AreEqual(24.91f, w.EggPosition.Z);
                Assert.AreEqual(site.Position.Cell >> 16, w.EggPosition.Cell >> 16);
            }
        }

        [TestMethod]
        public void ARetailRaidCommanderDeath_OpensOnlyItsOwnPyramidsWindow_AndTheHookWatchesAllThree()
        {
            var store = DriftTierStore.Parse(new[] { ("summoning.json", PooledLootSourceText.ReadRaw("Content/drift-tiers/summoning.json")) });
            Assert.AreEqual(1, store.Tiers.Count, string.Join("; ", store.Diagnostics));

            var summoner = new DriftSummoner(new DriftSummonerEnvironment { EventLock = new DriftTierEventLock(), SignalHold = new DriftSignalHold() });
            var anchor = new object();

            var opened = summoner.OnRetailDeath(store, 88287, 0x00CB0494, 0, anchor);

            Assert.AreEqual(1, opened.Count);
            Assert.AreEqual(("summoning", "minik-ra"), (opened[0].TierId, opened[0].SiteId));
            Assert.AreEqual(52.5f, opened[0].EggPosition.X);
            Assert.AreEqual(DriftWindowState.Open, summoner.WindowStateOf("summoning", "minik-ra"));
            Assert.AreEqual(DriftWindowState.Closed, summoner.WindowStateOf("summoning", "kazyk-ri"));
            Assert.AreEqual(DriftWindowState.Closed, summoner.WindowStateOf("summoning", "nivinizk"));

            Assert.AreEqual(0, summoner.OnRetailDeath(store, 1008760, 0x00CB0494, 0, anchor).Count, "the Drifted commander's death opens nothing");
            Assert.AreEqual(0, summoner.OnRetailDeath(store, 88286, 0x01CB0100, 0, anchor).Count, "another landblock opens nothing");

            try
            {
                DriftSummoner.RebuildWatches(store);

                foreach (var wcid in new uint[] { 88286, 88287, 88288 })
                    Assert.IsTrue(DriftSummoner.Watches(wcid), $"Creature.Die's hook watches {wcid}");
            }
            finally
            {
                DriftSummoner.RebuildWatches(DriftTierStore.Empty);
            }
        }

        [TestMethod]
        public void TheStaticSummonerPlacements_AreRetired_ByADeleteOnlyMigration()
        {
            var root = Path.GetDirectoryName(WeenieDir().TrimEnd(Path.DirectorySeparatorChar))!;   // Content/sql
            var content = Path.GetDirectoryName(root)!;                                               // Content

            Assert.IsFalse(File.Exists(Path.Combine(content, "placements", "drift_summoning_summoners.sql")), "the placement unit is deleted");

            var migration = File.ReadAllText(Path.Combine(content, "migrations", "2026-12-03_retire_drift_summoning_summoners.sql")).Replace("\r\n", "\n");
            var code = Regex.Replace(migration, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);

            StringAssert.Contains(migration, "-- @owns: guid:0:0x700CBFFA-0x700CBFFF\n");
            StringAssert.Contains(migration, "-- @owner: drift-tier-summoning\n");
            StringAssert.Contains(code, "DELETE FROM `landblock_instance` WHERE `guid` IN (0x700CBFFA, 0x700CBFFB, 0x700CBFFC, 0x700CBFFD, 0x700CBFFE, 0x700CBFFF)");
            Assert.IsFalse(Regex.IsMatch(code, @"\bINSERT\b", RegexOptions.IgnoreCase), "delete-only");

            var registry = File.ReadAllText(Path.Combine(content, "wcid-registry.d", "guid-0x700CBFFA-r0.tsv")).Split('\t');
            Assert.AreEqual("retired", registry[6], "the freed guid row is retired, never reissued");

            // No placement unit still puts the egg or the pedestal into the world as a static row.
            foreach (var dir in new[] { "placements", "realms", "outdoor", "dungeons" }.Select(d => Path.Combine(content, d)).Where(Directory.Exists))
                foreach (var f in Directory.GetFiles(dir, "*.sql", SearchOption.AllDirectories))
                    Assert.IsFalse(Regex.IsMatch(File.ReadAllText(f), @"\(0x[0-9A-Fa-f]{8},\s*100875[01],"), $"{f} still places the summon stone or its pedestal");
        }

        // ---- helpers ----------------------------------------------------------------------------------------------------

        private static string WeenieDir()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "Content", "sql", "weenies");

                if (Directory.Exists(candidate))
                    return candidate;
            }

            Assert.Fail($"Could not find Content/sql/weenies by walking up from {AppContext.BaseDirectory}");
            return null;
        }

        private static string WeenieSql(uint wcid)
        {
            var files = Directory.GetFiles(WeenieDir(), wcid + " *.sql");

            Assert.AreEqual(1, files.Length, $"exactly one weenie file for wcid {wcid}");
            return File.ReadAllText(files[0]).Replace("\r\n", "\n");
        }
    }
}
