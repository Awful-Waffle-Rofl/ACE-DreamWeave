using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;

using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The World Events level cap, 400 -> 600 (owner ruling 2026-12-20): the NEW behaviour at 450, 500, 600 and 800. What an
    /// audience at or below 400 must keep is pinned by <see cref="WorldEventLevelCapGoldenTests"/> against the old code's
    /// own output. Covers the band high-edge split (<see cref="WorldEventRosterSelector.BandCeilingFor"/>), the audience
    /// clamp, the Hold shifts, the band memo's per-level default, the Threads 400 knee on the WE curve, the health floor
    /// curve topping out at 600, and the Threads band staying unclamped.
    /// </summary>
    [TestClass]
    public class WorldEventLevelCapTests
    {
        private Func<WorldEventRosterSelector.UpliftDials> originalUplift;
        private Func<BandDials> originalDials;

        [TestInitialize]
        public void Pin()
        {
            TestGameTables.EnsureInitialized();

            originalUplift = WorldEventRosterSelector.UpliftDialSource;
            originalDials = WorldEventRosterSelector.DialSource;

            // Fixed dials so no PropertyManager read is involved. The uplift dials are OFF: a pick is then a pure band draw.
            WorldEventRosterSelector.DialSource = () => BandDials.Defaults;
            WorldEventRosterSelector.UpliftDialSource = () => WorldEventRosterSelector.UpliftDials.Off;

            WorldEventBandMemo.Clear();
        }

        [TestCleanup]
        public void Restore()
        {
            WorldEventRosterSelector.UpliftDialSource = originalUplift;
            WorldEventRosterSelector.DialSource = originalDials;
            WorldEventBandMemo.Clear();
        }

        // ---- the constants and the per-level ceiling -------------------------------------------------------------

        [TestMethod]
        public void TheConstants_AreTheOwnersNumbers()
        {
            Assert.AreEqual(600, WorldEventRosterSelector.MaxConsideredLevel);
            Assert.AreEqual(400, WorldEventRosterSelector.LegacyBandCeiling);
            Assert.AreEqual(600, WorldEventBandMemo.CurveHealthTopLevel);
        }

        [TestMethod]
        public void BandCeilingFor_IsFourHundredThroughFourHundred_ThenRampsTwoPerLevelToSixHundred()
        {
            foreach (var level in new[] { -5, 0, 1, 100, 267, 275, 300, 350, 399, 400 })
                Assert.AreEqual(400, WorldEventRosterSelector.BandCeilingFor(level), $"level {level}");

            foreach (var (level, expected) in new[] { (401, 402), (402, 404), (410, 420), (450, 500), (499, 598), (500, 600), (501, 600), (600, 600), (800, 600), (1445, 600), (int.MaxValue, 600) })
                Assert.AreEqual(expected, WorldEventRosterSelector.BandCeilingFor(level), $"level {level}");

            for (var level = 400; level < 1000; level++)
                Assert.IsTrue(WorldEventRosterSelector.BandCeilingFor(level + 1) >= WorldEventRosterSelector.BandCeilingFor(level), $"never falls at {level}");
        }

        [TestMethod]
        public void LevelCeilingFor_DoesNotRamp_ItIsTheOriginalSlotsCeiling()
        {
            foreach (var level in new[] { 0, 1, 300, 399, 400 })
                Assert.AreEqual(400, WorldEventRosterSelector.LevelCeilingFor(level), $"level {level}");

            foreach (var level in new[] { 401, 450, 600, 800 })
                Assert.AreEqual(600, WorldEventRosterSelector.LevelCeilingFor(level), $"level {level}");
        }

        [TestMethod]
        public void ResolveBandCeiling_TakesAnExplicitCapAsGiven_AndTheSentinelPerLevel()
        {
            Assert.AreEqual(400, WorldEventRosterSelector.ResolveBandCeiling(300, WorldEventRosterSelector.PerLevelBandCeiling));
            Assert.AreEqual(500, WorldEventRosterSelector.ResolveBandCeiling(450, WorldEventRosterSelector.PerLevelBandCeiling));
            Assert.AreEqual(600, WorldEventRosterSelector.ResolveBandCeiling(500, WorldEventRosterSelector.PerLevelBandCeiling));
            Assert.AreEqual(275, WorldEventRosterSelector.ResolveBandCeiling(450, 275), "a Pinnacle's explicit cap is never replaced");
            Assert.AreEqual(275, WorldEventRosterSelector.ResolveBandCeiling(100, 275));
            Assert.AreEqual(int.MaxValue, WorldEventRosterSelector.ResolveBandCeiling(450, int.MaxValue), "an explicit no-cap stays no cap");
        }

        // ---- the bands above 400 (the new behaviour) -------------------------------------------------------------

        [TestMethod]
        public void TrashBand_Above400_RampsUpToSixHundred()
        {
            // 1.0 / 1.5: [L, min(ceiling(L), ceil(1.5 L))] with ceiling(L) = min(600, 400 + 2 (L - 400)).
            Assert.AreEqual(new LevelBand(400, 400), WorldEventRosterSelector.TrashBand(400, 1.0, 1.5), "the old cap level is untouched");
            Assert.AreEqual(new LevelBand(401, 402), WorldEventRosterSelector.TrashBand(401, 1.0, 1.5), "no cliff: 401 tops at 402, not 600");
            Assert.AreEqual(new LevelBand(410, 420), WorldEventRosterSelector.TrashBand(410, 1.0, 1.5));
            Assert.AreEqual(new LevelBand(450, 500), WorldEventRosterSelector.TrashBand(450, 1.0, 1.5));
            Assert.AreEqual(new LevelBand(500, 600), WorldEventRosterSelector.TrashBand(500, 1.0, 1.5), "500 is where the ramp reaches 600");
            Assert.AreEqual(new LevelBand(600, 600), WorldEventRosterSelector.TrashBand(600, 1.0, 1.5));
            Assert.AreEqual(new LevelBand(450, 473), WorldEventRosterSelector.TrashBand(450, 1.0, 1.05), "below the ceiling the multiplier decides: ceil(472.5)");
        }

        [TestMethod]
        public void EliteBand_Above400_CollapsesIntoTheTrashBand_WithTheDefaultDials()
        {
            // With 1.25 / 1.75 the elite LOW edge (1.25 L) is past the ramp's ceiling for every level above 400, so the band
            // collapses and the narrow-band fallback hands back the trash band, whose edges are the ramp.
            Assert.AreEqual(new LevelBand(401, 402), WorldEventRosterSelector.EliteBand(401, 1.25, 1.75));
            Assert.AreEqual(new LevelBand(410, 420), WorldEventRosterSelector.EliteBand(410, 1.25, 1.75));
            Assert.AreEqual(new LevelBand(450, 500), WorldEventRosterSelector.EliteBand(450, 1.25, 1.75));
            Assert.AreEqual(new LevelBand(480, 560), WorldEventRosterSelector.EliteBand(480, 1.25, 1.75));
            Assert.AreEqual(new LevelBand(500, 600), WorldEventRosterSelector.EliteBand(500, 1.25, 1.75));
            Assert.AreEqual(new LevelBand(600, 600), WorldEventRosterSelector.EliteBand(600, 1.25, 1.75));

            for (var level = 401; level <= 600; level++)
                Assert.AreEqual(WorldEventRosterSelector.TrashBand(level, 1.0, 1.5), WorldEventRosterSelector.EliteBand(level, 1.25, 1.75), $"level {level}");
        }

        [TestMethod]
        public void EliteBand_Above400_KeepsItsOwnBand_WhenTheDialsLeaveItRoom()
        {
            // 1.02 / 1.12 at 450: low floor(459) = 459, high min(500, ceil(504)) = 500, width 41: a real elite band, not the fallback.
            Assert.AreEqual(new LevelBand(459, 500), WorldEventRosterSelector.EliteBand(450, 1.02, 1.12, 1.0, 1.5));

            // The narrow-band fallback stays: 1.02 / 1.04 at 450 is [459, 468], 9 wide, so the trash band stands in.
            Assert.AreEqual(WorldEventRosterSelector.TrashBand(450, 1.0, 1.5), WorldEventRosterSelector.EliteBand(450, 1.02, 1.04, 1.0, 1.5));
        }

        [TestMethod]
        public void EstimateFromLevels_ClampsAtSixHundred_AndAnAudienceAboveItIsSixHundred()
        {
            foreach (var (level, expected) in new[] { (450, 450), (500, 500), (600, 600), (800, 600), (1445, 600) })
            {
                var estimate = WorldEventRosterSelector.EstimateFromLevels(new[] { level });

                Assert.AreEqual(expected, estimate.MedianLevel, $"median of a lone {level}");
                Assert.AreEqual(expected, estimate.P90Level, $"p90 of a lone {level}");
                CollectionAssert.AreEqual(new[] { level }, estimate.Levels.ToArray(), "the raw levels are kept");
            }

            var mixed = WorldEventRosterSelector.EstimateFromLevels(new[] { 450, 500, 800, 900, 1200 });
            Assert.AreEqual(600, mixed.MedianLevel, "index 2 is 800, clamped");
            Assert.AreEqual(600, mixed.P90Level);
        }

        [TestMethod]
        public void PickWave_AtLevel450_ReportsTheRampedBand_AndDrawsTheWholeRoster()
        {
            // TrashBand(450) = [450, 500] is the band the slot is scaled against and the pick reports. Owner ruling 2026-12-20: it no
            // longer filters the draw, so members outside it (449, 501, 600) are drawable too.
            var family = Family(Member(1, 449), Member(2, 450), Member(3, 500), Member(4, 501), Member(5, 600));
            var estimate = new AudienceEstimate(1, 450, 450, new[] { 450 });

            var wave = WorldEventRosterSelector.PickWave(family, estimate, Theme(), 0, 0, new Random(3));

            Assert.IsTrue(wave.Trash.Count > 0);
            Assert.IsTrue(wave.Trash.All(w => w >= 1 && w <= 5));
            Assert.IsTrue(wave.Trash.Distinct().Count() > 2, "not just the members inside [450, 500]");
            Assert.AreEqual(500, wave.Band.High);
        }

        [TestMethod]
        public void PickWave_AnAudienceAboveSixHundred_IsScaledAsExactlySixHundred()
        {
            // One level-800 player: the sampled slot level clamps to 600 (the band is [600, 600]). The draw is the whole roster.
            var family = Family(Member(1, 599), Member(2, 600), Member(3, 700), Member(4, 800));
            var estimate = WorldEventRosterSelector.EstimateFromLevels(new[] { 800 });

            var wave = WorldEventRosterSelector.PickWave(family, estimate, Theme(), 0, 0, new Random(5));

            Assert.IsTrue(wave.Trash.Count > 0);
            Assert.IsTrue(wave.Trash.All(w => w >= 1 && w <= 4));
            Assert.IsTrue(wave.Trash.Distinct().Count() > 1, "700 and 800 are drawable too; the audience cap clamps the slot level, not the roster");
            Assert.IsTrue(wave.HasSlotLevels);
            Assert.IsTrue(Enumerable.Range(0, wave.Trash.Count).All(i => wave.TrashSlotLevelAt(i) == 600), "the slot level is the clamped 600, not 800");
            Assert.AreEqual(600, wave.Band.Low);
            Assert.AreEqual(600, wave.Band.High);
        }

        // ---- Hold shifts -----------------------------------------------------------------------------------------

        [TestMethod]
        public void MovedSlotLevel_ClampsAtTheOriginalSlotsCeiling()
        {
            Assert.AreEqual(600, WorldEventHoldRules.MovedSlotLevel(450, 200, -1));
            Assert.AreEqual(600, WorldEventHoldRules.MovedSlotLevel(600, 50, -1));
            Assert.AreEqual(350, WorldEventHoldRules.MovedSlotLevel(450, -100, -1));
            Assert.AreEqual(451, WorldEventHoldRules.MovedSlotLevel(401, 50, -1), "401 + 50 stays inside the 600 ceiling");

            Assert.AreEqual(400, WorldEventHoldRules.MovedSlotLevel(390, 30, -1), "a slot at or below 400 never moves past 400");
            Assert.AreEqual(400, WorldEventHoldRules.MovedSlotLevel(400, 50, -1));
        }

        // ---- the band memo's per-level default -------------------------------------------------------------------

        private static Dictionary<string, SpeciesTableDef> Tables(params (uint Wcid, int Level)[] members)
            => new Dictionary<string, SpeciesTableDef>
            {
                ["t"] = new SpeciesTableDef
                {
                    Id = "t",
                    Members = members.Select(m => new SpeciesMemberDef { Wcid = m.Wcid, Level = m.Level, Role = 0 }).ToList(),
                },
            };

        private static DungeonStatProfile Profile(int level, uint health, uint dmg)
            => new DungeonStatProfile(level, health, new Dictionary<Skill, uint> { [Skill.MeleeDefense] = 200u + (uint)level }, dmg, dmg * 2);

        [TestMethod]
        public void StandardFor_FollowsTheRamp_AboveFourHundred()
        {
            // Six level-480 members: inside L = 450's [450, 500], outside L = 401's [401, 402] and L = 400's [400, 400].
            var tables = Tables((1, 480), (2, 480), (3, 480), (4, 480), (5, 480), (6, 480));

            DungeonStatProfile Resolve(uint w) => Profile(480, 777, 55);

            Assert.IsFalse(WorldEventBandMemo.StandardFor(tables, 450, 1.0, 1.5, 1.0, Resolve).IsEmpty, "L = 450 samples up to 500");
            Assert.AreEqual(777u, WorldEventBandMemo.MedianHealthFor(tables, 450, 1.0, 1.5, Resolve));
            Assert.IsTrue(WorldEventBandMemo.StandardFor(tables, 401, 1.0, 1.5, 1.0, Resolve).IsEmpty, "L = 401 reaches only 402");
            Assert.IsTrue(WorldEventBandMemo.StandardFor(tables, 400, 1.0, 1.5, 1.0, Resolve).IsEmpty, "L = 400 keeps its [400, 400] band");
            Assert.AreEqual(0u, WorldEventBandMemo.MedianHealthFor(tables, 400, 1.0, 1.5, Resolve));

            // Level-550 members: only an L of 500 or more reaches them. (The memo keys on the table ids, so start it clean.)
            WorldEventBandMemo.Clear();

            var high = Tables((1, 550), (2, 550), (3, 550), (4, 550), (5, 550), (6, 550));

            DungeonStatProfile ResolveHigh(uint w) => Profile(550, 888, 66);

            Assert.IsTrue(WorldEventBandMemo.StandardFor(high, 450, 1.0, 1.5, 1.0, ResolveHigh).IsEmpty);
            Assert.IsFalse(WorldEventBandMemo.StandardFor(high, 500, 1.0, 1.5, 1.0, ResolveHigh).IsEmpty);
            Assert.AreEqual(888u, WorldEventBandMemo.MedianHealthFor(high, 500, 1.0, 1.5, ResolveHigh));
        }

        [TestMethod]
        public void StandardFor_At600_StopsAtSixHundred()
        {
            var tables = Tables((1, 650), (2, 650), (3, 650), (4, 650), (5, 650), (6, 650));

            DungeonStatProfile Resolve(uint w) => Profile(650, 999, 90);

            Assert.IsTrue(WorldEventBandMemo.StandardFor(tables, 600, 1.0, 1.5, 1.0, Resolve).IsEmpty, "a level-650 member is above the 600 ceiling");
            Assert.AreEqual(0u, WorldEventBandMemo.MedianHealthFor(tables, 600, 1.0, 1.5, Resolve));
        }

        [TestMethod]
        public void TheDefaultCap_IsTheSameMemoEntryAsTheExplicitPerLevelValue()
        {
            var tables = Tables((1, 480), (2, 480), (3, 480), (4, 480), (5, 480), (6, 480));

            DungeonStatProfile Resolve(uint w) => Profile(480, 777, 55);

            var viaDefault = WorldEventBandMemo.StandardFor(tables, 450, 1.0, 1.5, 1.0, Resolve);
            var viaExplicit = WorldEventBandMemo.StandardFor(tables, 450, 1.0, 1.5, 1.0, Resolve, maxHighEdge: 500);

            Assert.AreSame(viaDefault, viaExplicit, "the default resolves to 500 at level 450, the same key as an explicit 500");

            var legacyDefault = WorldEventBandMemo.StandardFor(tables, 300, 1.0, 1.5, 1.0, Resolve);
            var legacyExplicit = WorldEventBandMemo.StandardFor(tables, 300, 1.0, 1.5, 1.0, Resolve, maxHighEdge: 400);

            Assert.AreSame(legacyDefault, legacyExplicit, "the default resolves to 400 at level 300");
            Assert.AreEqual(2, WorldEventBandMemo.Counts.Standards);
        }

        [TestMethod]
        public void AnExplicitPinnacleCap_IsNotLiftedByTheRaise()
        {
            var tables = Tables((1, 300), (2, 300), (3, 300), (4, 300), (5, 300), (6, 300));

            DungeonStatProfile Resolve(uint w) => Profile(300, 4242, 90);

            // Pinnacles pass 275: a level-275 knot's band stops at 275 and misses the level-300 members.
            Assert.IsTrue(WorldEventBandMemo.StandardFor(tables, 275, 1.0, 1.5, 1.0, Resolve, maxHighEdge: 275).IsEmpty);
            Assert.AreEqual(0u, WorldEventBandMemo.MedianHealthFor(tables, 275, 1.0, 1.5, Resolve, maxHighEdge: 275));
            Assert.AreEqual(4242u, WorldEventBandMemo.MedianHealthFor(tables, 275, 1.0, 1.5, Resolve), "the same knot at World Events' default sees them");
        }

        // ---- the Threads band stays what it was ------------------------------------------------------------------

        [TestMethod]
        public void TheThreadsBand_IsStillUnclamped_AboveSixHundredToo()
        {
            // 375 * 1.15 = 431.25 -> 432, 500 * 1.15 = 575, 600 * 1.15 = 690, 800 * 1.15 = 920: no World Events ceiling anywhere.
            Assert.AreEqual(432, DungeonRosterSelector.TrashBand(375).High);
            Assert.AreEqual(575, DungeonRosterSelector.TrashBand(500).High);
            Assert.AreEqual(690, DungeonRosterSelector.TrashBand(600).High);
            Assert.AreEqual(920, DungeonRosterSelector.TrashBand(800).High);
        }

        [TestMethod]
        public void TheThreadsBandMedianHealth_TakesNoCapUnlessAskedTo()
        {
            // BandMedianHealth's default is int.MaxValue; the raise touched only WorldEventBandMemo's default.
            var tables = Tables((1, 460), (2, 460), (3, 460), (4, 460), (5, 460), (6, 460));

            Func<uint, int> levelOf = w => 460;
            Func<uint, uint> healthOf = w => 5000;

            Assert.AreEqual(5000u, DungeonRosterSelector.BandMedianHealth(tables, 400, levelOf, healthOf), "Threads at 400 reaches [400, 460]");
            Assert.AreEqual(0u, DungeonRosterSelector.BandMedianHealth(tables, 400, levelOf, healthOf, null, 400), "an explicit 400 cap still clips it");
        }

        // ---- the Threads 400 knee on the WE curve ----------------------------------------------------------------

        private static Dictionary<string, SpeciesTableDef> CurveTables()
            => new Dictionary<string, SpeciesTableDef>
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

        private static DungeonStatCurve.Anchored Curve(Dictionary<string, SpeciesTableDef> tables, double weaponAttackRate, double meleeDefenseRate)
            => new DungeonStatCurve.Anchored(
                DungeonBandStandard.Compute(tables, 326, CurveResolve,
                    new DungeonRosterBand(DungeonPopulationLimits.DefaultRosterBandLow, DungeonPopulationLimits.DefaultRosterBandHigh),
                    DungeonPopulationLimits.DefaultBandLowFloorRatio),
                326, DungeonPopulationLimits.DefaultDefenseCurveRateAbove375, DungeonPopulationLimits.DefaultMagicDefenseCurveRateAbove300,
                DungeonPopulationLimits.DefaultDamageCurveRateAbovePivot, weaponAttackRate, meleeDefenseRate);

        /// <summary>
        /// The sum of every attack skill's InitLevel median and effective median in a standard: what the WeaponAttack axis moves
        /// (every non-magic attack skill, magic ones on their own axis), summed so the check does not depend on which skills a
        /// fixture happens to carry.
        /// </summary>
        private static long AttackTotal(DungeonBandStandard standard)
            => DungeonCombatNormalizer.AttackSkills.Sum(skill => (long)standard.MedianFor(skill) + standard.EffectiveSkillMedianFor(skill));

        [TestMethod]
        public void TheKneeRates_AreTheThreadsDefaults_NotTheOldWorldEventsOnes()
        {
            Assert.AreEqual(DungeonPopulationLimits.DefaultWeaponAttackCurveRateAbove400, WorldEventBandMemo.CurveWeaponAttackRateAbove400);
            Assert.AreEqual(DungeonPopulationLimits.DefaultMeleeDefenseCurveRateAbove400, WorldEventBandMemo.CurveMeleeDefenseRateAbove400);
            Assert.AreEqual(0.33, WorldEventBandMemo.CurveWeaponAttackRateAbove400, 1e-12);
            Assert.AreEqual(0.19, WorldEventBandMemo.CurveMeleeDefenseRateAbove400, 1e-12);

            // The damage ceiling's Threads limits carry the same two rates.
            Assert.AreEqual(WorldEventBandMemo.CurveWeaponAttackRateAbove400, WorldEventDamageCeiling.ThreadsLimits.WeaponAttackCurveRateAbove400);
            Assert.AreEqual(WorldEventBandMemo.CurveMeleeDefenseRateAbove400, WorldEventDamageCeiling.ThreadsLimits.MeleeDefenseCurveRateAbove400);
        }

        [TestMethod]
        public void TheWeCurveStandard_FollowsTheThreadsKnee_AtAndAbove400()
        {
            var tables = CurveTables();
            var threads = Curve(tables, DungeonStatCurve.DefaultWeaponAttackRateAbove400, DungeonStatCurve.DefaultMeleeDefenseRateAbove400);
            var oldWe = Curve(tables, 1.0, DungeonPopulationLimits.DefaultDefenseCurveRateAbove375);

            DungeonBandStandard We(int level)
                => WorldEventBandMemo.CurveStandardFor(tables, level, 1.0, 1.5, 0.60, CurveResolve, statCurve: true);

            // At 400 the old and new curves agree (the knee starts there): nothing at or below 400 moved.
            foreach (var level in new[] { 330, 375, 400 })
            {
                Assert.AreEqual(AttackTotal(oldWe.StandardAt(level)), AttackTotal(We(level)), $"attack at {level}");
                Assert.AreEqual(oldWe.StandardAt(level).EffectiveSkillMedianFor(Skill.MeleeDefense), We(level).EffectiveSkillMedianFor(Skill.MeleeDefense), $"melee defense at {level}");
                Assert.AreEqual(oldWe.StandardAt(level).MaxBodyDamage, We(level).MaxBodyDamage, $"damage at {level}");
            }

            foreach (var level in new[] { 450, 500, 600 })
            {
                var we = We(level);
                var old = oldWe.StandardAt(level);

                // Equal to the Threads construction at its defaults...
                Assert.AreEqual(AttackTotal(threads.StandardAt(level)), AttackTotal(we), $"attack at {level}");
                Assert.AreEqual(threads.StandardAt(level).EffectiveSkillMedianFor(Skill.MeleeDefense), we.EffectiveSkillMedianFor(Skill.MeleeDefense), $"melee defense at {level}");
                Assert.AreEqual(threads.StandardAt(level).MaxBodyDamage, we.MaxBodyDamage, $"damage at {level}");

                // ...and softer than the old WE curve on both knee axes.
                Assert.IsTrue(AttackTotal(we) < AttackTotal(old), $"attack at {level} is below the old 1.0 slope");
                Assert.IsTrue(we.EffectiveSkillMedianFor(Skill.MeleeDefense) < old.EffectiveSkillMedianFor(Skill.MeleeDefense), $"melee defense at {level} is below the old 0.5 rate");
            }

            // Still rising (the knee softens, it does not flatten) from 400 through 600.
            Assert.IsTrue(AttackTotal(We(500)) > AttackTotal(We(400)));
            Assert.IsTrue(AttackTotal(We(600)) > AttackTotal(We(500)));
            Assert.IsTrue(We(500).EffectiveSkillMedianFor(Skill.MeleeDefense) > We(400).EffectiveSkillMedianFor(Skill.MeleeDefense));
            Assert.IsTrue(We(600).EffectiveSkillMedianFor(Skill.MeleeDefense) > We(500).EffectiveSkillMedianFor(Skill.MeleeDefense));
            Assert.IsTrue(We(600).MaxBodyDamage > We(500).MaxBodyDamage && We(500).MaxBodyDamage > We(400).MaxBodyDamage);
        }

        // ---- the health floor tops out at 600 --------------------------------------------------------------------

        private static uint RoundedThreadsHealth(int level, long topLevel, int ceiling)
            => (uint)Math.Round(DungeonHealthCurve.Target(level, DungeonPopulationLimits.DefaultHealthCurveAnchorLow,
                DungeonPopulationLimits.DefaultHealthCurveAnchorHigh, topLevel, ceiling));

        [TestMethod]
        public void CurveHealthTarget_IsUnchangedThroughFiveHundred_AndRisesToSixHundred()
        {
            foreach (var level in new[] { 200, 326, 375, 400, 450, 500 })
                Assert.AreEqual(RoundedThreadsHealth(level, DungeonHealthCurve.DefaultTopLevel, DungeonGemSpec.MaxRunLevel),
                    WorldEventBandMemo.CurveHealthTarget(level), $"level {level} is Threads' own value");

            Assert.IsTrue(Math.Abs(WorldEventBandMemo.CurveHealthTarget(500) - 76845.0) < 0.01 * 76845.0, "the documented level-500 value, about 76845");

            var at500 = WorldEventBandMemo.CurveHealthTarget(500);
            var at550 = WorldEventBandMemo.CurveHealthTarget(550);
            var at600 = WorldEventBandMemo.CurveHealthTarget(600);

            Assert.IsTrue(at550 > at500 && at600 > at550, $"the floor keeps rising past 500: {at500}, {at550}, {at600}");
            Assert.AreEqual(RoundedThreadsHealth(600, 600, 600), at600, "level 600 is the curve's own value at top level 600");
            Assert.AreEqual(at600, WorldEventBandMemo.CurveHealthTarget(800), "above 600 the floor is flat at the level-600 value");
            Assert.AreEqual(at600, WorldEventBandMemo.CurveHealthTarget(1445));
        }

        [TestMethod]
        public void ThreadsHealthCurve_StillStopsAtFiveHundred()
        {
            // The WE top level is its own: Threads' run ceiling and compiled top level did not move.
            Assert.AreEqual(500, DungeonGemSpec.MaxRunLevel);
            Assert.AreEqual(500, DungeonHealthCurve.DefaultTopLevel);

            var low = DungeonPopulationLimits.DefaultHealthCurveAnchorLow;
            var high = DungeonPopulationLimits.DefaultHealthCurveAnchorHigh;

            Assert.AreEqual(DungeonHealthCurve.Target(500, low, high), DungeonHealthCurve.Target(600, low, high), "Threads reads level 600 as 500");
            Assert.IsTrue(WorldEventBandMemo.CurveHealthTarget(600) > RoundedThreadsHealth(600, DungeonHealthCurve.DefaultTopLevel, DungeonGemSpec.MaxRunLevel));
        }

        [TestMethod]
        public void CurveMedianHealthFor_AboveTheRoster_IsTheCurve_AndRisesFrom500To600()
        {
            // The roster tops out at 375; above its band the median is 0, so the curve alone is the floor.
            var tables = CurveTables();

            uint Health(int level) => WorldEventBandMemo.CurveMedianHealthFor(tables, level, 1.0, 1.5, CurveResolve, statCurve: true);

            Assert.AreEqual(WorldEventBandMemo.CurveHealthTarget(500), Health(500));
            Assert.AreEqual(WorldEventBandMemo.CurveHealthTarget(600), Health(600));
            Assert.AreEqual(WorldEventBandMemo.CurveHealthTarget(600), Health(800), "800 clamps to the 600 value, not above it");
            Assert.IsTrue(Health(600) > Health(500));
        }

        // ---- source pins: the wiring the pure helpers cannot see -------------------------------------------------
        // PooledLootSourceText.Read blanks comments, so a pin cannot be satisfied by a call that survives only in a comment.

        private static int Matches(string text, string pattern) => Regex.Matches(text, pattern).Count;

        [TestMethod]
        public void TheBandHighEdges_ReadTheCeilingTheyAreGiven_NotTheAudienceCap()
        {
            var text = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventRosterSelector.cs");

            Assert.AreEqual(2, Matches(text, @"Math\.Min\(\s*ceiling,\s*\(int\)Math\.Ceiling\(level \* high\)\)"), "TrashBand and the 6-argument EliteBand");
            Assert.AreEqual(2, Matches(text, @"BandCeilingFor\(\s*Math\.Max\(\s*0,\s*(medianLevel|p90Level)\s*\)\s*\)"), "the dial-form overloads derive the ceiling from the level, once each");
            Assert.AreEqual(0, Matches(text, @"Math\.Min\(\s*MaxConsideredLevel,\s*\(int\)Math\.Ceiling\(level \* high\)\)"), "the high edge must not be the audience cap");
            Assert.AreEqual(1, Matches(text, @"return\s+TrashBand\(\s*level,\s*trashLow,\s*trashHigh,\s*ceiling\s*\)"), "the narrow-band fallback keeps the elite band's own ceiling");
        }

        [TestMethod]
        public void TheBandMemo_ResolvesThePerLevelCeilingBeforeItKeysOrMeasures()
        {
            var text = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventBandMemo.cs");

            Assert.AreEqual(4, Matches(text, @"maxHighEdge\s*=\s*WorldEventRosterSelector\.ResolveBandCeiling\(\s*level,\s*maxHighEdge\s*\)\s*;"), "StandardFor, MedianHealthFor and the two Curve* entry points");
            Assert.AreEqual(4, Matches(text, @"int\s+maxHighEdge\s*=\s*WorldEventRosterSelector\.PerLevelBandCeiling\s*\)"), "all four default to the sentinel");
            Assert.AreEqual(0, Matches(text, @"int\s+maxHighEdge\s*=\s*WorldEventRosterSelector\.MaxConsideredLevel\s*\)"));
        }

        [TestMethod]
        public void TheFinaleAudience_RemembersTheP90ItWasMovedFrom_AndTheChampionPathsReadIt()
        {
            var live = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/Objectives/HoldObjective.Live.cs");
            var roster = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventRosterSelector.cs");

            Assert.AreEqual(1, Matches(live, @"audience\.PowerSum,\s*audience\.MovedFromP90 > 0 \? audience\.MovedFromP90 : audience\.P90Level\)"));
            Assert.AreEqual(0, Matches(roster, @"EliteBand\(\s*est\.P90Level"), "PickChampion and PickFinaleBossFallback read no band: the pool is the whole roster (owner ruling 2026-12-20)");
            Assert.AreEqual(1, Matches(roster, @"if\s*\(\s*MovedFromLegacyAudience\(\s*est\s*\)\s*\)\s*level\s*=\s*Math\.Min\(\s*level,\s*LegacyBandCeiling\s*\)\s*;"), "WithUplift");
        }

        [TestMethod]
        public void ThreadsAndPinnacles_PassTheCapsTheyAlwaysDid()
        {
            var roster = PooledLootSourceText.Read("Source/ACE.Server/ThreadDungeons/DungeonRosterSelector.cs");
            var scaling = PooledLootSourceText.Read("Source/ACE.Server/Pinnacles/PinnacleScaling.cs");

            Assert.AreEqual(1, Matches(roster, @"DungeonRosterBand\?\s+band\s*=\s*null,\s*int\s+maxHighEdge\s*=\s*int\.MaxValue\)"), "Threads takes no cap by default");
            Assert.AreEqual(1, Matches(scaling, @"internal\s+const\s+int\s+BandHighEdge\s*=\s*275\s*;"));
            Assert.AreEqual(2, Matches(scaling, @"LiveProfileOf,\s*BandHighEdge\)\s*;"), "StandardFor and MedianHealthFor");
        }

        // ---- shared fixtures -------------------------------------------------------------------------------------

        private static FamilyMember Member(uint wcid, int level, int role = 0)
            => new FamilyMember { Wcid = wcid, Name = $"m{wcid}", Level = level, Role = role };

        private static FamilyDef Family(params FamilyMember[] members)
            => new FamilyDef { Id = "fam", DisplayName = "fam", Members = members.ToList() };

        private static SourceThemeDef Theme()
            => new SourceThemeDef { Id = "ambush", MaxAlive = 24, WaveCount = new ScaledCount { Base = 8, PerParticipant = 0, Cap = 8 } };
    }
}
