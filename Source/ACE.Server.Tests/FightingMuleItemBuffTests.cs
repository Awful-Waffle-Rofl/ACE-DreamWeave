using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Entity.AccountVault;
using ACE.Server.WorldObjects;

using DbSpell = ACE.Database.Models.World.Spell;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules, owner ruling 2026-12-18: a beneficial ITEM-enchantment school buff (an aura, an impenetrability, a bane) may be cast on
    /// a combat mule, and it has a real effect on the mule's combat. Dat-free: each spell is built field by field with the stat mod type and
    /// key its world-database row carries (Swift Killer Other 361, Heart Seeker Other 168, Defender Other 169, Blood Drinker Other 360,
    /// Impenetrability 28, Slashing Bane 13, Spirit Drinker Other 170). Every reader test has a CONTROL: the same enchantment on a plain
    /// monster leaves what the monster reads as it was, because every change is behind <c>is FightingMule</c>.
    /// </summary>
    [TestClass]
    public class FightingMuleItemBuffTests
    {
        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            FightingMuleRegistry.ResetForTests();
            DuelKit.UseFlatWorld();
        }

        [TestCleanup]
        public void Cleanup()
        {
            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
        }

        private const EnchantmentTypeFlags IntAdd = EnchantmentTypeFlags.Int | EnchantmentTypeFlags.SingleStat | EnchantmentTypeFlags.Additive;
        private const EnchantmentTypeFlags FloatAdd = EnchantmentTypeFlags.Float | EnchantmentTypeFlags.SingleStat | EnchantmentTypeFlags.Additive;

        private static Spell ItemSpell(string name, uint id, EnchantmentTypeFlags type, uint key, float value, ItemType target = ItemType.Creature, SpellCategory? category = null)
        {
            var spell = FightingMuleSupportSpellTests.FakeSpell(SpellType.Enchantment, true, name, MagicSchool.ItemEnchantment, id);
            spell._spell = new DbSpell { StatModType = (uint)(type | EnchantmentTypeFlags.Beneficial), StatModKey = key, StatModVal = value };
            typeof(ACE.DatLoader.Entity.SpellBase).GetField("<NonComponentTargetType>k__BackingField", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .SetValue(spell._spellBase, (uint)target);

            if (category.HasValue)
                typeof(ACE.DatLoader.Entity.SpellBase).GetField("<Category>k__BackingField", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                    .SetValue(spell._spellBase, category.Value);

            return spell;
        }

        private static void Apply(Creature target, Spell spell) => Assert.IsNotNull(target.EnchantmentManager.Add(spell, DuelKit.Monster(), null).Enchantment, spell.Name + " lands");

        private static FightingMule Mule() => DuelKit.Mule(FightingMuleTestKit.BarePlayer(9951, "Ann"), "10.0.0.1");

        // ---- the whitelist ----------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_beneficial_item_school_enchantment_is_accepted_and_the_rest_of_the_item_school_is_not()
        {
            var ann = FightingMuleTestKit.BarePlayer(9952, "Ann");
            var mule = DuelKit.Mule(ann, "10.0.0.1");

            var swift = ItemSpell("Aura of Swift Killer Other VII", 6030, IntAdd, 361, -20f);
            Assert.IsTrue(FightingMule.AcceptsPlayerSpell(swift, mule), "an aura is a buff");

            var impen = ItemSpell("Impenetrability Other VII", 6031, IntAdd, 28, 200f, ItemType.Vestements);
            Assert.IsTrue(FightingMule.AcceptsPlayerSpell(impen, mule), "an impenetrability (Vestements target type: a creature takes it)");

            // CONTROLS: the refusals the ruling kept
            var harmful = ItemSpell("Test Item Debuff", 6032, IntAdd, 361, 20f);
            typeof(ACE.DatLoader.Entity.SpellBase).GetField("<Bitfield>k__BackingField", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).SetValue(harmful._spellBase, 0u);
            Assert.IsFalse(FightingMule.AcceptsPlayerSpell(harmful, mule), "a harmful item spell");

            var dispel = FightingMuleSupportSpellTests.FakeSpell(SpellType.Dispel, true, "Test Item Dispel", MagicSchool.ItemEnchantment, 6033);
            Assert.IsFalse(FightingMule.AcceptsPlayerSpell(dispel, mule), "a dispel of any school");

            var portal = FightingMuleSupportSpellTests.FakeSpell(SpellType.PortalSending, true, "Test Recall", MagicSchool.ItemEnchantment, 6034);
            Assert.IsFalse(FightingMule.AcceptsPlayerSpell(portal, mule), "a portal spell (the dat files recalls under the item school)");

            var lockSpell = ItemSpell("Test Strengthen Lock", 6035, IntAdd, 1, 1f, ItemType.LockableMagicTarget);
            Assert.IsFalse(FightingMule.AcceptsPlayerSpell(lockSpell, mule), "a spell whose target type does not fit a creature");
        }

        // ---- where it lands ----------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void An_item_spell_that_would_redirect_to_gear_lands_on_a_mule_that_wears_none()
        {
            var mule = Mule();
            var monster = DuelKit.Monster();

            // impen / bane type: a shield, else the mule itself
            Assert.AreSame(mule, WorldObject.ItemEnchantmentLandingItem(true, false, ItemType.Vestements, mule, beneficial: true));
            // rare redirect types: the wielded weapon the spell names, else the mule itself
            foreach (var type in new[] { ItemType.Weapon, ItemType.Caster, ItemType.WeaponOrCaster, ItemType.MeleeWeapon, ItemType.MissileWeapon })
                Assert.AreSame(mule, WorldObject.ItemEnchantmentLandingItem(false, true, type, mule, beneficial: true), type.ToString());
            // every other item spell is cast on the creature, as for everyone
            Assert.AreSame(mule, WorldObject.ItemEnchantmentLandingItem(false, false, ItemType.Creature, mule, beneficial: true));

            // CONTROL: any other creature that wears none still fails to be affected, as before, buff or not
            Assert.IsNull(WorldObject.ItemEnchantmentLandingItem(true, false, ItemType.Vestements, monster, beneficial: true));
            Assert.IsNull(WorldObject.ItemEnchantmentLandingItem(false, true, ItemType.Weapon, monster, beneficial: true));
            Assert.AreSame(monster, WorldObject.ItemEnchantmentLandingItem(false, false, ItemType.Creature, monster));
        }

        [TestMethod]
        public void A_harmful_impen_bane_or_redirect_spell_does_not_land_on_a_mule()
        {
            // a monster's or an enemy mule's debuff (Brittlemail, Blood Loather, Leaden Weapon ...) keeps the old "fails to affect" on a mule
            // that wears none of the gear it redirects to: the landing on the mule itself is for the owner's BUFFS
            var mule = Mule();

            Assert.IsNull(WorldObject.ItemEnchantmentLandingItem(true, false, ItemType.Vestements, mule, beneficial: false), "impen/bane type, harmful");
            foreach (var type in new[] { ItemType.Weapon, ItemType.Caster, ItemType.WeaponOrCaster, ItemType.MeleeWeapon, ItemType.MissileWeapon })
                Assert.IsNull(WorldObject.ItemEnchantmentLandingItem(false, true, type, mule, beneficial: false), type.ToString());
            Assert.IsNull(WorldObject.ItemEnchantmentLandingItem(true, false, ItemType.Vestements, mule), "the 4-argument form is the pre-mule rule");

            // the Spell overload (the one the real cast, the monster cast and the Echo wisp call) passes the spell's own Beneficial flag
            var overload = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.ExpressionBody(
                ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/WorldObject_Magic.cs"),
                "public static WorldObject ItemEnchantmentLandingItem(Spell spell, Creature targetCreature)");
            StringAssert.Contains(overload, "targetCreature, spell.IsBeneficial)");
        }

        [TestMethod]
        public void A_buff_that_would_redirect_to_a_non_enchantable_weapon_does_not_land_on_the_mule()
        {
            // the mule's readers look at wielder auras only for an ENCHANTABLE weapon, so a buff parked on the mule would do nothing:
            // the old "fails to affect" stands. An enchantable weapon takes it as for everyone; an empty slot sends it to the mule.
            var mule = Mule();
            var locked = NewWeapon(enchantable: false);
            var open = NewWeapon(enchantable: true);

            EquippedObjectsField(mule) = new Dictionary<ObjectGuid, WorldObject> { { locked.Guid, locked } };
            Assert.IsNull(WorldObject.ItemEnchantmentLandingItem(false, true, ItemType.MeleeWeapon, mule, beneficial: true), "non-enchantable weapon");

            EquippedObjectsField(mule) = new Dictionary<ObjectGuid, WorldObject> { { open.Guid, open } };
            Assert.AreSame(open, WorldObject.ItemEnchantmentLandingItem(false, true, ItemType.MeleeWeapon, mule, beneficial: true), "enchantable weapon");

            EquippedObjectsField(mule) = new Dictionary<ObjectGuid, WorldObject>();
            Assert.AreSame(mule, WorldObject.ItemEnchantmentLandingItem(false, true, ItemType.MeleeWeapon, mule, beneficial: true), "empty slot");
        }

        [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "<EquippedObjects>k__BackingField")]
        private static extern ref Dictionary<ObjectGuid, WorldObject> EquippedObjectsField(Creature creature);

        private static uint weaponGuid = 0x7E7A0000;

        private static WorldObject NewWeapon(bool enchantable)
        {
            var ints = new Dictionary<PropertyInt, int>
            {
                { PropertyInt.CurrentWieldedLocation, (int)EquipMask.MeleeWeapon },
                { PropertyInt.ParentLocation, (int)ParentLocation.RightHand },
            };
            if (!enchantable)
                ints[PropertyInt.ResistMagic] = 9999;

            return new GenericObject(new Weenie { WeenieClassId = 999953, ClassName = "mulebuffweapon", WeenieType = WeenieType.MeleeWeapon, PropertiesInt = ints }, new ObjectGuid(weaponGuid++));
        }

        // ---- what the mule's combat reads ---------------------------------------------------------------------------------------------

        [TestMethod]
        public void Swift_Killer_on_a_mule_speeds_its_attacks_and_not_those_of_an_unbuffed_monster()
        {
            var mule = Mule();
            var monster = DuelKit.Monster();
            var before = WorldObject.GetWeaponSpeed(mule);
            var monsterBefore = WorldObject.GetWeaponSpeed(monster);

            Apply(mule, ItemSpell("Aura of Swift Killer Other VII", 6030, IntAdd, 361, -20f));

            Assert.AreEqual(before - 20u, WorldObject.GetWeaponSpeed(mule), "weapon time falls by the aura (GetAnimSpeed reads it)");
            Assert.AreEqual(monsterBefore, WorldObject.GetWeaponSpeed(monster), "CONTROL: a monster that was not buffed reads the same as before");
        }

        [TestMethod]
        public void Heart_Seeker_and_Defender_on_an_unarmed_mule_raise_its_attack_and_defense_modifiers_and_not_a_monsters()
        {
            var mule = Mule();
            var monster = DuelKit.Monster();

            Assert.AreEqual(1.0f, WorldObject.GetWeaponOffenseModifier(mule, CombatMode.Melee), "fixture: nothing yet");
            Assert.AreEqual(1.0f, WorldObject.GetWeaponMeleeDefenseModifier(mule, CombatMode.Melee));

            foreach (var target in new Creature[] { mule, monster })
            {
                Apply(target, ItemSpell("Aura of Heart Seeker Other VII", 6040, FloatAdd, 168, 0.15f));
                Apply(target, ItemSpell("Aura of Defender Other VII", 6041, FloatAdd, 169, 0.2f));
            }

            Assert.AreEqual(1.15f, WorldObject.GetWeaponOffenseModifier(mule, CombatMode.Melee), 0.0001f, "Heart Seeker");
            Assert.AreEqual(1.2f, WorldObject.GetWeaponMeleeDefenseModifier(mule, CombatMode.Melee), 0.0001f, "Defender");
            Assert.AreEqual(1.0f, WorldObject.GetWeaponOffenseModifier(mule, CombatMode.NonCombat), "out of combat mode nothing applies, as for every creature");

            // CONTROL: an unarmed monster has no weapon for the aura to ride, exactly as before
            Assert.AreEqual(1.0f, WorldObject.GetWeaponOffenseModifier(monster, CombatMode.Melee));
            Assert.AreEqual(1.0f, WorldObject.GetWeaponMeleeDefenseModifier(monster, CombatMode.Melee));
        }

        [TestMethod]
        public void Blood_Drinker_on_an_unarmed_mule_adds_to_its_melee_damage_and_not_a_monsters()
        {
            var mule = Mule();
            var monster = DuelKit.Monster();
            var part = new PropertiesBodyPart { DVal = 100, DVar = 0.5f };

            Assert.AreEqual(100.0f, mule.GetBaseDamage(part).MaxDamage, "fixture: bare damage");

            foreach (var target in new Creature[] { mule, monster })
                Apply(target, ItemSpell("Aura of Blood Drinker Other VII", 6050, IntAdd, 360, 25f));

            Assert.AreEqual(125.0f, mule.GetBaseDamage(part).MaxDamage, "Blood Drinker rides the mule's base damage");
            Assert.AreEqual(100.0f, monster.GetBaseDamage(part).MaxDamage, "CONTROL: an unarmed monster is untouched");
        }

        [TestMethod]
        public void An_impenetrability_and_a_bane_on_a_mule_raise_the_armor_it_defends_with_and_not_a_monsters()
        {
            var mule = Mule();
            var monster = DuelKit.Monster();
            var part = new KeyValuePair<CombatBodyPart, PropertiesBodyPart>(CombatBodyPart.Chest, new PropertiesBodyPart { BaseArmor = 100 });

            float Armor(Creature c) => new Creature_BodyPart(c, part).GetEffectiveArmorVsType(DamageType.Slash, new List<WorldObject>(), DuelKit.Monster(), null);

            var muleBefore = Armor(mule);
            var monsterBefore = Armor(monster);
            Assert.IsTrue(muleBefore > 0, "fixture: the body part has armor");

            foreach (var target in new Creature[] { mule, monster })
            {
                Apply(target, ItemSpell("Impenetrability Other VII", 6060, IntAdd, 28, 100f, ItemType.Vestements));
                Apply(target, ItemSpell("Slashing Bane Other VII", 6061, FloatAdd, 13, 0.5f, ItemType.Vestements));
            }

            // (100 + 100) x (1.0 + 0.5) against 100 x 1.0
            Assert.AreEqual(muleBefore * 2.0f * 1.5f, Armor(mule), 0.01f, "(AL + impen) x (RL + bane) on the mule");
            Assert.AreEqual(monsterBefore, Armor(monster), 0.01f, "CONTROL: a plain monster's armor is untouched");
        }

        [TestMethod]
        public void Spirit_Drinker_on_a_wandless_mule_raises_its_spell_damage_modifier_and_not_a_monsters()
        {
            var mule = Mule();
            var monster = DuelKit.Monster();

            foreach (var target in new Creature[] { mule, monster })
                Apply(target, ItemSpell("Aura of Spirit Drinker Other VII", 6070, FloatAdd, 170, 0.1f));

            Assert.AreEqual(1.1f, WorldObject.GetCasterElementalDamageModifier(null, mule, null, DamageType.Fire), 0.0001f);
            Assert.AreEqual(1.0f, WorldObject.GetCasterElementalDamageModifier(null, monster, null, DamageType.Fire), "CONTROL: a monster with no wand is untouched");
        }
    }
}
