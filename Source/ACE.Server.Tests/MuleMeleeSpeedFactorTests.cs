using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A melee mule's per-hit damage follows its attack cycle (FightingMule.MeleeHitDamage, MuleAttackCycle): a slower form hits harder per
    /// swing, a faster one lighter, clamped to a tenth and a double, recomputed on every ApplyLevel from the BASE quickness, and applied to
    /// melee only. The cycle is a seam, so no dat file is read.
    /// </summary>
    [TestClass]
    public class MuleMeleeSpeedFactorTests
    {
        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestCleanup]
        public void Cleanup() => FightingMule.ResetSeams();

        private static FightingMule Melee(Player owner, int level)
        {
            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, MuleArchetype.Melee, null, null, Array.Empty<int>());
            var mule = new FightingMule(shaped, new ObjectGuid(0x7E630000 + (uint)level));
            mule.P_PetOwner = owner;
            FightingMule.EnterWorldSeam = _ => false;
            mule.InitAsCombatMule(owner, MuleArchetype.Melee, 35134, level);
            return mule;
        }

        private static int Hit(FightingMule mule) => mule.Biota.PropertiesBodyPart.Values.Max(p => p.DVal);

        [TestMethod]
        public void A_slow_form_hits_in_proportion_harder_and_a_fast_one_lighter()
        {
            var owner = FightingMuleTestKit.BarePlayer(9821);
            var reference = MuleAttackCycle.ReferenceCycle(80);
            var row = MuleLevelCurve.Row(MuleArchetype.Melee, 80);

            FightingMule.AttackCycleOf = (_, _) => reference;
            Assert.AreEqual(row.DamageVal, Hit(Melee(owner, 80)), "a form at the reference cycle hits the curve's DamageVal");

            FightingMule.AttackCycleOf = (_, _) => reference * 1.4;
            Assert.AreEqual((int)Math.Round(row.DamageVal * 1.4, MidpointRounding.AwayFromZero), Hit(Melee(owner, 80)), "40% slower hits 40% harder");

            FightingMule.AttackCycleOf = (_, _) => reference * 0.8;
            Assert.AreEqual((int)Math.Round(row.DamageVal * 0.8, MidpointRounding.AwayFromZero), Hit(Melee(owner, 80)), "20% faster hits 20% lighter");

            FightingMule.AttackCycleOf = (_, _) => reference * 0.2;
            Assert.AreEqual((int)Math.Round(row.DamageVal * 0.2, MidpointRounding.AwayFromZero), Hit(Melee(owner, 80)), "a triple-strike swarm, five times faster per hit, hits for a fifth");
        }

        [TestMethod]
        public void The_factor_clamp_holds_in_the_mule_not_only_in_the_helper()
        {
            var owner = FightingMuleTestKit.BarePlayer(9822);
            var row = MuleLevelCurve.Row(MuleArchetype.Melee, 80);

            FightingMule.AttackCycleOf = (_, _) => 1000.0;
            Assert.AreEqual(row.DamageVal * 2, Hit(Melee(owner, 80)), "a form 500x slower than the reference is held at double");

            FightingMule.AttackCycleOf = (_, _) => 0.001;
            Assert.AreEqual((int)Math.Round(row.DamageVal * 0.1, MidpointRounding.AwayFromZero), Hit(Melee(owner, 80)), "a form a thousand times faster is held at a tenth");
        }

        [TestMethod]
        public void A_form_whose_cycle_cannot_be_computed_hits_the_curves_damage_unscaled()
        {
            var owner = FightingMuleTestKit.BarePlayer(9823);

            FightingMule.AttackCycleOf = (_, _) => null;

            Assert.AreEqual(MuleLevelCurve.Row(MuleArchetype.Melee, 80).DamageVal, Hit(Melee(owner, 80)));
        }

        [TestMethod]
        public void The_damage_is_recomputed_on_every_level_from_that_levels_row()
        {
            var owner = FightingMuleTestKit.BarePlayer(9824);
            var asked = new List<uint>();

            FightingMule.AttackCycleOf = (_, quickness) => { asked.Add(quickness); return MuleAttackCycle.ReferenceCycle(60) * 1.5; };

            var mule = Melee(owner, 60);
            var atSixty = Hit(mule);

            mule.ApplyLevel(150);
            var atHundredFifty = Hit(mule);

            Assert.IsTrue(atHundredFifty > atSixty, "the higher level's row");
            Assert.AreEqual((int)Math.Round(MuleLevelCurve.Row(MuleArchetype.Melee, 150).DamageVal * MuleAttackCycle.Factor(MuleAttackCycle.ReferenceCycle(60) * 1.5, 150), MidpointRounding.AwayFromZero), atHundredFifty);

            // the quickness the cycle is read at is each level's BASE quickness
            CollectionAssert.AreEqual(new[] { (uint)MuleLevelCurve.Row(MuleArchetype.Melee, 60).Quickness, (uint)MuleLevelCurve.Row(MuleArchetype.Melee, 150).Quickness }, asked);

            mule.ApplyLevel(60);
            Assert.AreEqual(atSixty, Hit(mule), "back at the old level, the old damage: nothing compounds");
        }

        [TestMethod]
        public void A_quickness_buff_is_not_compensated_the_cycle_is_read_at_the_base_attribute()
        {
            var owner = FightingMuleTestKit.BarePlayer(9825);
            var asked = new List<uint>();
            FightingMule.AttackCycleOf = (_, quickness) => { asked.Add(quickness); return 3.0; };

            var mule = Melee(owner, 100);
            var row = MuleLevelCurve.Row(MuleArchetype.Melee, 100);

            // a Swift Killer or quickness aura: the creature's CURRENT quickness rises well above the base
            mule.Attributes[PropertyAttribute.Quickness].Ranks = 200;
            Assert.IsTrue(mule.Quickness.Current > (uint)row.Quickness, "fixture: the current quickness is buffed");

            var before = Hit(mule);
            asked.Clear();

            // ApplyLevel restamps the base attributes (and so clears a rank bonus); the hit of the buffed mule is what MeleeHitDamage answers now
            Assert.AreEqual(before, mule.MeleeHitDamage(row), "the hit does not move with the buff");
            CollectionAssert.AreEqual(new[] { (uint)row.Quickness }, asked, "the cycle is asked at the stamped base quickness, never the buffed one");
        }

        [TestMethod]
        public void The_live_cycle_reads_the_quickness_it_is_handed_never_the_creatures_current()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule_MeleeWeapon.cs"), "private double? LiveAttackCycle(uint quickness)");

            Assert.IsTrue(Regex.IsMatch(body, @"BaseAnimSpeed\(quickness,\s*defaultSpeed\)"), "the animation speed comes from the base quickness argument and the default weapon speed");
            Assert.IsFalse(body.Contains("Quickness.Current"), "an enchanted quickness is earned speed and is not compensated");
            Assert.IsFalse(body.Contains("GetAnimSpeed"), "GetAnimSpeed folds in class-ability and monster-effect multipliers");
        }

        [TestMethod]
        public void A_form_that_cannot_fight_is_not_scaled_and_a_missile_or_caster_never_asks_for_a_cycle()
        {
            var owner = FightingMuleTestKit.BarePlayer(9826);
            FightingMule.AttackCycleOf = (_, _) => throw new AssertFailedException("only a melee mule asks for an attack cycle");

            foreach (var archetype in new MuleArchetype?[] { MuleArchetype.Missile, MuleArchetype.Caster, null })
            {
                var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, archetype, null, null, Array.Empty<int>());
                var mule = new FightingMule(shaped, new ObjectGuid(0x7E640000 + (uint)(archetype ?? MuleArchetype.Melee) + (archetype == null ? 9u : 0u)));
                mule.P_PetOwner = owner;
                FightingMule.EnterWorldSeam = _ => false;
                mule.InitAsCombatMule(owner, archetype, 35135, 70);

                var row = MuleLevelCurve.Row(archetype ?? MuleArchetype.Melee, 70);
                Assert.AreEqual(row.DamageVal, Hit(mule), $"{archetype?.ToString() ?? "no archetype"}: the curve's DamageVal, unscaled");
            }
        }

        // ---- the shaped weenie -----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Shape_names_the_donor_weapon_as_one_Wield_row_for_a_melee_form_only()
        {
            var melee = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, MuleArchetype.Melee, null, null, Array.Empty<int>(), 884001);

            var row = melee.PropertiesCreateList.Single();
            Assert.AreEqual(884001u, row.WeenieClassId);
            Assert.AreEqual(DestinationType.Wield, row.DestinationType);
            Assert.IsTrue(melee.PropertiesBool[PropertyBool.ScaleWieldedToBody], "the weapon is scaled with the shrunk body");

            var unarmed = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, MuleArchetype.Melee, null, null, Array.Empty<int>());
            Assert.AreEqual(0, unarmed.PropertiesCreateList.Count);
            Assert.IsFalse(unarmed.PropertiesBool.ContainsKey(PropertyBool.ScaleWieldedToBody));

            foreach (var other in new MuleArchetype?[] { MuleArchetype.Caster, null })
            {
                var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, other, null, null, Array.Empty<int>(), 884001);
                Assert.AreEqual(0, shaped.PropertiesCreateList.Count, $"{other?.ToString() ?? "null"} wields nothing");
                Assert.IsFalse(shaped.PropertiesBool.ContainsKey(PropertyBool.ScaleWieldedToBody));
            }

            var missile = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, MuleArchetype.Missile, 306, 300, Array.Empty<int>(), 884001);
            CollectionAssert.AreEqual(new uint[] { 306, 300 }, missile.PropertiesCreateList.Select(r => r.WeenieClassId).ToArray(), "a missile mule wields its launcher and ammo, never the melee weapon");
        }

        [TestMethod]
        public void Shape_never_writes_its_inputs_when_it_names_a_weapon()
        {
            var baseWeenie = FightingMuleTestKit.MuleBase();
            var boolsBefore = baseWeenie.PropertiesBool.Count;

            FightingMuleWeenie.Shape(baseWeenie, null, MuleArchetype.Melee, null, null, Array.Empty<int>(), 884001);

            Assert.AreEqual(boolsBefore, baseWeenie.PropertiesBool.Count, "ScaleWieldedToBody went onto the shaped copy, not the base weenie");
            Assert.IsNull(baseWeenie.PropertiesCreateList);
        }
    }
}
