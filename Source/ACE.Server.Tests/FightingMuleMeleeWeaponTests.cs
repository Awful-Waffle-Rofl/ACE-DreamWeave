using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fixtures for a melee mule that wields a donor weapon: a donor sword loaded with every kind of power, seeded into the world cache for
    /// the Creature constructor to build from (restored by <see cref="Restore"/>), and a mule built as production builds one.
    /// </summary>
    internal sealed class MuleWeaponKit : IDisposable
    {
        internal const uint WeaponWcid = 884001;
        internal const uint FormWcid = 35133;
        private const uint Account = 9811;

        private static uint nextGuid = 0x7E610000;

        private readonly ConcurrentDictionary<uint, Weenie> cache;
        private readonly Weenie previous;
        private readonly bool hadPrevious;

        internal Weenie Weapon { get; }

        /// <summary>The spell ids the spawn init took back from the weapon (the production removal reads the spell dat, which a unit test does not load).</summary>
        internal List<uint> TakenBackSpells { get; } = new List<uint>();

        internal MuleWeaponKit(Weenie weapon = null)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
            PerennialDyeHarness.EnsureGuidManagerConstructible();

            Weapon = weapon ?? DonorSword();

            cache = (ConcurrentDictionary<uint, Weenie>)typeof(ACE.Database.WorldDatabaseWithEntityCache)
                .GetField("weenieCache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .GetValue(ACE.Database.DatabaseManager.World);

            hadPrevious = cache.TryGetValue(WeaponWcid, out previous);
            cache[WeaponWcid] = Weapon;

            FightingMule.RemoveWeaponSpell = (_, _, spellId) => TakenBackSpells.Add(spellId);
        }

        public void Dispose() => Restore();

        internal void Restore()
        {
            if (hadPrevious)
                cache[WeaponWcid] = previous;
            else
                cache.TryRemove(WeaponWcid, out _);

            FightingMule.ResetSeams();
        }

        /// <summary>A donor sword carrying every kind of power the neutralizer has to take off, and a Slash and Pierce damage type.</summary>
        internal static Weenie DonorSword() => new Weenie
        {
            WeenieClassId = WeaponWcid,
            ClassName = "t7donorsword",
            WeenieType = WeenieType.MeleeWeapon,
            PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = "Donor Sword" },
            PropertiesInt = new Dictionary<PropertyInt, int>
            {
                [PropertyInt.ValidLocations] = (int)EquipMask.MeleeWeapon,
                [PropertyInt.ParentLocation] = (int)ParentLocation.RightHand,
                [PropertyInt.DefaultCombatStyle] = (int)CombatStyle.OneHanded,
                [PropertyInt.Damage] = 48,
                [PropertyInt.DamageType] = (int)(DamageType.Slash | DamageType.Pierce),
                [PropertyInt.AttackType] = (int)AttackType.Slash,
                [PropertyInt.WeaponSkill] = (int)Skill.Sword,
                [PropertyInt.Value] = 9000,
                [PropertyInt.ImbuedEffect] = (int)(ImbuedEffectType.CripplingBlow | ImbuedEffectType.MeleeDefense),
                [PropertyInt.ImbuedEffect2] = (int)ImbuedEffectType.ArmorRending,
                [PropertyInt.ImbueStackingBits] = 1,
                [PropertyInt.SlayerCreatureType] = 31,
                [PropertyInt.ResistanceModifierType] = (int)DamageType.Fire,
                [PropertyInt.Cleaving] = 3,
                [PropertyInt.ElementalDamageBonus] = 7,
                [PropertyInt.ResistMagic] = 9999,
                [PropertyInt.DamageRating] = 5,
                [PropertyInt.CritRating] = 5,
                [PropertyInt.CritDamageRating] = 5,
                [PropertyInt.GearDamage] = 3,
                [PropertyInt.GearMaxHealth] = 9,
                [PropertyInt.ParagonModSlot1] = 4,
            },
            PropertiesFloat = new Dictionary<PropertyFloat, double>
            {
                [PropertyFloat.WeaponOffense] = 1.3,
                [PropertyFloat.WeaponDefense] = 1.2,
                [PropertyFloat.WeaponMissileDefense] = 1.1,
                [PropertyFloat.WeaponMagicDefense] = 1.15,
                [PropertyFloat.DamageMod] = 1.25,
                [PropertyFloat.DamageVariance] = 0.4,
                [PropertyFloat.CriticalFrequency] = 0.5,
                [PropertyFloat.CriticalMultiplier] = 6.0,
                [PropertyFloat.ElementalDamageMod] = 1.5,
                [PropertyFloat.SlayerDamageBonus] = 2.0,
                [PropertyFloat.ResistanceModifier] = 1.5,
                [PropertyFloat.ProcSpellRate] = 0.3,
                [PropertyFloat.ManaConversionMod] = 0.2,
                [PropertyFloat.IgnoreArmor] = 0.3,
                [PropertyFloat.IgnoreShield] = 0.3,
                [PropertyFloat.WeaponModFocus] = 0.2,
                [PropertyFloat.WeaponModHeft] = 0.1,
            },
            PropertiesBool = new Dictionary<PropertyBool, bool>
            {
                [PropertyBool.IgnoreMagicResist] = true,
                [PropertyBool.IgnoreMagicArmor] = true,
                [PropertyBool.IsSellable] = true,
            },
            PropertiesDID = new Dictionary<PropertyDataId, uint> { [PropertyDataId.ProcSpell] = 1234 },
            PropertiesSpellBook = new Dictionary<int, float> { [2001] = 2.0f },
        };

        /// <summary>The combat mule base weenie with the pack capacity the content weenie authors, so a create-list item is held and not destroyed.</summary>
        internal static Weenie BaseWeenie()
        {
            var weenie = FightingMuleTestKit.MuleBase();
            weenie.PropertiesInt[PropertyInt.ItemsCapacity] = 10;
            weenie.PropertiesInt[PropertyInt.ContainersCapacity] = -1;
            return weenie;
        }

        /// <summary>A melee mule built as production builds one: Shape (naming the donor weapon, or none), then the constructor, then the spawn init at <paramref name="level"/>.</summary>
        internal static FightingMule Mule(Player owner, uint? weaponWcid, int level, bool init = true, uint form = FormWcid)
        {
            var shaped = FightingMuleWeenie.Shape(BaseWeenie(), null, MuleArchetype.Melee, null, null, Array.Empty<int>(), weaponWcid);
            var mule = new FightingMule(shaped, new ObjectGuid(nextGuid++)) { P_PetOwner = owner };

            if (init)
            {
                FightingMule.EnterWorldSeam = _ => false;
                mule.InitAsCombatMule(owner, MuleArchetype.Melee, form, level);
            }
            else
            {
                mule.ApplyLevel(level);
            }

            return mule;
        }

        /// <summary>The part of the mule's body that deals its largest damage.</summary>
        internal static PropertiesBodyPart Hand(FightingMule mule) => mule.Biota.PropertiesBodyPart.Values.OrderByDescending(p => p.DVal).First();

        internal static Player Owner() => FightingMuleTestKit.BarePlayer(Account);
    }

    /// <summary>
    /// Fighting Mules: a melee mule keeps its donor's weapon for the look and the damage TYPE, never the power (MuleFormCombat.FindMeleeWeapon,
    /// FightingMule.NeutralizeWeapon, StampMeleeWeapon). Each test builds the mule the way production does, through the Creature
    /// constructor from a weenie in the world cache, so the weapon is the very instance the constructor wielded.
    /// </summary>
    [TestClass]
    public class FightingMuleMeleeWeaponTests
    {
        [TestCleanup]
        public void Cleanup() => FightingMule.ResetSeams();

        private static void FixedCycle(double seconds) => FightingMule.AttackCycleOf = (_, _) => seconds;

        // ---- the weapon is the mule's own ----------------------------------------------------------------------------------------

        [TestMethod]
        public void A_melee_mule_wields_a_fresh_instance_of_the_donor_weapon_and_never_writes_the_cached_weenie()
        {
            using var kit = new MuleWeaponKit();
            var before = Snapshot(kit.Weapon);
            FixedCycle(2.0);

            var owner = MuleWeaponKit.Owner();
            var first = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50);
            var second = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50);

            var a = first.GetEquippedMeleeWeapon(true);
            var b = second.GetEquippedMeleeWeapon(true);

            Assert.IsNotNull(a, "the mule wields the donor weapon");
            Assert.AreEqual(MuleWeaponKit.WeaponWcid, a.WeenieClassId);
            Assert.IsInstanceOfType<MeleeWeapon>(a);
            Assert.AreNotSame(a, b, "each mule has its own object");
            Assert.AreNotEqual(a.Guid.Full, b.Guid.Full);
            Assert.AreEqual(0, first.Inventory.Count, "a mule holds nothing in a pack");

            // restamped at other levels: the weenie the world cache hands every other creature is untouched
            first.ApplyLevel(120);
            first.ApplyLevel(5);

            Assert.AreEqual(before, Snapshot(kit.Weapon), "the cached weenie was never written");
            Assert.AreEqual(48, kit.Weapon.PropertiesInt[PropertyInt.Damage]);
        }

        private static string Snapshot(Weenie w) => string.Join("|", new[]
        {
            string.Join(",", w.PropertiesInt.OrderBy(k => (int)k.Key).Select(k => $"{k.Key}={k.Value}")),
            string.Join(",", w.PropertiesFloat.OrderBy(k => (int)k.Key).Select(k => $"{k.Key}={k.Value}")),
            string.Join(",", w.PropertiesBool.OrderBy(k => (int)k.Key).Select(k => $"{k.Key}={k.Value}")),
            string.Join(",", w.PropertiesDID.OrderBy(k => (int)k.Key).Select(k => $"{k.Key}={k.Value}")),
            string.Join(",", w.PropertiesSpellBook.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}")),
        });

        // ---- the damage ----------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void An_armed_mules_hit_equals_the_unarmed_mules_at_the_same_level_and_speed_factor()
        {
            using var kit = new MuleWeaponKit();
            var cycle = MuleAttackCycle.ReferenceCycle(50) * 1.5;
            FixedCycle(cycle);

            var owner = MuleWeaponKit.Owner();
            var armed = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50);
            var bare = MuleWeaponKit.Mule(owner, null, 50);

            foreach (var level in new[] { 50, 120, 7 })
            {
                armed.ApplyLevel(level);
                bare.ApplyLevel(level);

                var row = MuleLevelCurve.Row(MuleArchetype.Melee, level);
                var expected = (int)Math.Round(row.DamageVal * MuleAttackCycle.Factor(cycle, level), MidpointRounding.AwayFromZero);

                var armedHit = armed.GetBaseDamage(MuleWeaponKit.Hand(armed));
                var bareHit = bare.GetBaseDamage(MuleWeaponKit.Hand(bare));

                Assert.AreEqual(expected, bareHit.MaxDamage, 0.01, $"level {level}: the unarmed mule lands on the curve's DamageVal x the factor");
                Assert.AreEqual(bareHit.MaxDamage, armedHit.MaxDamage, 0.01, $"level {level}: the armed mule's maximum equals the unarmed mule's");
                Assert.AreEqual(bareHit.MinDamage, armedHit.MinDamage, 0.01, $"level {level}: and so does its minimum (the curve's variance)");
            }
        }

        [TestMethod]
        public void The_stamp_divides_by_the_weapons_DamageMod_so_the_max_lands_on_the_target_whatever_the_mod()
        {
            using var kit = new MuleWeaponKit();
            var owner = MuleWeaponKit.Owner();
            var mule = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50);

            // a weapon whose DamageMod was NOT taken off (the neutralizer removes it; the stamp must be right regardless)
            var weapon = new MeleeWeapon(new Weenie
            {
                WeenieType = WeenieType.MeleeWeapon,
                PropertiesInt = new Dictionary<PropertyInt, int> { [PropertyInt.Damage] = 10 },
                PropertiesFloat = new Dictionary<PropertyFloat, double> { [PropertyFloat.DamageMod] = 1.5 },
            }, new ObjectGuid(0x7E6F0001));

            FightingMule.StampWeaponDamage(weapon, 90, 0.4f);

            Assert.AreEqual(60, weapon.GetProperty(PropertyInt.Damage), "90 / 1.5");
            Assert.AreEqual(90.0, weapon.GetDamageMod(mule, weapon).MaxDamage, 0.01, "(Damage + bonus) x DamageMod is the target");
            Assert.AreEqual(0.4, weapon.GetProperty(PropertyFloat.DamageVariance).Value, 1e-6);
        }

        [TestMethod]
        public void The_donors_DamageMod_is_taken_off_so_a_damage_aura_scales_the_weapon_as_it_scales_bare_hands()
        {
            using var kit = new MuleWeaponKit();
            var owner = MuleWeaponKit.Owner();
            var mule = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50);
            var weapon = mule.GetEquippedMeleeWeapon(true);

            Assert.IsNull(weapon.GetProperty(PropertyFloat.DamageMod));
            Assert.AreEqual(1.0f, weapon.GetDamageMod(mule, weapon).DamageMod, 1e-6f);
        }

        [TestMethod]
        public void The_weapons_damage_type_reaches_the_hit_in_place_of_the_body_parts()
        {
            using var kit = new MuleWeaponKit();
            FixedCycle(MuleAttackCycle.ReferenceCycle(50));

            var owner = MuleWeaponKit.Owner();
            var armed = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50);
            var bare = MuleWeaponKit.Mule(owner, null, 50);

            // the fixture's body parts deal Bludgeon; what the damage path receives is the weapon's
            Assert.AreEqual(DamageType.Bludgeon, MuleWeaponKit.Hand(armed).DType, "fixture: the body part is a different type");
            Assert.AreEqual(DamageType.Bludgeon, bare.GetDamageType(MuleWeaponKit.Hand(bare), CombatType.Melee), "control: unarmed lands on the body part's type");

            Assert.AreEqual(DamageType.Slash, armed.GetDamageType(MuleWeaponKit.Hand(armed), CombatType.Melee), "the single type DamageEvent receives for this swing");
            Assert.AreEqual(DamageType.Slash | DamageType.Pierce, armed.GetDamageType(true, CombatType.Melee), "a multi-type weapon keeps every type");
            Assert.AreEqual(DamageType.Slash | DamageType.Pierce, armed.GetEquippedMeleeWeapon(true).W_DamageType, "the property survives the neutralizer and every restamp");

            armed.ApplyLevel(300);
            Assert.AreEqual(DamageType.Slash | DamageType.Pierce, armed.GetEquippedMeleeWeapon(true).W_DamageType);
        }

        // ---- the power ----------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Every_power_property_of_the_donor_weapon_is_gone_and_what_is_left_is_look_and_damage_type()
        {
            using var kit = new MuleWeaponKit();
            FixedCycle(2.0);

            var owner = MuleWeaponKit.Owner();
            var mule = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50);
            var weapon = mule.GetEquippedMeleeWeapon(true);

            foreach (var p in new[]
            {
                PropertyFloat.WeaponOffense, PropertyFloat.WeaponDefense, PropertyFloat.WeaponMissileDefense, PropertyFloat.WeaponMagicDefense,
                PropertyFloat.DamageMod, PropertyFloat.CriticalFrequency, PropertyFloat.CriticalMultiplier, PropertyFloat.ElementalDamageMod,
                PropertyFloat.SlayerDamageBonus, PropertyFloat.ResistanceModifier, PropertyFloat.ProcSpellRate, PropertyFloat.ManaConversionMod,
                PropertyFloat.IgnoreArmor, PropertyFloat.IgnoreShield, PropertyFloat.WeaponModFocus, PropertyFloat.WeaponModHeft,
            })
                Assert.IsNull(weapon.GetProperty(p), $"{p} is gone");

            foreach (var p in new[]
            {
                PropertyInt.ImbuedEffect, PropertyInt.ImbuedEffect2, PropertyInt.ImbueStackingBits, PropertyInt.SlayerCreatureType, PropertyInt.ResistanceModifierType,
                PropertyInt.Cleaving, PropertyInt.ElementalDamageBonus, PropertyInt.ResistMagic, PropertyInt.DamageRating, PropertyInt.CritRating,
                PropertyInt.CritDamageRating, PropertyInt.GearDamage, PropertyInt.GearMaxHealth, PropertyInt.ParagonModSlot1,
            })
                Assert.IsNull(weapon.GetProperty(p), $"{p} is gone");

            Assert.IsNull(weapon.GetProperty(PropertyDataId.ProcSpell), "no proc");
            Assert.AreEqual(0, weapon.Biota.GetKnownSpellsIds(weapon.BiotaDatabaseLock).Count, "no spell");
            CollectionAssert.AreEqual(new uint[] { 2001 }, kit.TakenBackSpells, "and the one it carried was taken back");
            Assert.IsFalse(weapon.GetProperty(PropertyBool.IgnoreMagicResist) == true);
            Assert.IsFalse(weapon.GetProperty(PropertyBool.IgnoreMagicArmor) == true);
            Assert.IsTrue(weapon.IsEnchantable, "the mule's own item auras still read through the weapon");

            // what is kept
            Assert.AreEqual(DamageType.Slash | DamageType.Pierce, weapon.W_DamageType);
            Assert.AreEqual((int)AttackType.Slash, weapon.GetProperty(PropertyInt.AttackType));
            Assert.AreEqual((int)CombatStyle.OneHanded, weapon.GetProperty(PropertyInt.DefaultCombatStyle));
        }

        [TestMethod]
        public void An_innate_hit_bonus_gains_the_mule_nothing()
        {
            using var kit = new MuleWeaponKit();
            FixedCycle(2.0);

            var owner = MuleWeaponKit.Owner();
            var armed = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50);
            var bare = MuleWeaponKit.Mule(owner, null, 50);

            // the unarmed mule's modifiers are the defaults (an aura on itself adds to them; neither has one here)
            foreach (var stance in new[] { CombatMode.Melee })
            {
                Assert.AreEqual(WorldObject.GetWeaponOffenseModifier(bare, stance), WorldObject.GetWeaponOffenseModifier(armed, stance), 1e-6f, "attack");
                Assert.AreEqual(WorldObject.GetWeaponMeleeDefenseModifier(bare, stance), WorldObject.GetWeaponMeleeDefenseModifier(armed, stance), 1e-6f, "melee defence");
                Assert.AreEqual(WorldObject.GetWeaponMissileDefenseModifier(bare, stance), WorldObject.GetWeaponMissileDefenseModifier(armed, stance), 1e-6f, "missile defence");
                Assert.AreEqual(WorldObject.GetWeaponMagicDefenseModifier(bare, stance), WorldObject.GetWeaponMagicDefenseModifier(armed, stance), 1e-6f, "magic defence");
            }

            Assert.AreEqual(1.0f, WorldObject.GetWeaponOffenseModifier(armed, CombatMode.Melee), 1e-6f);

            // CONTROL: the same weapon left alone (the constructor wields it, no spawn init) DOES give the bonus, so the pin above discriminates
            var raw = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50, init: false);
            Assert.AreEqual(1.3f, WorldObject.GetWeaponOffenseModifier(raw, CombatMode.Melee), 1e-6f, "control: an un-neutralized donor sword's innate attack mod");
            Assert.AreEqual(1.2f, WorldObject.GetWeaponMeleeDefenseModifier(raw, CombatMode.Melee), 1e-6f, "control: and its innate defence");
        }

        [TestMethod]
        public void NeutralizeWeapon_takes_back_a_spell_the_weapon_already_cast_and_reports_what_it_removed()
        {
            using var kit = new MuleWeaponKit();
            var owner = MuleWeaponKit.Owner();
            var raw = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50, init: false);
            var weapon = raw.GetEquippedMeleeWeapon(true);
            var taken = new List<int>();

            Assert.AreEqual(1, weapon.Biota.GetKnownSpellsIds(weapon.BiotaDatabaseLock).Count, "fixture: the weapon carries a spell");

            var changes = FightingMule.NeutralizeWeapon(weapon, raw, taken.Add);

            CollectionAssert.AreEqual(new[] { 2001 }, taken, "the already-cast enchantment is taken back");
            Assert.IsTrue(changes.Contains("Spell:2001"));
            Assert.IsTrue(changes.Contains("WeaponOffense"));
            Assert.AreEqual(0, weapon.Biota.GetKnownSpellsIds(weapon.BiotaDatabaseLock).Count);

            // a second pass finds nothing to do
            Assert.AreEqual(0, FightingMule.NeutralizeWeapon(weapon, raw, taken.Add).Count(c => c != "WeaponSkill"));
        }

        // ---- the attack skill ----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_armed_mules_attack_skill_is_the_unarmed_mules_not_a_fallback_accident()
        {
            using var kit = new MuleWeaponKit();
            FixedCycle(2.0);

            var owner = MuleWeaponKit.Owner();
            var armed = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50);
            var bare = MuleWeaponKit.Mule(owner, null, 50);

            Assert.AreEqual(Skill.LightWeapons, bare.GetCurrentMeleeWeaponSkill(), "control: unarmed rolls LightWeapons");
            Assert.AreEqual(Skill.LightWeapons, armed.GetCurrentMeleeWeaponSkill());
            Assert.AreEqual(bare.GetCreatureSkill(Skill.LightWeapons).Current, armed.GetCreatureSkill(armed.GetCurrentMeleeWeaponSkill()).Current, "and at the same value");
            Assert.AreEqual((uint)MuleLevelCurve.Row(MuleArchetype.Melee, 50).Attack, armed.GetCreatureSkill(Skill.LightWeapons).Base, "stamped so its effective value is the curve's Attack");

            // CONTROL: left alone, a Sword-skill donor weapon rolls HeavyWeapons, a skill the mule does not author (it would read the bare attribute formula)
            var raw = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50, init: false);
            Assert.AreEqual(Skill.HeavyWeapons, raw.GetCurrentMeleeWeaponSkill(), "control: the accident the normalization closes");
        }

        [TestMethod]
        public void A_Finesse_donor_weapon_draws_its_attribute_damage_term_from_the_same_attribute_as_bare_hands()
        {
            var finesse = MuleWeaponKit.DonorSword();
            finesse.PropertiesInt[PropertyInt.WeaponSkill] = (int)Skill.FinesseWeapons;

            using var kit = new MuleWeaponKit(finesse);
            FixedCycle(2.0);

            var owner = MuleWeaponKit.Owner();
            var armed = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50);
            var bare = MuleWeaponKit.Mule(owner, null, 50);
            var raw = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50, init: false);

            Assert.AreEqual(bare.GetAttributeMod((WorldObject)null), armed.GetAttributeMod(armed.GetEquippedMeleeWeapon(true)), 1e-6f);
            Assert.AreNotEqual(bare.GetAttributeMod((WorldObject)null), raw.GetAttributeMod(raw.GetEquippedMeleeWeapon(true)), "control: a Finesse weapon reads Coordination, which differs from Strength at this level");
        }

        // ---- it never leaves -----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_weapon_is_worth_nothing_and_bound_and_never_selected_as_wielded_treasure()
        {
            using var kit = new MuleWeaponKit();
            FixedCycle(2.0);

            var owner = MuleWeaponKit.Owner();
            var mule = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50);
            var weapon = mule.GetEquippedMeleeWeapon(true);

            Assert.AreEqual(0, weapon.GetProperty(PropertyInt.Value));
            Assert.AreEqual((int)BondedStatus.Destroy, weapon.GetProperty(PropertyInt.Bonded));
            Assert.AreEqual((int)AttunedStatus.Attuned, weapon.GetProperty(PropertyInt.Attuned));
            Assert.AreEqual(false, weapon.GetProperty(PropertyBool.IsSellable));
            Assert.AreEqual(DestinationType.Undef, weapon.DestinationType);

            // the exact selection Creature_Death.GenerateTreasure makes, under either value of creatures_drop_createlist_wield
            foreach (var flags in new[] { DestinationType.Treasure, DestinationType.WieldTreasure })
                Assert.AreEqual(0, Creature.WieldedTreasureToDrop(mule, flags).Count, $"nothing is selected under {flags}");

            // CONTROL: the same weapon through the same constructor, left as the donor authored it, IS selected under the Wield-treasure setting
            var raw = MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50, init: false);
            Assert.AreEqual(1, raw.Inventory.Values.Concat(raw.EquippedObjects.Values).Count(i => (i.DestinationType & DestinationType.WieldTreasure) != 0), "control");
        }

        [TestMethod]
        public void A_weapon_that_missed_the_hand_and_sits_in_a_pack_is_destroyed_not_carried()
        {
            using var kit = new MuleWeaponKit();
            FixedCycle(2.0);

            var owner = MuleWeaponKit.Owner();
            var mule = MuleWeaponKit.Mule(owner, null, 50, init: false);
            var stray = new MeleeWeapon(MuleWeaponKit.DonorSword(), new ObjectGuid(0x7E6F0010));

            Assert.IsTrue(mule.TryAddToInventory(stray), "fixture: the stray is in the pack");

            FightingMule.EnterWorldSeam = _ => false;
            mule.InitAsCombatMule(owner, MuleArchetype.Melee, MuleWeaponKit.FormWcid, 50);

            Assert.AreEqual(0, mule.Inventory.Count);
            Assert.IsTrue(stray.IsDestroyed);
        }

        [TestMethod]
        public void A_form_with_no_donor_weapon_fights_unarmed_and_a_missile_mule_never_runs_the_melee_stamp()
        {
            using var kit = new MuleWeaponKit();
            FightingMule.AttackCycleOf = (_, _) => throw new AssertFailedException("the attack cycle is a melee figure; no other archetype may read it");

            var owner = MuleWeaponKit.Owner();

            var shaped = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), null, MuleArchetype.Missile, null, null, Array.Empty<int>());
            var missile = new FightingMule(shaped, new ObjectGuid(0x7E6F0020)) { P_PetOwner = owner };
            FightingMule.EnterWorldSeam = _ => false;
            missile.InitAsCombatMule(owner, MuleArchetype.Missile, MuleWeaponKit.FormWcid, 60);

            Assert.AreEqual(MuleLevelCurve.Row(MuleArchetype.Missile, 60).DamageVal, MuleWeaponKit.Hand(missile).DVal, "a missile mule's body lands on the curve unscaled");

            var shapedCaster = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), null, MuleArchetype.Caster, null, null, Array.Empty<int>());
            var caster = new FightingMule(shapedCaster, new ObjectGuid(0x7E6F0021)) { P_PetOwner = owner };
            caster.InitAsCombatMule(owner, MuleArchetype.Caster, MuleWeaponKit.FormWcid, 60);

            Assert.AreEqual(MuleLevelCurve.Row(MuleArchetype.Caster, 60).DamageVal, MuleWeaponKit.Hand(caster).DVal);
        }
    }
}
