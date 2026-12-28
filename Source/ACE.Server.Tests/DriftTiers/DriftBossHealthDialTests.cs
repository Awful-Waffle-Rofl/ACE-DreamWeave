using System;
using System.Collections.Generic;
using System.Linq;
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
    /// The boss health dial (drift_tier_&lt;tier&gt;_boss_health_mult): DriftSummoner.PlanFor reads it through the environment's
    /// Dials seam and puts it on the boss alone; ScaleToSpawnLevel ends the boss at (bossMaxHealth ?? scaled max) x dial, clamped,
    /// current = max; the defense's PrepareCreature applies it to a finale boss and never to trash or escorts. Each case reads
    /// the health the spawned creature actually has after a Scale seam that sets health last, as PinnacleScaling.Apply does.
    /// </summary>
    [TestClass]
    public class DriftBossHealthDialTests
    {
        private static uint nextGuid = 0x7F6E0000;
        private static uint nextWcid = 996700;

        [ClassInitialize]
        public static void Init(TestContext _) => TestGameTables.EnsureInitialized();

        private static Creature NewCreature()
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Drift Boss" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>
                {
                    [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 1000 },
                },
            };

            return new Creature(weenie, new ObjectGuid(nextGuid++));
        }

        private static DriftTierDef Shipped(string id)
        {
            var tier = DriftTierStore.ParseFile(id + ".json", PooledLootSourceText.ReadRaw($"Content/drift-tiers/{id}.json"), out var d);

            Assert.IsNotNull(tier, d);
            return tier;
        }

        private static DriftSummoner SummonerWith(double bossMult)
            => new DriftSummoner(new DriftSummonerEnvironment { Dials = _ => DriftTierDials.Defaults with { BossHealthMult = bossMult } });

        /// <summary>Runs ScaleToSpawnLevel for every spawn of the plan under a Scale seam that sets 250000 health last.</summary>
        private static List<Creature> SpawnAll(DriftSummonPlan plan, DriftTierDef tier)
        {
            var original = DriftSummoner.Scale;

            try
            {
                DriftSummoner.Scale = (c, level, t, mult, o) =>
                {
                    c.Level = PinnacleScaling.TierLevel(t, level);
                    WorldEventSpawner.ApplyHealth(c, 250000);
                    return true;
                };

                return plan.Spawns.Select(s =>
                {
                    var c = NewCreature();
                    DriftSummoner.ScaleToSpawnLevel(c, s, tier.ScalingOptions);
                    return c;
                }).ToList();
            }
            finally
            {
                DriftSummoner.Scale = original;
            }
        }

        [TestMethod]
        public void Curator_1_5M_times_2_spawns_at_3M_current_equals_max_and_the_turrets_are_untouched()
        {
            var tier = Shipped("curator");
            var plan = SummonerWith(2.0).PlanFor(new DriftSummonerSiteMatch(tier, tier.SummonerSites[0], 0));
            var set = SpawnAll(plan, tier);

            Assert.AreEqual(2.0, plan.Spawns[0].HealthMultiplier);
            Assert.IsTrue(plan.Spawns.Skip(1).All(s => s.HealthMultiplier == 1.0), "the dial is on the boss alone");
            Assert.AreEqual(3_000_000u, set[0].Health.MaxValue);
            Assert.AreEqual(3_000_000u, set[0].Health.Current);
            Assert.IsTrue(set.Skip(1).All(c => c.Health.MaxValue == 250000u), "every add keeps its scaled health");
        }

        [TestMethod]
        public void Commander_400k_times_half_spawns_at_200k()
        {
            var tier = Shipped("summoning");
            var plan = SummonerWith(0.5).PlanFor(new DriftSummonerSiteMatch(tier, tier.SummonerSites[0], 0));
            var set = SpawnAll(plan, tier);

            Assert.AreEqual(200_000u, set[0].Health.MaxValue);
            Assert.AreEqual(200_000u, set[0].Health.Current);
            Assert.IsTrue(set.Skip(1).All(c => c.Health.MaxValue == 250000u));
        }

        [TestMethod]
        public void A_boss_without_bossMaxHealth_scales_its_scaled_health_and_the_default_dial_changes_nothing()
        {
            var tier = Shipped("summoning");
            var site = tier.SummonerSites[0];
            var saved = site.BossMaxHealth;

            try
            {
                site.BossMaxHealth = null;

                Assert.AreEqual(500_000u, SpawnAll(SummonerWith(2.0).PlanFor(new DriftSummonerSiteMatch(tier, site, 0)), tier)[0].Health.MaxValue);
                Assert.AreEqual(250_000u, SpawnAll(SummonerWith(1.0).PlanFor(new DriftSummonerSiteMatch(tier, site, 0)), tier)[0].Health.MaxValue);
            }
            finally
            {
                site.BossMaxHealth = saved;
            }

            Assert.AreEqual(400_000u, SpawnAll(SummonerWith(1.0).PlanFor(new DriftSummonerSiteMatch(tier, site, 0)), tier)[0].Health.MaxValue, "dial 1: bossMaxHealth exactly");
        }

        [TestMethod]
        public void The_target_is_clamped_to_MaxBossMaxHealth()
        {
            var spawn = new DriftSummonSpawn(1, 500, PinnacleTier.Boss, true, System.Numerics.Vector2.Zero, maxHealth: DriftTierStore.MaxBossMaxHealth, healthMultiplier: 10.0);

            Assert.AreEqual(DriftTierStore.MaxBossMaxHealth, DriftSummoner.TargetMaxHealth(spawn, 1000));
            Assert.AreEqual(1500, DriftSummoner.TargetMaxHealth(new DriftSummonSpawn(1, 500, PinnacleTier.Boss, true, System.Numerics.Vector2.Zero, healthMultiplier: 1.5), 1000));
            Assert.IsNull(DriftSummoner.TargetMaxHealth(new DriftSummonSpawn(1, 500, PinnacleTier.Boss, true, System.Numerics.Vector2.Zero), 1000), "no override, dial 1: leave the scaling's health");
        }

        [TestMethod]
        public void A_throwing_dials_seam_reads_the_defaults()
        {
            var tier = Shipped("curator");
            var s = new DriftSummoner(new DriftSummonerEnvironment { Dials = _ => throw new InvalidOperationException("store down") });

            Assert.AreEqual(1.0, s.PlanFor(new DriftSummonerSiteMatch(tier, tier.SummonerSites[0], 0)).Spawns[0].HealthMultiplier);
        }

        [TestMethod]
        public void Defense_finale_boss_is_scaled_by_the_dial_and_trash_and_escorts_never_are()
        {
            var saved = DriftDefenseRunner.Scale;
            var keys = DriftTierTunables.KeysFor("summoning");

            try
            {
                DriftDefenseRunner.Scale = (c, level, t, mult, o) =>
                {
                    WorldEventSpawner.ApplyHealth(c, 100000);
                    return true;
                };

                var boss = NewCreature();
                DriftDefenseRunner.PrepareCreature(boss, 250, new DriftPlannedSpawn(0, boss.WeenieClassId, 500, false, DriftSpawnKind.Boss), new PinnacleScalingOptions(), keys, 2.0);

                var escort = NewCreature();
                DriftDefenseRunner.PrepareCreature(escort, 250, new DriftPlannedSpawn(0, escort.WeenieClassId, 450, false, DriftSpawnKind.Escort), new PinnacleScalingOptions(), keys, 2.0);

                var trash = NewCreature();
                DriftDefenseRunner.PrepareCreature(trash, 250, new DriftPlannedSpawn(0, trash.WeenieClassId, 380, true, DriftSpawnKind.Trash), new PinnacleScalingOptions(), keys, 2.0);

                Assert.AreEqual(200_000u, boss.Health.MaxValue, "finale boss: scaled 100000 x 2");
                Assert.AreEqual(200_000u, boss.Health.Current, "current = max");
                Assert.AreEqual(100_000u, escort.Health.MaxValue, "an escort is never scaled by the boss dial");
                Assert.AreEqual(100_000u, trash.Health.MaxValue, "trash is never scaled by the boss dial");
            }
            finally
            {
                DriftDefenseRunner.Scale = saved;
            }
        }

        [TestMethod]
        public void Live_wiring_HandleUse_plans_through_PlanFor_and_the_defense_reads_the_dial_for_bosses()
        {
            var summoner = PooledLootSourceText.Read("Source/ACE.Server/DriftTiers/DriftSummoner.cs");
            var use = PooledLootSourceText.MethodBody(summoner, "private static void HandleUse(WorldObject summoner, Player player)");

            StringAssert.Contains(use, "var plan = Live.PlanFor(match);");
            Assert.IsFalse(use.Contains("BuildPlan(", StringComparison.Ordinal), "HandleUse never plans without the dial");
            StringAssert.Contains(summoner, "Dials = DriftTierTunables.Read,", "the live environment reads the live dials");

            var runner = PooledLootSourceText.Read("Source/ACE.Server/DriftTiers/DriftDefenseRunner.cs");

            StringAssert.Contains(runner, "PrepareCreature(c, s.Tier.MinPlayerTargetLevel, spawn, s.Tier.ScalingOptions, s.DialKeys, spawn.Kind == DriftSpawnKind.Boss ? DriftTierTunables.BossHealthMult(s.DialKeys) : 1.0);");
        }
    }
}
