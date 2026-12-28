using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldEvents.Objectives;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The second golden fixture for the World Events level cap (400 -> 600, owner ruling 2026-12-20): the parts of "an audience
    /// at or below 400 draws exactly what it drew before" that <see cref="WorldEventLevelCapGoldenTests"/> does not reach.
    ///   - the Hold finale offset (HoldObjective.ShiftAudience feeding PickChampion / PickFinaleBossFallback);
    ///   - the stat-curve regime on a roster that tops out at 375 (pivot 326), so levels 330-400 are really on the curve,
    ///     which the first fixture (roster to 845, pivot 734) never is;
    ///   - rng-seeded PickWave and PickChampion draws, with the uplift dials on and off.
    ///
    /// The CURVE rows are still the output of origin/master 007c7fc5e (the pre-raise code), captured by running the same Render
    /// method in a clean checkout of that commit; the band memo is untouched by monster selection.
    ///
    /// The FINALE and DRAW rows were re-captured on 2026-12-20 for the owner ruling "the crowd level should not be driving
    /// monster selection": which MEMBER a pick returns no longer reads the audience band, so the old rows (member columns picked
    /// by band, nearest-band fall-through, in-band elite and champion pools) cannot hold. What they now pin is the NEW rule,
    /// and the property that proves it is visible in the rows themselves: for one seed the trash=[...] and champions=[...]
    /// columns are IDENTICAL at audience 100, 300 and 400, while trashSlot / champSlot / trashUp / band still follow the audience.
    /// The champion is wcid 35 (the highest role-2 member of the whole roster, level 600) at every p90.
    /// The rows are the output of the changed code and are therefore a regression pin, not an independent oracle; the independent
    /// proof of the rule is WorldEventMonsterSelectionTests.
    /// </summary>
    [TestClass]
    public class WorldEventLevelCapGoldenDrawsTests
    {
        private Func<WorldEventRosterSelector.UpliftDials> originalUplift;
        private Func<BandDials> originalDials;

        [TestInitialize]
        public void Pin()
        {
            TestGameTables.EnsureInitialized();

            originalUplift = WorldEventRosterSelector.UpliftDialSource;
            originalDials = WorldEventRosterSelector.DialSource;
            WorldEventRosterSelector.DialSource = () => BandDials.Defaults;
            WorldEventRosterSelector.UpliftDialSource = () => WorldEventRosterSelector.UpliftDials.Defaults;
            WorldEventBandMemo.Clear();
        }

        [TestCleanup]
        public void Restore()
        {
            WorldEventRosterSelector.UpliftDialSource = originalUplift;
            WorldEventRosterSelector.DialSource = originalDials;
            WorldEventBandMemo.Clear();
        }

        // ---- fixtures ---------------------------------------------------------------------------------------------

        private static FamilyMember M(uint wcid, int level, int role) => new FamilyMember { Wcid = wcid, Name = $"m{wcid}", Level = level, Role = role };

        /// <summary>Roles 0, 1 and 2 across 60..600, so every band the audiences below build has members in it, above 400 included.</summary>
        private static FamilyDef Roster() => new FamilyDef
        {
            Id = "fam",
            DisplayName = "fam",
            Members = new List<FamilyMember>
            {
                M(1, 60, 0), M(2, 100, 0), M(3, 150, 0), M(4, 200, 0), M(5, 250, 0), M(6, 300, 0), M(7, 330, 0), M(8, 360, 0),
                M(9, 380, 0), M(10, 400, 0), M(11, 420, 0), M(12, 450, 0), M(13, 520, 0), M(14, 600, 0),
                M(21, 150, 1), M(22, 250, 1), M(23, 350, 1), M(24, 400, 1), M(25, 450, 1), M(26, 550, 1),
                M(31, 200, 2), M(32, 300, 2), M(33, 400, 2), M(34, 500, 2), M(35, 600, 2),
            },
        };

        private static SourceThemeDef Theme() => new SourceThemeDef
        {
            Id = "ambush",
            MaxAlive = 24,
            WaveCount = new ScaledCount { Base = 20, PerParticipant = 0, Cap = 10 },
        };

        // ---- 1. the Hold finale offset ----------------------------------------------------------------------------

        private static string RenderFinale(int p90)
        {
            var sb = new StringBuilder();
            var family = Roster();
            var audience = new AudienceEstimate(5, Math.Max(1, p90 - 30), p90, new[] { Math.Max(1, p90 - 30), p90 });

            foreach (var offset in new[] { 0, 10, 40, 100, -20 })
            {
                var shifted = HoldObjective.ShiftAudience(audience, offset);
                var champion = WorldEventRosterSelector.PickChampion(family, shifted);
                var fallback = WorldEventRosterSelector.PickFinaleBossFallback(family, shifted);

                sb.AppendLine($"FINALE {p90} {offset} champion=({champion.Wcid},{champion.Synthetic},{champion.UpliftLevel},{champion.SlotLevel}) " +
                              $"fallback=({fallback.Wcid},{fallback.Synthetic},{fallback.UpliftLevel},{fallback.SlotLevel})");
            }

            return sb.ToString();
        }

        // ---- 2. the stat-curve regime on a roster that tops out at 375 ---------------------------------------------

        private static Dictionary<string, SpeciesTableDef> CurveTables() => new Dictionary<string, SpeciesTableDef>
        {
            ["t"] = new SpeciesTableDef
            {
                Id = "t",
                Members = Enumerable.Range(200, 176).Select(l => new SpeciesMemberDef { Wcid = (uint)l, Level = l, Role = 0 }).ToList(),
            },
        };

        private static DungeonStatProfile CurveResolve(uint wcid)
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
            var attributes = new Dictionary<PropertyAttribute, uint>
            {
                [PropertyAttribute.Strength] = 200u + (uint)level / 2,
                [PropertyAttribute.Endurance] = 210u + (uint)level / 2,
                [PropertyAttribute.Coordination] = 190u + (uint)level / 2,
                [PropertyAttribute.Quickness] = 180u + (uint)level / 2,
                [PropertyAttribute.Focus] = 170u + (uint)level / 2,
                [PropertyAttribute.Self] = 175u + (uint)level / 2,
            };

            return new DungeonStatProfile(level, 4000u + 20u * (uint)level, skills, 100u + (uint)level / 2, 300u + (uint)level,
                maxSpellTier: level >= 300 ? 8 : 7, healthRate: 5.0, attributes: attributes);
        }

        private static string RenderCurve(int level)
        {
            var tables = CurveTables();
            WorldEventBandMemo.Clear();

            var pivot = WorldEventBandMemo.CurveAnchorFor(tables, CurveResolve).Pivot;
            var curve = WorldEventBandMemo.CurveStandardFor(tables, level, 1.0, 1.5, 0.60, CurveResolve, true);
            var plain = WorldEventBandMemo.StandardFor(tables, level, 1.0, 1.5, 0.60, CurveResolve);
            var health = WorldEventBandMemo.CurveMedianHealthFor(tables, level, 1.0, 1.5, CurveResolve, true);
            var plainHealth = WorldEventBandMemo.MedianHealthFor(tables, level, 1.0, 1.5, CurveResolve);

            var sb = new StringBuilder();
            sb.AppendLine($"CURVE {level} pivot={pivot} n={curve.SampleCount} body={curve.MaxBodyDamage} armor={curve.MaxBaseArmor} " +
                          $"melD={curve.EffectiveSkillMedianFor(Skill.MeleeDefense)} misD={curve.EffectiveSkillMedianFor(Skill.MissileDefense)} " +
                          $"magD={curve.EffectiveSkillMedianFor(Skill.MagicDefense)} heavy={curve.EffectiveSkillMedianFor(Skill.HeavyWeapons)} " +
                          $"war={curve.EffectiveSkillMedianFor(Skill.WarMagic)} heavyInit={curve.MedianFor(Skill.HeavyWeapons)} " +
                          $"str={curve.AttributeMedianFor(PropertyAttribute.Strength)} quick={curve.AttributeMedianFor(PropertyAttribute.Quickness)}");
            sb.AppendLine($"CURVE {level} plain n={plain.SampleCount} body={plain.MaxBodyDamage} melD={plain.EffectiveSkillMedianFor(Skill.MeleeDefense)} " +
                          $"health={plainHealth} curveHealth={health} target={WorldEventBandMemo.CurveHealthTarget(level)}");

            return sb.ToString();
        }

        // ---- 3. seeded PickWave / PickChampion ---------------------------------------------------------------------

        private static string RenderDraws(int level)
        {
            var sb = new StringBuilder();
            var family = Roster();
            var levels = new[] { Math.Max(1, level - 40), Math.Max(1, level - 10), level, level, Math.Min(400, level + 20) };
            var estimate = WorldEventRosterSelector.EstimateFromLevels(levels);

            foreach (var (name, dials) in new[] { ("on", WorldEventRosterSelector.UpliftDials.Defaults), ("off", WorldEventRosterSelector.UpliftDials.Off) })
            {
                WorldEventRosterSelector.UpliftDialSource = () => dials;

                var champion = WorldEventRosterSelector.PickChampion(family, estimate);
                sb.AppendLine($"DRAW {level} uplift={name} champion=({champion.Wcid},{champion.Synthetic},{champion.UpliftLevel},{champion.SlotLevel})");

                foreach (var (seed, waveIndex) in new[] { (1, 0), (2, 2), (3, 5), (4, 2) })
                {
                    var wave = WorldEventRosterSelector.PickWave(family, estimate, Theme(), waveIndex, 0, 0, 0, new Random(seed));

                    sb.AppendLine($"DRAW {level} uplift={name} seed={seed} wave={waveIndex} trash=[{string.Join(",", wave.Trash)}] champions=[{string.Join(",", wave.Champions)}] " +
                                  $"elite={wave.EliteIndex}/{wave.EliteSynthetic} trashSlot=[{string.Join(",", wave.TrashSlotLevels)}] champSlot=[{string.Join(",", wave.ChampionsSlotLevels)}] " +
                                  $"trashUp=[{string.Join(",", wave.TrashUplift)}] champUp=[{string.Join(",", wave.ChampionsUplift)}] band=[{wave.Band.Low},{wave.Band.High}]");
                }
            }

            WorldEventRosterSelector.UpliftDialSource = () => WorldEventRosterSelector.UpliftDials.Defaults;

            return sb.ToString();
        }

        /// <summary>
        /// Origin/master 007c7fc5e's output of <see cref="RenderFinale"/>, <see cref="RenderCurve"/> and <see cref="RenderDraws"/>,
        /// pasted verbatim (one line per row; the second word of a row is its audience or p90 level).
        /// </summary>
        private const string Golden = """
            FINALE 300 0 champion=(35,False,0,300) fallback=(14,True,0,300)
            FINALE 300 10 champion=(35,False,0,310) fallback=(14,True,0,310)
            FINALE 300 40 champion=(35,False,0,340) fallback=(14,True,0,340)
            FINALE 300 100 champion=(35,False,0,400) fallback=(14,True,0,400)
            FINALE 300 -20 champion=(35,False,0,280) fallback=(14,True,0,280)
            FINALE 360 0 champion=(35,False,0,360) fallback=(14,True,0,360)
            FINALE 360 10 champion=(35,False,0,370) fallback=(14,True,0,370)
            FINALE 360 40 champion=(35,False,0,400) fallback=(14,True,0,400)
            FINALE 360 100 champion=(35,False,0,400) fallback=(14,True,0,400)
            FINALE 360 -20 champion=(35,False,0,340) fallback=(14,True,0,340)
            FINALE 400 0 champion=(35,False,0,400) fallback=(14,True,0,400)
            FINALE 400 10 champion=(35,False,0,400) fallback=(14,True,0,400)
            FINALE 400 40 champion=(35,False,0,400) fallback=(14,True,0,400)
            FINALE 400 100 champion=(35,False,0,400) fallback=(14,True,0,400)
            FINALE 400 -20 champion=(35,False,0,380) fallback=(14,True,0,380)
            CURVE 327 pivot=326 n=50 body=277 armor=651 melD=790 misD=674 magD=0 heavy=0 war=0 heavyInit=570 str=376 quick=356
            CURVE 327 plain n=49 body=275 melD=791 health=11020 curveHealth=11020 target=6641
            CURVE 330 pivot=326 n=50 body=283 armor=655 melD=791 misD=675 magD=0 heavy=0 war=0 heavyInit=571 str=378 quick=357
            CURVE 330 plain n=46 body=276 melD=793 health=11040 curveHealth=11040 target=6929
            CURVE 350 pivot=326 n=50 body=330 armor=680 melD=799 misD=682 magD=0 heavy=0 war=0 heavyInit=577 str=395 quick=367
            CURVE 350 plain n=26 body=281 melD=806 health=11240 curveHealth=11240 target=9196
            CURVE 375 pivot=326 n=50 body=399 armor=713 melD=808 misD=691 magD=0 heavy=0 war=0 heavyInit=585 str=417 quick=381
            CURVE 375 plain n=20 body=282 melD=810 health=11500 curveHealth=13100 target=13100
            CURVE 400 pivot=326 n=50 body=482 armor=747 melD=818 misD=699 magD=0 heavy=0 war=0 heavyInit=593 str=440 quick=394
            CURVE 400 plain n=17 body=283 melD=812 health=0 curveHealth=18661 target=18661
            DRAW 100 uplift=on champion=(35,False,0,120)
            DRAW 100 uplift=on seed=1 wave=0 trash=[2,11,7,14,9,4,14,10,9,10] champions=[31,32] elite=-1/False trashSlot=[90,100,100,90,60,60,90,100,90,100] champSlot=[120,60] trashUp=[0,0,0,0,0,0,0,0,0,0] champUp=[0,0] band=[60,150]
            DRAW 100 uplift=on seed=2 wave=2 trash=[6,14,5,23,1,1,8,4,4,2] champions=[35,34] elite=3/False trashSlot=[100,60,60,60,90,100,60,90,100,100] champSlot=[100,120] trashUp=[0,0,0,0,90,100,0,0,0,0] champUp=[0,0] band=[60,180]
            DRAW 100 uplift=on seed=3 wave=5 trash=[10,3,3,14,24,12,1,13,12,7] champions=[35,33] elite=4/False trashSlot=[90,120,100,90,90,100,100,60,60,100] champSlot=[60,100] trashUp=[0,0,0,0,0,0,100,0,0,0] champUp=[0,0] band=[60,180]
            DRAW 100 uplift=on seed=4 wave=2 trash=[14,6,1,7,11,9,25,8,7,13] champions=[31,32] elite=6/False trashSlot=[120,100,60,100,100,90,90,100,100,100] champSlot=[100,60] trashUp=[0,0,0,0,0,0,0,0,0,0] champUp=[0,0] band=[60,180]
            DRAW 100 uplift=off champion=(35,False,0,120)
            DRAW 100 uplift=off seed=1 wave=0 trash=[2,11,7,14,9,4,14,10,9,10] champions=[31,32] elite=-1/False trashSlot=[90,100,100,90,60,60,90,100,90,100] champSlot=[120,60] trashUp=[0,0,0,0,0,0,0,0,0,0] champUp=[0,0] band=[60,150]
            DRAW 100 uplift=off seed=2 wave=2 trash=[6,14,5,23,1,1,8,4,4,2] champions=[35,34] elite=3/False trashSlot=[100,60,60,60,90,100,60,90,100,100] champSlot=[100,120] trashUp=[0,0,0,0,0,0,0,0,0,0] champUp=[0,0] band=[60,180]
            DRAW 100 uplift=off seed=3 wave=5 trash=[10,3,3,14,24,12,1,13,12,7] champions=[35,33] elite=4/False trashSlot=[90,120,100,90,90,100,100,60,60,100] champSlot=[60,100] trashUp=[0,0,0,0,0,0,0,0,0,0] champUp=[0,0] band=[60,180]
            DRAW 100 uplift=off seed=4 wave=2 trash=[14,6,1,7,11,9,25,8,7,13] champions=[31,32] elite=6/False trashSlot=[120,100,60,100,100,90,90,100,100,100] champSlot=[100,60] trashUp=[0,0,0,0,0,0,0,0,0,0] champUp=[0,0] band=[60,180]
            DRAW 300 uplift=on champion=(35,False,0,320)
            DRAW 300 uplift=on seed=1 wave=0 trash=[2,11,7,14,9,4,14,10,9,10] champions=[31,32] elite=-1/False trashSlot=[290,300,300,290,260,260,290,300,290,300] champSlot=[320,260] trashUp=[290,0,0,0,0,260,0,0,0,0] champUp=[320,0] band=[260,400]
            DRAW 300 uplift=on seed=2 wave=2 trash=[6,14,5,23,1,1,8,4,4,2] champions=[35,34] elite=3/False trashSlot=[300,260,260,260,290,300,260,290,300,300] champSlot=[300,320] trashUp=[0,0,260,0,290,300,0,290,300,300] champUp=[0,0] band=[260,400]
            DRAW 300 uplift=on seed=3 wave=5 trash=[10,3,3,14,24,12,1,13,12,7] champions=[35,33] elite=4/False trashSlot=[290,320,300,290,290,300,300,260,260,300] champSlot=[260,300] trashUp=[0,320,300,0,0,0,300,0,0,0] champUp=[0,0] band=[260,400]
            DRAW 300 uplift=on seed=4 wave=2 trash=[14,6,1,7,11,9,25,8,7,13] champions=[31,32] elite=6/False trashSlot=[320,300,260,300,300,290,290,300,300,300] champSlot=[300,260] trashUp=[0,0,260,0,0,0,0,0,0,0] champUp=[300,0] band=[260,400]
            DRAW 300 uplift=off champion=(35,False,0,320)
            DRAW 300 uplift=off seed=1 wave=0 trash=[2,11,7,14,9,4,14,10,9,10] champions=[31,32] elite=-1/False trashSlot=[290,300,300,290,260,260,290,300,290,300] champSlot=[320,260] trashUp=[0,0,0,0,0,0,0,0,0,0] champUp=[0,0] band=[260,400]
            DRAW 300 uplift=off seed=2 wave=2 trash=[6,14,5,23,1,1,8,4,4,2] champions=[35,34] elite=3/False trashSlot=[300,260,260,260,290,300,260,290,300,300] champSlot=[300,320] trashUp=[0,0,0,0,0,0,0,0,0,0] champUp=[0,0] band=[260,400]
            DRAW 300 uplift=off seed=3 wave=5 trash=[10,3,3,14,24,12,1,13,12,7] champions=[35,33] elite=4/False trashSlot=[290,320,300,290,290,300,300,260,260,300] champSlot=[260,300] trashUp=[0,0,0,0,0,0,0,0,0,0] champUp=[0,0] band=[260,400]
            DRAW 300 uplift=off seed=4 wave=2 trash=[14,6,1,7,11,9,25,8,7,13] champions=[31,32] elite=6/False trashSlot=[320,300,260,300,300,290,290,300,300,300] champSlot=[300,260] trashUp=[0,0,0,0,0,0,0,0,0,0] champUp=[0,0] band=[260,400]
            DRAW 400 uplift=on champion=(35,False,0,400)
            DRAW 400 uplift=on seed=1 wave=0 trash=[2,11,7,14,9,4,14,10,9,10] champions=[31,32] elite=-1/False trashSlot=[390,400,400,390,360,360,390,400,390,400] champSlot=[400,360] trashUp=[390,0,400,0,0,360,0,0,390,0] champUp=[400,360] band=[360,400]
            DRAW 400 uplift=on seed=2 wave=2 trash=[6,14,5,23,1,1,8,4,4,2] champions=[35,34] elite=3/False trashSlot=[400,360,360,360,390,400,360,390,400,400] champSlot=[400,400] trashUp=[400,0,360,360,390,400,0,390,400,400] champUp=[0,0] band=[360,400]
            DRAW 400 uplift=on seed=3 wave=5 trash=[10,3,3,14,24,12,1,13,12,7] champions=[35,33] elite=4/False trashSlot=[390,400,400,390,390,400,400,360,360,400] champSlot=[360,400] trashUp=[0,400,400,0,0,0,400,0,0,400] champUp=[0,0] band=[360,400]
            DRAW 400 uplift=on seed=4 wave=2 trash=[14,6,1,7,11,9,25,8,7,13] champions=[31,32] elite=6/False trashSlot=[400,400,360,400,400,390,390,400,400,400] champSlot=[400,360] trashUp=[0,400,360,400,0,390,0,400,400,0] champUp=[400,360] band=[360,400]
            DRAW 400 uplift=off champion=(35,False,0,400)
            DRAW 400 uplift=off seed=1 wave=0 trash=[2,11,7,14,9,4,14,10,9,10] champions=[31,32] elite=-1/False trashSlot=[390,400,400,390,360,360,390,400,390,400] champSlot=[400,360] trashUp=[0,0,0,0,0,0,0,0,0,0] champUp=[0,0] band=[360,400]
            DRAW 400 uplift=off seed=2 wave=2 trash=[6,14,5,23,1,1,8,4,4,2] champions=[35,34] elite=3/False trashSlot=[400,360,360,360,390,400,360,390,400,400] champSlot=[400,400] trashUp=[0,0,0,0,0,0,0,0,0,0] champUp=[0,0] band=[360,400]
            DRAW 400 uplift=off seed=3 wave=5 trash=[10,3,3,14,24,12,1,13,12,7] champions=[35,33] elite=4/False trashSlot=[390,400,400,390,390,400,400,360,360,400] champSlot=[360,400] trashUp=[0,0,0,0,0,0,0,0,0,0] champUp=[0,0] band=[360,400]
            DRAW 400 uplift=off seed=4 wave=2 trash=[14,6,1,7,11,9,25,8,7,13] champions=[31,32] elite=6/False trashSlot=[400,400,360,400,400,390,390,400,400,400] champSlot=[400,360] trashUp=[0,0,0,0,0,0,0,0,0,0] champUp=[0,0] band=[360,400]
            """;

        private static string GoldenRows(string prefix, int level)
            => string.Join("\n", Golden.Replace("\r\n", "\n").Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.StartsWith(prefix + " ", StringComparison.Ordinal) && l.Split(' ')[1] == level.ToString()));

        private static string Normalize(string text) => text.Replace("\r\n", "\n").Trim();

        [TestMethod]
        public void TheHoldFinaleOffset_OnAnAudienceAtOrBelow400_IsWhatTheCrowdIndependentPickGives()
        {
            foreach (var p90 in new[] { 300, 360, 400 })
                Assert.AreEqual(GoldenRows("FINALE", p90), Normalize(RenderFinale(p90)), $"finale p90 {p90}");
        }

        [TestMethod]
        public void TheStatCurveRegime_OnARosterTopping_At375_IsWhatTheCrowdIndependentPickGives()
        {
            foreach (var level in new[] { 327, 330, 350, 375, 400 })
                Assert.AreEqual(GoldenRows("CURVE", level), Normalize(RenderCurve(level)), $"curve level {level}");
        }

        [TestMethod]
        public void TheSeededPickWaveAndPickChampionDraws_AreCrowdIndependent()
        {
            foreach (var level in new[] { 100, 300, 400 })
                Assert.AreEqual(GoldenRows("DRAW", level), Normalize(RenderDraws(level)), $"draw level {level}");
        }

        [TestMethod]
        public void TheGolden_ReallyExercisesTheCases_ItClaimsTo()
        {
            // Positive controls, so the pasted text cannot pass vacuously.
            StringAssert.Contains(Golden, "FINALE 400 40 champion=(35,False,0,400) fallback=(14,True,0,400)", "p90 400 with finale_level_offset +40: slot level stays 400");
            StringAssert.Contains(Golden, "FINALE 360 100 champion=(35,False,0,400)", "a shifted p90 of 460 still slot level 400");
            StringAssert.Contains(Golden, "FINALE 300 -20 champion=(35,False,0,280)", "a negative offset moves the slot level, never the champion");
            StringAssert.Contains(Golden, "CURVE 327 pivot=326", "the fixture's pivot is 326, so 327 and up are really on the curve");
            StringAssert.Contains(Golden, "CURVE 400 plain n=17 body=283 melD=812 health=0 curveHealth=18661 target=18661", "the roster is empty at 400: the curve is the health");
            StringAssert.Contains(Golden, "CURVE 375 plain n=20 body=282 melD=810 health=11500 curveHealth=13100 target=13100", "health curve above the roster's 375 top");
            StringAssert.Contains(Golden, "DRAW 400 uplift=on seed=1 wave=0", "uplift on");
            StringAssert.Contains(Golden, "DRAW 400 uplift=off seed=1 wave=0", "uplift off");
            Assert.IsTrue(Golden.Contains("trashUp=[390,0,400,0,0,360,0,0,390,0]"), "the uplift dial really lifts slots at 400");
        }

        [TestMethod]
        public void TheDrawnMembers_AreTheSameAtEveryAudienceLevel_OnlyTheScalingDiffers()
        {
            // The structural proof inside the golden itself: strip the scaling columns and the three audiences' rows are identical.
            static string Members(string row)
            {
                var parts = row.Split(' ');
                var keep = parts.Where(w => w.StartsWith("trash=") || w.StartsWith("champions=") || w.StartsWith("elite=")).ToArray();
                return string.Join(" ", parts.Skip(2).Take(3).Concat(keep));
            }

            var rows = Golden.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("DRAW ") && l.Contains(" seed=")).ToList();

            foreach (var group in rows.GroupBy(r => string.Join(" ", r.Split(' ').Skip(2).Take(3))))
            {
                var distinct = group.Select(Members).Select(m => m.Substring(m.IndexOf("trash=", StringComparison.Ordinal))).Distinct().ToList();

                Assert.AreEqual(1, distinct.Count, $"the member columns of {group.Key} differ between audience levels");
                Assert.AreEqual(3, group.Count(), $"{group.Key}: one row per audience level");
            }
        }
    }
}
