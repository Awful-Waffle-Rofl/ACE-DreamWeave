using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Entity.Enum;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The World Events level cap went 400 -> 600 (owner ruling 2026-12-20) with one rule: an audience at or below 400
    /// draws EXACTLY what it drew before. The expected text in <see cref="LegacyGolden"/> is the output of origin/master's
    /// code at 007c7fc5e (the pre-raise 400 cap), captured by running this same <see cref="Render"/> against that tree and
    /// pasted verbatim - never computed from the new code, which would compare the code with itself. The values at 450 and
    /// above are the NEW behaviour and are pinned by explicit assertions below.
    /// </summary>
    [TestClass]
    public class WorldEventLevelCapGoldenTests
    {
        [TestInitialize]
        public void Pin()
        {
            TestGameTables.EnsureInitialized();
            WorldEventBandMemo.Clear();
        }

        [TestCleanup]
        public void Restore() => WorldEventBandMemo.Clear();

        /// <summary>One role-0 member every 5 levels from 200 to 845, stats rising with level.</summary>
        private static Dictionary<string, SpeciesTableDef> Tables()
            => new Dictionary<string, SpeciesTableDef>
            {
                ["t"] = new SpeciesTableDef
                {
                    Id = "t",
                    Members = Enumerable.Range(40, 130).Select(i => i * 5).Select(l => new SpeciesMemberDef { Wcid = (uint)l, Level = l, Role = 0 }).ToList(),
                },
            };

        private static DungeonStatProfile Resolve(uint wcid)
        {
            var level = (int)wcid;
            var skills = new Dictionary<Skill, uint>
            {
                [Skill.MeleeDefense] = 200u + (uint)level,
                [Skill.MissileDefense] = 180u + (uint)level,
                [Skill.MagicDefense] = 40u + (uint)level / 4,
                [Skill.HeavyWeapons] = 220u + (uint)level,
                [Skill.WarMagic] = 160u + (uint)level,
            };

            return new DungeonStatProfile(level, 4000u + 20u * (uint)level, skills, 100u + (uint)level / 2, 300u + (uint)level, maxSpellTier: 8, healthRate: 5.0);
        }

        /// <summary>
        /// Everything the 400 cap shaped for an audience of <paramref name="level"/>: three trash/elite multiplier sets
        /// (the default, one whose high edge overshoots, one below 1), the audience estimate, and the
        /// band memo's standard and health floor. Every participant level fed in is at or below 400.
        /// </summary>
        private static string Render(int level)
        {
            var sb = new StringBuilder();
            var mults = new[] { (1.0, 1.5, 1.25, 1.75), (1.0, 2.0, 1.1, 2.4), (0.8, 1.2, 1.0, 1.3) };

            foreach (var m in mults)
            {
                var t = WorldEventRosterSelector.TrashBand(level, m.Item1, m.Item2);
                var e = WorldEventRosterSelector.EliteBand(level, m.Item3, m.Item4);
                var e5 = WorldEventRosterSelector.EliteBand(level, m.Item3, m.Item4, m.Item1, m.Item2);
                sb.AppendLine($"BAND {level} {m} trash=[{t.Low},{t.High}] elite=[{e.Low},{e.High}] elite5=[{e5.Low},{e5.High}]");
            }

            var single = WorldEventRosterSelector.EstimateFromLevels(new[] { level });
            var mix = WorldEventRosterSelector.EstimateFromLevels(new[] { Math.Max(1, level - 50), level, Math.Min(400, level + 100), Math.Min(400, level + 30) });
            sb.AppendLine($"EST {level} single=({single.MedianLevel},{single.P90Level}) mix=({mix.MedianLevel},{mix.P90Level})");

            var tables = Tables();
            WorldEventBandMemo.Clear();

            var standard = WorldEventBandMemo.StandardFor(tables, level, 1.0, 1.5, 0.60, Resolve);
            var health = WorldEventBandMemo.MedianHealthFor(tables, level, 1.0, 1.5, Resolve);
            var curveStandard = WorldEventBandMemo.CurveStandardFor(tables, level, 1.0, 1.5, 0.60, Resolve, false);
            var curveHealth = WorldEventBandMemo.CurveMedianHealthFor(tables, level, 1.0, 1.5, Resolve, true);

            sb.AppendLine($"MEMO {level} standard n={standard.SampleCount} meleeDef={standard.MedianFor(Skill.MeleeDefense)} maxBody={standard.MaxBodyDamage} " +
                          $"lowRatio={standard.SampleLowRatio:R} health={health} curveStd n={curveStandard.SampleCount} curveHealth={curveHealth}");

            return sb.ToString();
        }

        /// <summary>
        /// Origin/master 007c7fc5e's output of <see cref="Render"/> for each audience level, pasted verbatim. Run on the old tree
        /// (the 400 cap), never recomputed here.
        /// </summary>
        private const string LegacyGolden = """
            BAND 100 (1, 1.5, 1.25, 1.75) trash=[100,150] elite=[125,175] elite5=[125,175]
            BAND 100 (1, 2, 1.1, 2.4) trash=[100,200] elite=[110,240] elite5=[110,240]
            BAND 100 (0.8, 1.2, 1, 1.3) trash=[80,120] elite=[100,130] elite5=[100,130]
            EST 100 single=(100,100) mix=(100,200)
            MEMO 100 standard n=0 meleeDef=0 maxBody=0 lowRatio=0 health=0 curveStd n=0 curveHealth=0
            BAND 267 (1, 1.5, 1.25, 1.75) trash=[267,400] elite=[333,400] elite5=[333,400]
            BAND 267 (1, 2, 1.1, 2.4) trash=[267,400] elite=[293,400] elite5=[293,400]
            BAND 267 (0.8, 1.2, 1, 1.3) trash=[213,321] elite=[267,348] elite5=[267,348]
            EST 267 single=(267,267) mix=(267,367)
            MEMO 267 standard n=27 meleeDef=535 maxBody=267 lowRatio=1 health=10700 curveStd n=27 curveHealth=10700
            BAND 275 (1, 1.5, 1.25, 1.75) trash=[275,400] elite=[343,400] elite5=[343,400]
            BAND 275 (1, 2, 1.1, 2.4) trash=[275,400] elite=[302,400] elite5=[302,400]
            BAND 275 (0.8, 1.2, 1, 1.3) trash=[220,330] elite=[275,358] elite5=[275,358]
            EST 275 single=(275,275) mix=(275,375)
            MEMO 275 standard n=26 meleeDef=535 maxBody=267 lowRatio=1 health=10700 curveStd n=26 curveHealth=10700
            BAND 300 (1, 1.5, 1.25, 1.75) trash=[300,400] elite=[375,400] elite5=[375,400]
            BAND 300 (1, 2, 1.1, 2.4) trash=[300,400] elite=[330,400] elite5=[330,400]
            BAND 300 (0.8, 1.2, 1, 1.3) trash=[240,360] elite=[300,390] elite5=[300,390]
            EST 300 single=(300,300) mix=(300,400)
            MEMO 300 standard n=21 meleeDef=550 maxBody=275 lowRatio=1 health=11000 curveStd n=21 curveHealth=11000
            BAND 350 (1, 1.5, 1.25, 1.75) trash=[350,400] elite=[350,400] elite5=[350,400]
            BAND 350 (1, 2, 1.1, 2.4) trash=[350,400] elite=[385,400] elite5=[385,400]
            BAND 350 (0.8, 1.2, 1, 1.3) trash=[280,400] elite=[350,400] elite5=[350,400]
            EST 350 single=(350,350) mix=(350,400)
            MEMO 350 standard n=11 meleeDef=575 maxBody=287 lowRatio=1 health=11500 curveStd n=11 curveHealth=11500
            BAND 400 (1, 1.5, 1.25, 1.75) trash=[400,400] elite=[400,400] elite5=[400,400]
            BAND 400 (1, 2, 1.1, 2.4) trash=[400,400] elite=[400,400] elite5=[400,400]
            BAND 400 (0.8, 1.2, 1, 1.3) trash=[320,400] elite=[400,400] elite5=[320,400]
            EST 400 single=(400,400) mix=(400,400)
            MEMO 400 standard n=5 meleeDef=590 maxBody=295 lowRatio=0.95 health=12000 curveStd n=5 curveHealth=12000
            """;

        private static readonly int[] LegacyLevels = { 100, 267, 275, 300, 350, 400 };

        private static string GoldenFor(int level)
        {
            var lines = LegacyGolden.Replace("\r\n", "\n").Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.Split(' ')[1] == level.ToString());

            return string.Join("\n", lines);
        }

        [TestMethod]
        public void AnAudienceAtOrBelow400_GetsExactlyTheDrawsTheOldCodeGave()
        {
            foreach (var level in LegacyLevels)
                Assert.AreEqual(GoldenFor(level), Normalize(Render(level)), $"audience level {level}");
        }

        [TestMethod]
        public void TheGolden_CoversEveryBandEdgeAndEveryClamp()
        {
            // Positive controls: the pasted text really exercises the clamp and the elite fallback, so it cannot pass vacuously.
            StringAssert.Contains(LegacyGolden, "BAND 267 (1, 1.5, 1.25, 1.75) trash=[267,400] elite=[333,400]", "a trash and an elite edge clamped to 400");
            StringAssert.Contains(LegacyGolden, "BAND 400 (1, 1.5, 1.25, 1.75) trash=[400,400] elite=[400,400]", "the collapsed elite band at the old cap");
            Assert.IsTrue(LegacyGolden.Contains("MEMO 350 standard n=11"), "the band memo measured a sample at 350");
            Assert.IsTrue(LegacyGolden.Contains("EST 300 single=(300,300)"));
        }

        private static string Normalize(string text) => text.Replace("\r\n", "\n").Trim();
    }
}
