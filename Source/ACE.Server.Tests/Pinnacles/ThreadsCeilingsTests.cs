using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.Pinnacles;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.Pinnacles
{
    /// <summary>
    /// Owner ruling 2026-12-01: Drift spawns take the Threads runtime ceilings (magic attack 490, missile defense 720, and the
    /// Elite defense-skill ceilings) from the Threads dials themselves. Pinnacles (no options) take none.
    /// </summary>
    [TestClass]
    public class ThreadsCeilingsTests
    {
        private static readonly (double Low, double High, long Top) Dials = (DungeonHealthCurve.DefaultAnchorLow, DungeonHealthCurve.DefaultAnchorHigh, DungeonHealthCurve.DefaultTopLevel);

        private static PinnacleScalingOptions Drift() => new PinnacleScalingOptions
        {
            ThreadsCurveAboveBandEdge = true, EliteRaiseAttributes = true, ApplyThreadsCeilings = true,
        };

        private static DungeonPopulationLimits Limits(double magicAttackCap = DungeonPopulationLimits.DefaultMagicAttackSkillCap,
            double missileDefenseCap = DungeonPopulationLimits.DefaultMissileDefenseSkillCap, bool strip = true, double offset = DungeonPopulationLimits.DefaultDefenseSkillCapOffset)
            => new DungeonPopulationLimits(60, 3.0, 3.0, 8, 0.5, stripCombatTraits: strip, defenseSkillCapOffset: offset,
                magicAttackSkillCap: magicAttackCap, missileDefenseSkillCap: missileDefenseCap);

        // A level-400ish standard: magic defense median 450 (cap 550 at the +100 offset), missile defense 900 (cap 1000, so the
        // 720 missile ceiling is the lower), magic attack 900 (above the 490 ceiling).
        private static DungeonBandStandard Standard()
            => DungeonBandStandard.ForTest(
                new Dictionary<Skill, uint> { { Skill.MeleeDefense, 550 }, { Skill.MagicDefense, 400 }, { Skill.HeavyWeapons, 530 }, { Skill.WarMagic, 390 } },
                672, 510, healthRate: 0.7,
                effectiveDefenseMedians: new Dictionary<Skill, uint> { { Skill.MeleeDefense, 600 }, { Skill.MagicDefense, 450 }, { Skill.MissileDefense, 900 } },
                effectiveSkillMedians: new Dictionary<Skill, uint> { { Skill.WarMagic, 900 } });

        /// <summary>A caster with magic attack, magic defense and missile defense all far above every cap.</summary>
        private static Creature Caster()
        {
            var c = PinnacleScalingGoldenFixture.Creature();

            c.GetCreatureSkill(Skill.WarMagic, false).InitLevel = 900;
            c.GetCreatureSkill(Skill.MagicDefense, false).InitLevel = 900;

            var md = c.GetCreatureSkill(Skill.MissileDefense);
            md.AdvancementClass = SkillAdvancementClass.Trained;
            md.InitLevel = 900;

            return c;
        }

        private static uint Current(Creature c, Skill skill) => c.GetCreatureSkill(skill, false).Current;

        private static uint Raw(Creature c, Skill skill)
        {
            var s = c.GetCreatureSkill(skill, false);
            return AttributeFormula.GetFormula(c, skill, false) + s.InitLevel + s.Ranks;
        }

        // ---- the cap source is Threads' own ----

        [TestMethod]
        public void Defaults_AreThreads490And720()
        {
            Assert.AreEqual(490u, ThreadsCeilings.Defaults.MagicAttack);
            Assert.AreEqual(720u, ThreadsCeilings.Defaults.MissileDefense);
            Assert.IsTrue(ThreadsCeilings.Defaults.DefenseCap);
            Assert.AreEqual(100.0, ThreadsCeilings.Defaults.DefenseCapOffset);

            var fromDefaults = ThreadsCeilings.From(Limits());
            Assert.AreEqual(ThreadsCeilings.Defaults.MagicAttack, fromDefaults.MagicAttack);
            Assert.AreEqual(ThreadsCeilings.Defaults.MissileDefense, fromDefaults.MissileDefense);
        }

        [TestMethod]
        public void From_MatchesTheCeilingsTheThreadsBaselineApplies()
        {
            // The Threads consumer (ThreadBaselineCreature.FromStandard, the spawner's ceilings applied to a standard creature)
            // over a standard whose medians sit above every cap reads exactly the cap: ours must agree for every dial value.
            var standard = Standard();

            foreach (var (ma, mdc) in new[] { (490.0, 720.0), (450.3, 610.6), (double.NaN, double.PositiveInfinity), (700.0, 650.0) })
            {
                var limits = Limits(ma, mdc);
                var baseline = ThreadBaselineCreature.FromStandard(400, standard, limits);
                var ours = ThreadsCeilings.From(limits);

                Assert.AreEqual(baseline.MagicAttack, ours.MagicAttack, $"magic attack at dial {ma}");
                Assert.AreEqual(baseline.MissileDefense, ours.MissileDefense, $"missile defense at dial {mdc}");
            }
        }

        [TestMethod]
        public void From_ZeroOrNegative_TurnsACeilingOff_AsInThreads()
        {
            Assert.IsNull(ThreadsCeilings.From(Limits(magicAttackCap: 0)).MagicAttack);
            Assert.IsNull(ThreadsCeilings.From(Limits(magicAttackCap: -5)).MagicAttack);
            Assert.IsNull(ThreadsCeilings.From(Limits(missileDefenseCap: 0)).MissileDefense);
            Assert.IsFalse(ThreadsCeilings.From(Limits(strip: false)).DefenseCap);
            Assert.AreEqual(DungeonPopulationLimits.DefaultDefenseSkillCapOffset, ThreadsCeilings.From(Limits(offset: double.NaN)).DefenseCapOffset);
        }

        // ---- a Drift caster lands at the cap ----

        [TestMethod]
        public void DriftElite_Caster_LandsAtEveryCap()
        {
            var c = Caster();

            var notes = PinnacleScaling.ApplyScaled(c, 400, PinnacleTier.Elite, Standard(), 900, Dials, 1.0, Drift(), ThreadsCeilings.Defaults);

            var magicDefenseCap = DungeonCombatNormalizer.DefenseSkillCap(Standard(), Skill.MagicDefense, 100);
            Assert.AreEqual(550u, magicDefenseCap, "fixture: median 450 + offset 100");

            Assert.IsTrue(Raw(c, Skill.WarMagic) > 490, "fixture: raw magic attack above the cap");
            Assert.IsTrue(Raw(c, Skill.MissileDefense) > 720, "fixture: raw missile defense above the cap");
            Assert.IsTrue(Raw(c, Skill.MagicDefense) > magicDefenseCap, "fixture: raw magic defense above the cap");

            Assert.AreEqual(490u, Current(c, Skill.WarMagic), "magic attack held at the Threads 490");
            Assert.AreEqual(720u, Current(c, Skill.MissileDefense), "missile defense held at the Threads 720");
            Assert.AreEqual(magicDefenseCap, Current(c, Skill.MagicDefense), "Elite magic defense held at the Threads defense ceiling");

            StringAssert.Contains(notes, "Threads ceilings: magic attack 490, missile defense 720,");
        }

        [TestMethod]
        public void DriftBoss_GetsTheAttackAndMissileCeilings_ButNoDefenseCeilings_AsInThreads()
        {
            var c = Caster();

            PinnacleScaling.ApplyScaled(c, 400, PinnacleTier.Boss, Standard(), 900, Dials, 1.0, Drift(), ThreadsCeilings.Defaults);

            Assert.AreEqual(490u, c.MagicAttackSkillCeiling);
            Assert.AreEqual(720u, c.MissileDefenseSkillCeiling);
            Assert.IsNull(c.GetDefenseSkillCeiling(Skill.MagicDefense), "bosses are exempt from the defense-skill ceiling in Threads");
            Assert.IsTrue(Current(c, Skill.WarMagic) <= 490);
        }

        [TestMethod]
        public void DefenseCeiling_ReadsTheUnclampedEffectiveBase_AndOnlyForAnElite()
        {
            // InitLevel 530 alone is under the 550 cap; the ranks (and the attribute term) carry the effective base over it, which
            // is what the Threads decision (BandUplift.TopUpEffectiveSkillsAndCeil) measures.
            Creature Make()
            {
                var c = Caster();
                var md = c.GetCreatureSkill(Skill.MagicDefense, false);
                md.InitLevel = 530;
                md.Ranks = 50;
                return c;
            }

            var elite = Make();
            Assert.IsTrue(Raw(elite, Skill.MagicDefense) > 550, $"fixture: the effective base is above the cap (raw {Raw(elite, Skill.MagicDefense)})");

            ThreadsCeilings.Defaults.Apply(elite, PinnacleTier.Elite, Standard());
            Assert.AreEqual(550u, elite.GetDefenseSkillCeiling(Skill.MagicDefense));
            Assert.AreEqual(550u, Current(elite, Skill.MagicDefense));

            foreach (var tier in new[] { PinnacleTier.Boss, PinnacleTier.Head })
            {
                var boss = Make();
                ThreadsCeilings.Defaults.Apply(boss, tier, Standard());
                Assert.IsNull(boss.DefenseSkillCeilings, $"{tier}: exempt from the defense-skill ceiling, as Threads bosses are");
                Assert.AreEqual(490u, boss.MagicAttackSkillCeiling, $"{tier}: still takes the magic attack ceiling");
                Assert.AreEqual(720u, boss.MissileDefenseSkillCeiling, $"{tier}: still takes the missile defense ceiling");
            }
        }

        [TestMethod]
        public void TheCeilingsAreTheLastWrite_AfterTheTierStep()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/Pinnacles/PinnacleScaling.cs");
            var body = PooledLootSourceText.MethodBody(src, "internal static string ApplyScaled(");

            Assert.IsTrue(Regex.IsMatch(body,
                    @"var\s+tierNotes\s*=\s*ApplyTier\([^;]*\);[^;]*?var\s+ceilingNotes\s*=\s*ceilings\.HasValue\s*\?\s*ceilings\.Value\.Apply\(creature,\s*tier,\s*standard\)\s*:\s*"""";"),
                "the ceilings follow every skill writer, as in the Threads spawner");

            StringAssert.Contains(src, "ThreadsCeilings.From(ThreadDungeonSpawner.ReadLimits(GroupScaling.Solo))", "the live Threads dials, a solo run's limits");
        }

        // ---- Pinnacles unchanged ----

        [TestMethod]
        public void CeilingsFor_NoOptionsOrDialOff_IsNone_AndNeverReadsTheDials()
        {
            var reads = 0;
            ThreadsCeilings Live() { reads++; return ThreadsCeilings.Defaults; }

            Assert.IsNull(PinnacleScaling.CeilingsFor(null, Live), "every Pinnacle");
            Assert.IsNull(PinnacleScaling.CeilingsFor(new PinnacleScalingOptions { ThreadsCurveAboveBandEdge = true, EliteRaiseAttributes = true }, Live), "dial off");
            Assert.AreEqual(0, reads);

            Assert.AreEqual(490u, PinnacleScaling.CeilingsFor(Drift(), Live)?.MagicAttack);
            Assert.AreEqual(1, reads);
        }

        [TestMethod]
        public void Pinnacle_NoCeilings_CasterKeepsItsSkills()
        {
            var c = Caster();
            var before = Raw(c, Skill.WarMagic);

            var notes = PinnacleScaling.ApplyScaled(c, 400, PinnacleTier.Elite, Standard(), 900, Dials, 1.0, null);

            Assert.IsNull(c.MagicAttackSkillCeiling);
            Assert.IsNull(c.MissileDefenseSkillCeiling);
            Assert.IsNull(c.DefenseSkillCeilings);
            Assert.IsTrue(Current(c, Skill.WarMagic) >= before, "uncapped");
            Assert.IsFalse(notes.Contains("Threads ceilings"), "the Pinnacle log text is unchanged");
            Assert.IsNull(c.MeleeDefenseBandCap);
        }

        // ---- the melee defense band cap (ThreadDungeonSpawner.ApplyMeleeDefenseBandCap) ----

        [TestMethod]
        public void Elite_BelowTheMeleeCap_StillGetsTheBandCap_AsTheWeaponBound()
        {
            var c = Caster();
            c.GetCreatureSkill(Skill.MeleeDefense, false).InitLevel = 100;

            var cap = DungeonCombatNormalizer.DefenseSkillCap(Standard(), Skill.MeleeDefense, 100);
            Assert.AreEqual(700u, cap, "fixture: median 600 + offset 100");
            Assert.IsTrue(Raw(c, Skill.MeleeDefense) < cap, "fixture: the skill is under the cap, so no ceiling is written");

            ThreadsCeilings.Defaults.Apply(c, PinnacleTier.Elite, Standard());

            Assert.IsNull(c.GetDefenseSkillCeiling(Skill.MeleeDefense), "no melee ceiling: the skill is under the cap");
            Assert.AreEqual(cap, c.MeleeDefenseBandCap);
            Assert.AreEqual(cap, c.GetMeleeDefenseWeaponBound(), "the weapon's melee defense lift is bounded at the cap");

            var stripOff = Caster();
            stripOff.GetCreatureSkill(Skill.MeleeDefense, false).InitLevel = 100;
            ThreadsCeilings.From(Limits(strip: false)).Apply(stripOff, PinnacleTier.Elite, Standard());
            Assert.IsNull(stripOff.GetMeleeDefenseWeaponBound(), "strip switch off: no band cap, as in Threads");
        }

        [TestMethod]
        public void Boss_GetsNoMeleeBandCap()
        {
            foreach (var tier in new[] { PinnacleTier.Boss, PinnacleTier.Head })
            {
                var c = Caster();
                c.GetCreatureSkill(Skill.MeleeDefense, false).InitLevel = 100;

                ThreadsCeilings.Defaults.Apply(c, tier, Standard());

                Assert.IsNull(c.MeleeDefenseBandCap, $"{tier}");
                Assert.IsNull(c.GetMeleeDefenseWeaponBound(), $"{tier}");
            }
        }

        // ---- one full read per dial change, not per creature ----

        private static readonly ThreadsCeilingDials DialsA = new ThreadsCeilingDials(490, 720, true, 100);

        [TestMethod]
        public void Memo_NGets_OneFullRead_AndADialChangeReadsAgain()
        {
            var memo = new ThreadsCeilingsMemo();
            var dials = DialsA;
            var full = 0;

            for (var i = 0; i < 50; i++)
                Assert.AreEqual(490u, memo.Get(() => dials, () => { full++; return ThreadsCeilings.Defaults; }, _ => Assert.Fail("no failure")).MagicAttack);

            Assert.AreEqual(1, full, "50 spawns, one full read");
            Assert.AreEqual(1, memo.FullReads);

            dials = DialsA with { MagicAttackCap = 450 };
            var changed = memo.Get(() => dials, () => { full++; return new ThreadsCeilings(450, 720, true, 100); }, _ => Assert.Fail("no failure"));

            Assert.AreEqual(2, full, "a changed dial reads again");
            Assert.AreEqual(450u, changed.MagicAttack);
        }

        [TestMethod]
        public void Memo_AFailureIsNotCached_LogsOnce_AndRetries()
        {
            var memo = new ThreadsCeilingsMemo();
            var full = 0;
            var logged = 0;
            var fail = true;

            ThreadsCeilings Full()
            {
                full++;
                if (fail)
                    throw new InvalidOperationException("dial store down");
                return new ThreadsCeilings(400, 700, true, 100);
            }

            for (var i = 0; i < 3; i++)
                Assert.AreEqual(ThreadsCeilings.Defaults.MagicAttack, memo.Get(() => DialsA, Full, _ => logged++).MagicAttack, "the Threads defaults");

            Assert.AreEqual(3, full, "every spawn retries the read: the failure is not cached");
            Assert.AreEqual(1, logged, "logged once, not once per spawn");

            fail = false;
            Assert.AreEqual(400u, memo.Get(() => DialsA, Full, _ => logged++).MagicAttack, "a later success is used");
            Assert.AreEqual(400u, memo.Get(() => DialsA, Full, _ => logged++).MagicAttack);
            Assert.AreEqual(4, full, "and then held");

            fail = true;
            memo.Get(() => DialsA with { MissileDefenseCap = 600 }, Full, _ => logged++);
            Assert.AreEqual(2, logged, "a new failure after a success is logged again");
        }

        [TestMethod]
        public void LiveThreadsCeilings_NCalls_OneFullRead()
        {
            var originalDials = PinnacleScaling.ReadCeilingDials;
            var originalFull = PinnacleScaling.ReadThreadsCeilings;
            var full = 0;

            // Unique dials, so the static memo cannot already hold this key from another test.
            var dials = new ThreadsCeilingDials(491.25, 721.25, true, 101.25);

            try
            {
                PinnacleScaling.ReadCeilingDials = () => dials;
                PinnacleScaling.ReadThreadsCeilings = () => { full++; return new ThreadsCeilings(491, 721, true, 101.25); };

                for (var i = 0; i < 25; i++)
                    Assert.AreEqual(491u, PinnacleScaling.LiveThreadsCeilings().MagicAttack);

                Assert.AreEqual(1, full, "25 Drift spawns, one ReadLimits");
            }
            finally
            {
                PinnacleScaling.ReadCeilingDials = originalDials;
                PinnacleScaling.ReadThreadsCeilings = originalFull;
            }
        }

        [TestMethod]
        public void LiveThreadsCeilings_PropertyManagerThrows_ReturnsTheThreadsDefaults()
        {
            // Both read sites are driven through their seams with delegates that throw, standing in for a PropertyManager read
            // that cannot reach the config store. Independent of what other test classes seeded or initialized.
            var originalDials = PinnacleScaling.ReadCeilingDials;
            var originalFull = PinnacleScaling.ReadThreadsCeilings;

            static void AssertDefaults(ThreadsCeilings result, string site)
            {
                Assert.AreEqual(ThreadsCeilings.Defaults.MagicAttack, result.MagicAttack, site);
                Assert.AreEqual(ThreadsCeilings.Defaults.MissileDefense, result.MissileDefense, site);
                Assert.AreEqual(ThreadsCeilings.Defaults.DefenseCap, result.DefenseCap, site);
                Assert.AreEqual(ThreadsCeilings.Defaults.DefenseCapOffset, result.DefenseCapOffset, site);
            }

            try
            {
                // site 1: the raw dial read (PinnacleTunables.ThreadsCeilingDials) throws
                PinnacleScaling.ReadCeilingDials = () => throw new NullReferenceException("config store unavailable");
                PinnacleScaling.ReadThreadsCeilings = () => { Assert.Fail("the full read is not reached when the dial read throws"); return default; };

                AssertDefaults(PinnacleScaling.LiveThreadsCeilings(), "dial read throws");

                // site 2: the full read (ReadLimits) throws. Unique dials, so the static memo cannot answer from a cached key.
                var full = 0;
                PinnacleScaling.ReadCeilingDials = () => new ThreadsCeilingDials(492.5, 722.5, true, 102.5);
                PinnacleScaling.ReadThreadsCeilings = () => { full++; throw new NullReferenceException("config store unavailable"); };

                AssertDefaults(PinnacleScaling.LiveThreadsCeilings(), "full read throws");
                AssertDefaults(PinnacleScaling.LiveThreadsCeilings(), "full read throws again");
                Assert.AreEqual(2, full, "the failure is not cached: the next call retries");
            }
            finally
            {
                PinnacleScaling.ReadCeilingDials = originalDials;
                PinnacleScaling.ReadThreadsCeilings = originalFull;
            }
        }

        [TestMethod]
        public void LiveThreadsCeilings_GoesThroughTheMemo_WithTheLiveReaders()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/Pinnacles/PinnacleScaling.cs");

            StringAssert.Contains(src, "internal static Func<ThreadsCeilingDials> ReadCeilingDials = PinnacleTunables.ThreadsCeilingDials;");
            StringAssert.Contains(src, "internal static Func<ThreadsCeilings> ReadThreadsCeilings = () => ThreadsCeilings.From(ThreadDungeonSpawner.ReadLimits(GroupScaling.Solo));");
            Assert.IsTrue(Regex.IsMatch(src, @"internal\s+static\s+ThreadsCeilings\s+LiveThreadsCeilings\(\)\s*=>\s*CeilingsMemo\.Get\(ReadCeilingDials,\s*ReadThreadsCeilings,"),
                "every live read goes through the memo");
        }
    }
}
