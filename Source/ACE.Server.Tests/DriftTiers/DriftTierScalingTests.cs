using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum.Properties;
using ACE.Server.DriftTiers;
using ACE.Server.Pinnacles;
using ACE.Server.Tests.Pinnacles;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.ThreadDungeons;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// Owner ruling 2026-12-01 (WP9 power pass, levers L1, L3, L4), Drift Tiers only: above 275 the standard comes from the
    /// Threads level curve, Elites raise their attributes, bosses take a band-ratio dial; all three from the tier JSON's
    /// "scaling" block with defaults in code. Pinnacles pass no options and are pinned unchanged by PinnacleScalingGoldenTests.
    /// </summary>
    [TestClass]
    public class DriftTierScalingTests
    {
        private static readonly (double Low, double High, long Top) Dials = (DungeonHealthCurve.DefaultAnchorLow, DungeonHealthCurve.DefaultAnchorHigh, DungeonHealthCurve.DefaultTopLevel);

        private static PinnacleScalingOptions On(bool curve = true, bool attrs = true, double off = 1.0, double def = 1.0)
            => new PinnacleScalingOptions { ThreadsCurveAboveBandEdge = curve, EliteRaiseAttributes = attrs, BossOffenseBandRatio = off, BossDefenseBandRatio = def };

        // ---- L1: standard selection ----

        [TestMethod]
        public void UsesThreadsCurve_OnlyWithTheOption_AndOnlyAbove275()
        {
            for (var level = -1; level <= 1000; level++)
                Assert.IsFalse(PinnacleScaling.UsesThreadsCurve(level, null), $"null options (every Pinnacle) never at {level}");

            Assert.AreEqual(275, PinnacleScaling.BandHighEdge);
            Assert.IsFalse(PinnacleScaling.UsesThreadsCurve(275, On()));
            Assert.IsTrue(PinnacleScaling.UsesThreadsCurve(276, On()));
            Assert.IsTrue(PinnacleScaling.UsesThreadsCurve(500, On()));
            Assert.IsFalse(PinnacleScaling.UsesThreadsCurve(500, On(curve: false)), "the dial off");
        }

        [TestMethod]
        public void SelectStandard_NullOptions_IsTheBandStandard_AndNeverAsksTheCurve()
        {
            var band = DungeonBandStandard.ForTest(null, 220, 500);
            var asked = 0;

            foreach (var level in new[] { 100, 275, 276, 400, 450, 500 })
                Assert.AreSame(band, PinnacleScaling.SelectStandard(level, null, band, l => { asked++; return DungeonBandStandard.ForTest(null, 9999, 9999); }));

            Assert.AreEqual(0, asked);
        }

        [TestMethod]
        public void SelectStandard_DriftAbove275_IsTheCurve_FallingBackToTheBandWhenTheCurveHasNothing()
        {
            var band = DungeonBandStandard.ForTest(null, 220, 500);
            var curve = DungeonBandStandard.ForTest(null, 1480, 621);
            var askedFor = new List<int>();

            Assert.AreSame(curve, PinnacleScaling.SelectStandard(400, On(), band, l => { askedFor.Add(l); return curve; }));
            CollectionAssert.AreEqual(new[] { 400 }, askedFor, "asked once, at the knot level");

            Assert.AreSame(band, PinnacleScaling.SelectStandard(275, On(), band, l => curve), "at 275 the Pinnacle band");
            Assert.AreSame(band, PinnacleScaling.SelectStandard(450, On(), band, l => DungeonBandStandard.Empty), "an empty curve keeps the band");
            Assert.AreSame(band, PinnacleScaling.SelectStandard(450, On(), band, l => null), "a curve that could not be built keeps the band");
            Assert.AreSame(band, PinnacleScaling.SelectStandard(450, On(curve: false), band, l => curve), "dial off");
        }

        [TestMethod]
        public void Apply_SelectsTheStandardBeforeAnyWrite_WithTheLiveCurveReader()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/Pinnacles/PinnacleScaling.cs");
            var apply = PooledLootSourceText.MethodBody(src, "public static bool Apply(Creature creature, int knotLevel, PinnacleTier tier, double healthMultiplier = 1.0, PinnacleScalingOptions options = null)");

            Assert.IsTrue(Regex.IsMatch(apply,
                @"var\s+\(bandStandard,\s*median\)\s*=\s*BandFor\(knotLevel\);\s*var\s+standard\s*=\s*SelectStandard\(knotLevel,\s*options,\s*bandStandard,\s*ThreadsCurveStandardFor\);\s*var\s+authoredLevel\s*=\s*creature\.Level\s*\?\?\s*0;\s*var\s+notes\s*=\s*ApplyScaled\(creature,\s*knotLevel,\s*tier,\s*standard,\s*median,\s*PinnacleTunables\.HealthCurveDials\(\),\s*healthMultiplier,\s*options,\s*CeilingsFor\(options,\s*LiveThreadsCeilings\)\);"),
                "band, then the selection, then every write through ApplyScaled");

            var curve = PooledLootSourceText.MethodBody(src, "private static DungeonBandStandard ThreadsCurveStandardFor(int knotLevel)");
            StringAssert.Contains(curve, "DungeonPopulationBuilder.ThreadsStandardAt(knotLevel, limits, tables, ThreadDungeonSpawner.LiveLevelOf, ThreadDungeonSpawner.LiveProfileOf, planMemo)",
                "the solo Threads run's own derivation, over the inputs ThreadBaseline.Live uses");
            StringAssert.Contains(curve, "ThreadDungeonSpawner.ReadLimits(GroupScaling.Solo)");
            StringAssert.Contains(curve, "lock (MemoGate)");

            var warm = PooledLootSourceText.MethodBody(src, "public static void Warm(int knotLevel, PinnacleScalingOptions options = null)");
            Assert.IsTrue(Regex.IsMatch(warm, @"BandFor\(knotLevel\);\s*if\s*\(UsesThreadsCurve\(knotLevel,\s*options\)\)\s*ThreadsCurveStandardFor\(knotLevel\);"), "warm builds the curve too");
        }

        // ---- L3: Elite attributes ----

        [TestMethod]
        public void Elite_WithTheDial_RaisesAttributesToTheStandard_UpwardOnly()
        {
            var on = PinnacleScalingGoldenFixture.Creature();
            var off = PinnacleScalingGoldenFixture.Creature();

            PinnacleScaling.ApplyScaled(on, 200, PinnacleTier.Elite, PinnacleScalingGoldenFixture.Standard200(), 900, Dials, 1.0, On());
            PinnacleScaling.ApplyScaled(off, 200, PinnacleTier.Elite, PinnacleScalingGoldenFixture.Standard200(), 900, Dials, 1.0, On(attrs: false));

            foreach (var a in new[] { PropertyAttribute.Strength, PropertyAttribute.Endurance, PropertyAttribute.Quickness, PropertyAttribute.Coordination, PropertyAttribute.Focus, PropertyAttribute.Self })
                Assert.AreEqual(200u, on.Attributes[a].Base, $"{a} raised to the median 200");

            Assert.AreEqual(180u, off.Attributes[PropertyAttribute.Strength].Base, "dial off: authored");
            Assert.AreEqual(1651u, on.Health.MaxValue, "health is still the tier's SET, after the Endurance raise");

            var high = PinnacleScalingGoldenFixture.Creature();
            high.Attributes[PropertyAttribute.Strength].StartingValue = 900;
            PinnacleScaling.ApplyScaled(high, 200, PinnacleTier.Elite, PinnacleScalingGoldenFixture.Standard200(), 900, Dials, 1.0, On());
            Assert.AreEqual(900u, high.Attributes[PropertyAttribute.Strength].Base, "never lowered");
        }

        [TestMethod]
        public void Boss_IgnoresTheEliteDial_AndRatiosOfOne_MatchThePinnacleGolden()
        {
            var drift = PinnacleScalingGoldenFixture.Creature();
            var pinnacle = PinnacleScalingGoldenFixture.Creature();

            PinnacleScaling.ApplyScaled(drift, 200, PinnacleTier.Boss, PinnacleScalingGoldenFixture.Standard200(), 900, Dials, 1.0, On());
            PinnacleScaling.ApplyScaled(pinnacle, 200, PinnacleTier.Boss, PinnacleScalingGoldenFixture.Standard200(), 900, Dials, 1.0, null);

            Assert.AreEqual(PinnacleScalingGoldenFixture.Snapshot(pinnacle), PinnacleScalingGoldenFixture.Snapshot(drift));
        }

        // ---- L4: boss band ratios ----

        [TestMethod]
        public void Boss_OffenseAndDefenseRatios_ScaleTheirOwnHalves()
        {
            var c = PinnacleScalingGoldenFixture.Creature();

            PinnacleScaling.ApplyScaled(c, 200, PinnacleTier.Boss, PinnacleScalingGoldenFixture.Standard200(), 900, Dials, 1.0, On(off: 1.2, def: 0.9));

            Assert.AreEqual(240u, c.Attributes[PropertyAttribute.Strength].StartingValue, "offense attribute 200 x 1.2");
            Assert.AreEqual(180u, c.Attributes[PropertyAttribute.Quickness].StartingValue, "defense attribute 200 x 0.9");
            Assert.AreEqual(336u, c.GetCreatureSkill(ACE.Entity.Enum.Skill.HeavyWeapons, false).InitLevel, "attack 280 x 1.2");
            Assert.AreEqual(270u, c.GetCreatureSkill(ACE.Entity.Enum.Skill.MeleeDefense, false).InitLevel, "defense 300 x 0.9");
            Assert.AreEqual(96, c.Biota.PropertiesBodyPart.Values.Max(p => p.DVal), "max hit 80 x 1.2");
            Assert.AreEqual(135, c.Biota.PropertiesBodyPart.Values.Max(p => p.BaseArmor), "armor 150 x 0.9");
            Assert.AreEqual(96, c.EquippedObjects.Values.Single().GetProperty(PropertyInt.Damage), "the boss weapon on the offense ratio");
        }

        [TestMethod]
        public void BossPlan_SanitizesARatio_ToTheThreadsDefault()
        {
            var s = DungeonBandStandard.ForTest(null, 80, 100);

            Assert.AreEqual(1.3, PinnacleScaling.BossPlan(s, 1.3, 0.8).BossOffenseBandRatio);
            Assert.AreEqual(0.8, PinnacleScaling.BossPlan(s, 1.3, 0.8).BossDefenseBandRatio);
            Assert.AreEqual(1.0, PinnacleScaling.BossPlan(s, double.NaN, 0).BossOffenseBandRatio);
            Assert.AreEqual(1.0, PinnacleScaling.BossPlan(s, double.NaN, 0).BossDefenseBandRatio);
            Assert.AreEqual(1.0, PinnacleScaling.BossPlan(s, double.PositiveInfinity, -1).BossOffenseBandRatio);
        }

        // ---- the "scaling" block: defaults and lint ----

        [TestMethod]
        public void NoScalingBlock_ReadsTheDefaults()
        {
            var tier = DriftTierStore.ParseFile("testtier.json", DriftTierTestData.GoodJson, out var d);
            Assert.IsNotNull(tier, d);
            Assert.IsNull(tier.Scaling);

            var o = tier.ScalingOptions;
            Assert.IsTrue(o.ThreadsCurveAboveBandEdge);
            Assert.IsTrue(o.EliteRaiseAttributes);
            Assert.AreEqual(1.0, o.BossOffenseBandRatio);
            Assert.AreEqual(1.0, o.BossDefenseBandRatio);
            Assert.AreEqual(DriftTierScalingDef.DefaultThreadsCurve, o.ThreadsCurveAboveBandEdge);
            Assert.AreEqual(DriftTierScalingDef.DefaultEliteRaiseAttributes, o.EliteRaiseAttributes);
            Assert.IsTrue(o.ApplyThreadsCeilings, "owner ruling 2026-12-01: Drift spawns take the Threads ceilings by default");
            Assert.AreEqual(DriftTierScalingDef.DefaultThreadsCeilings, o.ApplyThreadsCeilings);
        }

        [TestMethod]
        public void ShippedSummoningFile_LoadsWithTheDefaults()
        {
            var tier = DriftTierStore.ParseFile("summoning.json", PooledLootSourceText.ReadRaw("Content/drift-tiers/summoning.json"), out var d);

            Assert.IsNotNull(tier, d);
            Assert.IsTrue(tier.ScalingOptions.ThreadsCurveAboveBandEdge, "no edit to summoning.json needed");
            Assert.IsTrue(tier.ScalingOptions.EliteRaiseAttributes);
            Assert.IsTrue(tier.ScalingOptions.ApplyThreadsCeilings);
        }

        [TestMethod]
        public void ScalingBlock_ThreadsCeilingsFalse_TurnsTheCeilingsOff()
        {
            var o = DriftTierTestData.Good();
            o["scaling"] = JsonNode.Parse(@"{ ""threadsCeilings"": false }");

            var tier = DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out var d);

            Assert.IsNotNull(tier, d);
            Assert.IsFalse(tier.ScalingOptions.ApplyThreadsCeilings);
            Assert.IsTrue(tier.ScalingOptions.ThreadsCurveAboveBandEdge, "absent field: default");
        }

        [TestMethod]
        public void ScalingBlock_PartialFields_KeepTheDefaultsForTheRest()
        {
            var o = DriftTierTestData.Good();
            o["scaling"] = JsonNode.Parse(@"{ ""bossOffenseBandRatio"": 1.25, ""threadsCurve"": false }");

            var tier = DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out var d);

            Assert.IsNotNull(tier, d);
            Assert.IsFalse(tier.ScalingOptions.ThreadsCurveAboveBandEdge);
            Assert.IsTrue(tier.ScalingOptions.EliteRaiseAttributes, "absent field: default");
            Assert.AreEqual(1.25, tier.ScalingOptions.BossOffenseBandRatio);
            Assert.AreEqual(1.0, tier.ScalingOptions.BossDefenseBandRatio, "absent field: default");
        }

        [TestMethod]
        public void ScalingBlock_RatiosOutsideTheRange_DropTheFile()
        {
            foreach (var (field, value, ok) in new[]
            {
                ("bossOffenseBandRatio", 0.5, true), ("bossOffenseBandRatio", 2.0, true), ("bossOffenseBandRatio", 0.49, false), ("bossOffenseBandRatio", 2.01, false),
                ("bossDefenseBandRatio", 0.5, true), ("bossDefenseBandRatio", 2.0, true), ("bossDefenseBandRatio", 0.0, false), ("bossDefenseBandRatio", -1.0, false),
            })
            {
                var o = DriftTierTestData.Good();
                o["scaling"] = new JsonObject { [field] = value };

                var tier = DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out var d);

                if (ok)
                {
                    Assert.IsNotNull(tier, $"{field} {value}: {d}");
                    continue;
                }

                Assert.IsNull(tier, $"{field} {value} should drop the file");
                StringAssert.Contains(d, DriftTierStore.BadField);
                StringAssert.Contains(d, "scaling." + field);
            }
        }

        // ---- both Drift callers pass the tier's options (Pinnacle's own caller passes none) ----

        [TestMethod]
        public void BothDriftCallers_PassTheTiersScalingOptions()
        {
            var summoner = PooledLootSourceText.Read("Source/ACE.Server/DriftTiers/DriftSummoner.cs");
            var runner = PooledLootSourceText.Read("Source/ACE.Server/DriftTiers/DriftDefenseRunner.cs");

            StringAssert.Contains(summoner, "ScaleToSpawnLevel(creature, spawn, match.Tier.ScalingOptions)");
            StringAssert.Contains(summoner, "Scale(creature, spawn.Level, spawn.Tier, 1.0, options)");
            StringAssert.Contains(summoner, "internal static Func<Creature, int, PinnacleTier, double, PinnacleScalingOptions, bool> Scale = PinnacleScaling.Apply;");
            StringAssert.Contains(summoner, "PinnacleScaling.Warm(level, match.Tier.ScalingOptions)");
            StringAssert.Contains(summoner, "PinnacleScaling.Warm(level, tier.ScalingOptions)");
            Assert.AreEqual(0, Regex.Matches(summoner, @"PinnacleScaling\.(Apply|Warm)\([^)]*\)").Cast<Match>().Count(m => !m.Value.Contains("ScalingOptions")),
                "no summoner call scales or warms without the options");

            StringAssert.Contains(runner, "PrepareCreature(c, s.Tier.MinPlayerTargetLevel, spawn, s.Tier.ScalingOptions, s.DialKeys");
            StringAssert.Contains(runner, "Scale(c, spawn.Level, spawn.Kind == DriftSpawnKind.Boss ? PinnacleTier.Boss : PinnacleTier.Elite, 1.0, options)");
            StringAssert.Contains(runner, "PinnacleScaling.Warm(level, tier.ScalingOptions)");
            StringAssert.Contains(runner, "internal static Func<Creature, int, PinnacleTier, double, PinnacleScalingOptions, bool> Scale = PinnacleScaling.Apply;");

            var pinnacle = PooledLootSourceText.Read("Source/ACE.Server/Pinnacles/LivePinnacleWorld.cs");
            StringAssert.Contains(pinnacle, "PinnacleScaling.Apply(creature, knotLevel, tier, healthMultiplier);", "Pinnacles pass no options");
        }
    }
}
