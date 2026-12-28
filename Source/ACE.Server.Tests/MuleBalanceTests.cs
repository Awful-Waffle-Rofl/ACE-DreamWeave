using System;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Factories.Tables;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The balance layer over the mule level curve (owner ruling 2026-12-20, <see cref="MuleBalance"/>): the Missile row's hits-to-kill, a
    /// MissileCaster's body, the pure Caster's casts-to-kill ceiling and the hybrids' spell factor. The expected numbers in the golden
    /// tests are the values master held BEFORE the layer (MaxHealth 180 / 2274 / 10499 and DamageVal 40 / 120 / 610 of the Missile row at
    /// levels 50 / 150 / 300, the Caster row's 166 / 1648 / 12458 MaxHealth), read from the quick tourney of 2026-12-20 on master, so a
    /// test comparing the layer with itself cannot pass them. The climb (MuleCurveClimb, owner ruling 2026-12-23) has since raised some of
    /// the rows underneath; each golden value it moved is restated with its hand computation, and the layer's factor on it is the same.
    /// The balance shape on top (owner ruling 2026-12-23) has its own class, MuleBalanceShapeTests; it replaces the Missile health this
    /// layer's factor gives from level 75 and scales it past 300, so the factor's own values are read on the unshaped row here.
    ///
    /// Needs no PropertyManager key (the Focus key is a seam), no database and no dat file.
    /// </summary>
    [TestClass]
    public class MuleBalanceTests
    {
        private const double PerPoint = 0.0015;

        // the mean damage of one Flame Bolt projectile at tiers 1..8 (the shape of the real ladder: I 23 ... VII 152, Incantation 173)
        private static readonly double[] RealisticFlame = { 23, 39, 63, 79, 102, 126, 152, 173 };

        // a Volley-like spell: the pure casters' first bolt in the quick tourney is a Volley priced as ONE projectile, about 0.4 of a bolt
        private static readonly double[] VolleyLike = { 9, 16, 25, 31, 41, 50, 61, 70 };

        [TestInitialize]
        public void Init() => UseLadders();

        [TestCleanup]
        public void Cleanup() => MuleSpellDamage.ResetSeams();

        private static void UseLadders()
        {
            MuleSpellDamage.PerFocusPoint = () => PerPoint;
            MuleSpellDamage.MeanOf = id =>
            {
                var ladder = SpellLevelProgression.GetSpellLevels((SpellId)id);

                if (ladder == null)
                    return null;

                var index = ladder.IndexOf((SpellId)id);

                if (ReferenceEquals(ladder, SpellLevelProgression.FlameBolt))
                    return RealisticFlame[index];

                return ReferenceEquals(ladder, SpellLevelProgression.FrostBolt) ? VolleyLike[index] : (double?)null;
            };
        }

        private static int Rung(System.Collections.Generic.List<SpellId> ladder, int tier) => (int)ladder[tier - 1];

        /// <summary>What one cast at the curve's tier for <paramref name="level"/> deals, all in: the bolt x the Focus mod x the multiplier.</summary>
        private static double Total(System.Collections.Generic.List<SpellId> ladder, double[] means, int level, bool hybrid)
        {
            var tier = MuleLevelCurve.Row(MuleArchetype.Caster, level).SpellTier;

            return means[tier - 1] * MuleSpellDamage.FocusMod(level, PerPoint) * MuleSpellDamage.Multiplier(Rung(ladder, tier), level, PerPoint, hybrid);
        }

        // ---- the Missile row's hits-to-kill ------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_Missile_health_factor_leaves_levels_50_and_150_at_masters_health_and_raises_level_300()
        {
            // golden values: master's Missile row (MaxHealth, DamageVal) at the three tourney levels
            MuleCurveRow Unshaped(int level) => MuleLevelCurve.UnshapedRow(MuleArchetype.Missile, level);

            Assert.AreEqual(180, MuleLevelCurve.Row(MuleArchetype.Missile, 50).MaxHealth, "unchanged below level 150");
            Assert.AreEqual(2274, Unshaped(150).MaxHealth, "the ramp starts AT level 150");
            Assert.AreEqual(33597, Unshaped(300).MaxHealth, "10499 x 3.2 at level 300");

            // master's 40 and 120, each inside a climb: (36, 40) to (96, 55) is 43.5 at 50; (136, 120) to (186, 165) is 132.6 at 150
            Assert.AreEqual(44, MuleLevelCurve.Row(MuleArchetype.Missile, 50).DamageVal);
            Assert.AreEqual(133, Unshaped(150).DamageVal);
            Assert.AreEqual(610, Unshaped(300).DamageVal, "the health factor does not change Missile damage");

            var before = 10499 / 610.0;
            var after = Unshaped(300).MaxHealth / 610.0;

            Assert.AreEqual(17.21, before, 0.01, "the hits-to-kill master held at level 300");
            Assert.AreEqual(before * 3.2, after, before * 0.001, "and the layer raises it 3.2 times");

            // the balance shape on top (MuleBalance.MissileHealthShape, MissileDamageShape): less health, more damage
            Assert.AreEqual(1650, MuleLevelCurve.Row(MuleArchetype.Missile, 150).MaxHealth);
            Assert.AreEqual(640, MuleLevelCurve.Row(MuleArchetype.Missile, 150).DamageVal);
            Assert.AreEqual(16500, MuleLevelCurve.Row(MuleArchetype.Missile, 300).MaxHealth);
            Assert.AreEqual(1450, MuleLevelCurve.Row(MuleArchetype.Missile, 300).DamageVal);
        }

        [TestMethod]
        public void The_Missile_hits_to_kill_holds_past_the_ramp_to_the_level_ceiling_because_health_still_follows_damage()
        {
            var at300 = MuleLevelCurve.Row(MuleArchetype.Missile, 300);
            var target = at300.MaxHealth / (double)at300.DamageVal;

            for (var level = 300; level <= MuleLevelCurve.MaxLevel; level += 11)
            {
                var r = MuleLevelCurve.Row(MuleArchetype.Missile, level);

                Assert.AreEqual(target, r.MaxHealth / (double)r.DamageVal, target * 0.02, $"Missile L{level}");
            }

            var last = MuleLevelCurve.Row(MuleArchetype.Missile, MuleLevelCurve.MaxLevel);

            Assert.AreEqual(target, last.MaxHealth / (double)last.DamageVal, target * 0.02, "the last level");
            Assert.IsTrue(last.MaxHealth > at300.MaxHealth, "and the health really grew");
        }

        [TestMethod]
        public void The_Missile_health_never_falls_with_the_level_and_the_factor_is_one_up_to_level_150()
        {
            var previous = 0;

            for (var level = 1; level <= MuleLevelCurve.MaxLevel; level++)
            {
                var health = MuleLevelCurve.Row(MuleArchetype.Missile, level).MaxHealth;

                Assert.IsTrue(health >= previous, $"Missile L{level}");
                previous = health;
            }

            Assert.AreEqual(1.0, MuleBalance.MissileHealthFactor(1), 0.0);
            Assert.AreEqual(1.0, MuleBalance.MissileHealthFactor(150), 0.0);
            Assert.AreEqual(3.2, MuleBalance.MissileHealthFactor(300), 1e-12);
            Assert.AreEqual(3.2, MuleBalance.MissileHealthFactor(1445), 1e-12, "held past the ramp");
        }

        [TestMethod]
        public void A_MissileCaster_reads_the_Caster_body_with_the_health_factor_and_nothing_else_changed()
        {
            // golden values: master's Caster row MaxHealth at levels 50 / 150 / 300 was 166 / 1648 / 12458, and a MissileCaster read it unchanged.
            // The climb moved the last two: (106, 720) to (156, 2200) is 2022 at 150; (266, 12250) to (306, 12792) is 12711 at 300. The
            // balance shape then draws (106, 720) to (246, 10154), which is 3685 at 150
            Assert.AreEqual(194, MuleLevelCurve.Row(MuleArchetype.MissileCaster, 50).MaxHealth, "166 x (1 + 1 x 50/300)");
            Assert.AreEqual(5528, MuleLevelCurve.Row(MuleArchetype.MissileCaster, 150).MaxHealth, "3685 x 1.5 = 5527.5");
            Assert.AreEqual(25422, MuleLevelCurve.Row(MuleArchetype.MissileCaster, 300).MaxHealth, "12711 x 2");

            foreach (var level in new[] { 1, 50, 150, 300, 1000 })
            {
                var caster = MuleLevelCurve.Row(MuleArchetype.Caster, level);
                var hybrid = MuleLevelCurve.Row(MuleArchetype.MissileCaster, level);

                Assert.AreEqual(caster with { MaxHealth = hybrid.MaxHealth }, hybrid, $"L{level}: only MaxHealth differs");
                Assert.AreEqual(caster, MuleLevelCurve.Row(MuleArchetype.MeleeCaster, level), $"L{level}: a MeleeCaster is the plain Caster row");
                Assert.IsTrue(hybrid.MaxHealth >= caster.MaxHealth);
            }
        }

        // ---- the pure Caster's casts to kill -----------------------------------------------------------------------------------------

        [TestMethod]
        public void A_pure_casters_cast_kills_an_equal_level_Caster_mule_within_the_ceiling_at_every_level_for_a_bolt_and_for_a_Volley()
        {
            foreach (var (ladder, means) in new[] { (SpellLevelProgression.FlameBolt, RealisticFlame), (SpellLevelProgression.FrostBolt, VolleyLike) })
            {
                for (var level = 1; level <= MuleLevelCurve.MaxLevel; level++)
                {
                    var health = (double)MuleLevelCurve.Row(MuleArchetype.Caster, level).MaxHealth;
                    var casts = health / Total(ladder, means, level, hybrid: false);

                    Assert.IsTrue(casts <= MuleBalance.CastsToKillCeiling(level) + 1e-9, $"level {level}: {casts:0.##} casts to kill, the ceiling is {MuleBalance.CastsToKillCeiling(level):0.##}");
                }
            }
        }

        [TestMethod]
        public void The_Volley_like_casters_casts_to_kill_at_50_150_and_300_sit_at_the_ceiling_not_far_under_it()
        {
            // a spell weaker than the floor is lifted TO it (master took about 3.6 / 16.5 / 79.6 casts of the tourney's Volley at these levels)
            foreach (var (level, ceiling) in new[] { (50, 2.5), (150, 14.3), (300, 32.0) })
            {
                var health = (double)MuleLevelCurve.Row(MuleArchetype.Caster, level).MaxHealth;
                var casts = health / Total(SpellLevelProgression.FrostBolt, VolleyLike, level, hybrid: false);

                Assert.AreEqual(ceiling, MuleBalance.CastsToKillCeiling(level), 1e-9, $"level {level}");
                Assert.IsTrue(casts <= ceiling + 1e-9, $"level {level}: {casts:0.##} casts");
                Assert.IsTrue(casts >= ceiling * 0.5, $"level {level}: {casts:0.##} casts is not absurdly low either");
            }

            // and the level-300 figure is within half again of Melee's hits-to-kill (22.1: 22000 health over a 996 damage hit)
            var melee300 = MuleLevelCurve.Row(MuleArchetype.Melee, 300);
            var meleeHits = melee300.MaxHealth / (double)melee300.DamageVal;

            Assert.IsTrue(MuleBalance.CastsToKillCeiling(300) <= meleeHits * 1.5, $"the ceiling {MuleBalance.CastsToKillCeiling(300)} against Melee's {meleeHits:0.##} hits");
        }

        [TestMethod]
        public void A_casts_total_never_falls_with_the_level_even_where_the_ceiling_binds()
        {
            foreach (var hybrid in new[] { false, true })
            {
                var previous = 0.0;

                for (var level = 1; level <= MuleLevelCurve.MaxLevel; level++)
                {
                    var total = Total(SpellLevelProgression.FrostBolt, VolleyLike, level, hybrid);
                    var tier = MuleLevelCurve.Row(MuleArchetype.Caster, level).SpellTier;
                    var lastTier = MuleLevelCurve.Row(MuleArchetype.Caster, Math.Max(1, level - 1)).SpellTier;

                    // the focus mod climbs with the level; a tier change swaps the bolt, which the multiplier meets at the tier start (never below)
                    if (tier == lastTier)
                        Assert.IsTrue(total >= previous - 1e-9, $"level {level} (hybrid {hybrid}): {total:0.###} fell below {previous:0.###}");

                    previous = total;
                }
            }
        }

        // ---- the hybrids' spells -----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_hybrids_spell_takes_the_hybrid_factor_where_the_ceiling_does_not_bind_and_a_pure_casters_does_not()
        {
            // level 50, a Flame Bolt: well above the floor, so the factor alone moves it
            var id = Rung(SpellLevelProgression.FlameBolt, MuleLevelCurve.Row(MuleArchetype.Caster, 50).SpellTier);
            var pure = MuleSpellDamage.Multiplier(id, 50, PerPoint, hybrid: false);
            var hybrid = MuleSpellDamage.Multiplier(id, 50, PerPoint, hybrid: true);

            Assert.IsTrue(pure >= 1.0);
            Assert.AreEqual(MuleBalance.HybridSpellFactor, hybrid / pure, 1e-9);
            Assert.AreEqual(1.6, MuleBalance.HybridSpellFactor, 0.0);

            // the default argument is the pure caster
            Assert.AreEqual(pure, MuleSpellDamage.Multiplier(id, 50, PerPoint), 0.0);
        }

        [TestMethod]
        public void The_mule_passes_the_hybrid_flag_from_its_archetype_to_the_multiplier()
        {
            var body = ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule_SpellDamage.cs");

            StringAssert.Matches(body, new System.Text.RegularExpressions.Regex(@"MuleSpellDamage\.Multiplier\(spellId,\s*level,\s*perPoint,\s*Archetype\?\.IsHybrid\(\)\s*==\s*true\)"));
        }

        // ---- the dials ---------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_ceiling_and_the_factors_have_the_shape_the_doc_states()
        {
            Assert.AreEqual(2.5, MuleBalance.CastsToKillCeiling(1), 1e-12);
            Assert.AreEqual(2.5, MuleBalance.CastsToKillCeiling(50), 1e-12);
            Assert.AreEqual(14.3, MuleBalance.CastsToKillCeiling(150), 1e-12);
            Assert.AreEqual(32.0, MuleBalance.CastsToKillCeiling(200), 1e-12);
            Assert.AreEqual(32.0, MuleBalance.CastsToKillCeiling(1445), 1e-12);

            var last = 0.0;

            for (var level = 1; level <= 400; level++)
            {
                var c = MuleBalance.CastsToKillCeiling(level);

                Assert.IsTrue(c >= last, $"level {level}");
                last = c;
            }

            Assert.AreEqual(1.0, MuleBalance.MissileCasterHealthFactor(0), 0.0);
            Assert.AreEqual(2.0, MuleBalance.MissileCasterHealthFactor(300), 1e-12);
            Assert.AreEqual(2.0, MuleBalance.MissileCasterHealthFactor(1445), 1e-12);
        }
    }
}
