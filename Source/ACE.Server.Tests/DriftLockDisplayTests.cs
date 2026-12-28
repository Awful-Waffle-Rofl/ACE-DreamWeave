using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.EquipmentMods;
using ACE.Server.Managers;
using ACE.Server.WeaponMods;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>The " (Locked)" suffix on the weapon, armor and jewelry appraisal lines. Design: docs/superpowers/specs/2026-12-06-skeleton-vault-drift-lock-design.md.</summary>
    [TestClass]
    public class DriftLockDisplayTests
    {
        private static uint nextGuid = 0x7EF00000;

        private static readonly string[] BoolKeys = { "weapon_mods_enabled", "equipment_mods_enabled", "jewelry_aspects_enabled" };
        private static readonly string[] DoubleKeys =
        {
            "weapon_mod_magnitude_scale", "jewelry_aspects_fortitude_per_slot", "jewelry_aspects_penetration_per_slot",
            "jewelry_aspects_penetration_amplify", "jewelry_aspects_resolve_per_slot",
        };

        [ClassInitialize]
        public static void ClassSetup(TestContext context)
        {
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            foreach (var key in BoolKeys)
                Assert.IsTrue(PropertyManager.ModifyBool(key, true), key);

            Assert.IsTrue(PropertyManager.ModifyDouble("weapon_mod_magnitude_scale", 1.0));
        }

        [TestCleanup]
        public void Cleanup()
        {
            foreach (var key in BoolKeys)
                PropertyManager.ModifyBool(key, DefaultPropertyManager.DefaultBooleanProperties[key].Item);

            foreach (var key in DoubleKeys)
                PropertyManager.ModifyDouble(key, DefaultPropertyManager.DefaultDoubleProperties[key].Item);
        }

        private static WorldObject Sword() => new MeleeWeapon(new Weenie
        {
            WeenieClassId = 1001930,
            WeenieType = WeenieType.MeleeWeapon,
            PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Display Lock Sword" } },
            PropertiesInt = new Dictionary<PropertyInt, int>
            {
                { PropertyInt.ItemType, (int)ItemType.MeleeWeapon },
                { PropertyInt.WeaponSkill, (int)Skill.HeavyWeapons },
                { PropertyInt.CombatUse, (int)CombatUse.Melee },
                { PropertyInt.ItemWorkmanship, 10 },
                { PropertyInt.EncumbranceVal, 100 },
                { PropertyInt.Value, 500 },
            },
        }, new ObjectGuid(nextGuid++));

        private static WorldObject Breastplate() => new Clothing(new Weenie
        {
            WeenieClassId = 1001931,
            WeenieType = WeenieType.Clothing,
            PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Display Lock Breastplate" } },
            PropertiesInt = new Dictionary<PropertyInt, int>
            {
                { PropertyInt.ItemType, (int)ItemType.Armor },
                { PropertyInt.ValidLocations, (int)EquipMask.ChestArmor },
                { PropertyInt.ItemWorkmanship, 10 },
                { PropertyInt.EncumbranceVal, 100 },
                { PropertyInt.Value, 500 },
            },
        }, new ObjectGuid(nextGuid++));

        private static void Lock(WorldObject item, DriftLockFamily family, int id)
        {
            item.SetProperty(PropertyInt.DriftLockFamily, (int)family);
            item.SetProperty(PropertyInt.DriftLockModId, id);
        }

        private static WeaponModDefinition Def(WeaponModId id) => WeaponModRegistry.Get(id);

        [TestMethod]
        public void ModLines_LockedSpecial_EndsWithLockedSuffix_OthersDoNot()
        {
            var sword = Sword();
            sword.SetProperty(Def(WeaponModId.Devastation).Record, 3.0);
            sword.SetProperty(Def(WeaponModId.Ambush).Record, 0.6);
            Lock(sword, DriftLockFamily.WeaponSpecial, (int)WeaponModId.Devastation);

            var scale = 1.0;
            var lines = WeaponModParagonDisplay.ModLines(sword, scale);

            var dev = Def(WeaponModId.Devastation);
            var amb = Def(WeaponModId.Ambush);

            Assert.Contains("- " + WeaponModDisplay.Describe(dev, 3, scale, sword, tagSummonerRoute: true) + " (Locked)", lines);
            Assert.Contains("- " + WeaponModDisplay.Describe(amb, WeaponModTinkerSet.ReadSpecials(sword).Single(x => x.Definition.Id == WeaponModId.Ambush).Magnitude, scale, sword, tagSummonerRoute: true), lines);
            Assert.AreEqual(1, lines.Count(l => l.EndsWith(" (Locked)", StringComparison.Ordinal)));
        }

        [TestMethod]
        public void ModLines_LockedSpecialWithParagonGems_SuffixFollowsTheParagonTail()
        {
            var sword = Sword();
            sword.SetProperty(Def(WeaponModId.Devastation).Record, 3.0);
            sword.SetProperty(ParagonModRegistry.Slots[0], (int)WeaponModId.Devastation);
            Lock(sword, DriftLockFamily.WeaponSpecial, (int)WeaponModId.Devastation);

            var line = WeaponModParagonDisplay.ModLines(sword, 1.0).Single();

            StringAssert.Contains(line, "Paragon ");
            Assert.EndsWith("%) (Locked)", line);
        }

        [TestMethod]
        public void Describe_IsUnchangedByALock()
        {
            var sword = Sword();
            sword.SetProperty(Def(WeaponModId.Devastation).Record, 3.0);

            var before = WeaponModDisplay.Describe(Def(WeaponModId.Devastation), 3, 1.0, sword, tagSummonerRoute: true);
            Lock(sword, DriftLockFamily.WeaponSpecial, (int)WeaponModId.Devastation);
            var after = WeaponModDisplay.Describe(Def(WeaponModId.Devastation), 3, 1.0, sword, tagSummonerRoute: true);

            Assert.AreEqual(before, after);
            Assert.DoesNotContain("(Locked)", after);
        }

        [TestMethod]
        public void ArmorLine_Locked_EndsWithRequirementThenLocked()
        {
            var plate = Breastplate();
            var deadeye = EquipmentModRegistry.Get(EquipmentModId.Deadeye);
            plate.SetProperty(deadeye.Property, 0.9);
            Lock(plate, DriftLockFamily.ArmorMod, (int)EquipmentModId.Deadeye);

            var expected = "- " + EquipmentModDisplay.Describe(deadeye, 0.9) + " (" + EquipmentModDisplay.AbilityRequirement(deadeye) + ") (Locked)";

            Assert.Contains(expected, EquipmentModDisplay.GetAppraisalLines(plate));
        }

        [TestMethod]
        public void AspectsLine_LockedAttack_ReadsAttackNLocked()
        {
            var ring = JewelryAspectTestKit.Piece(6, 2, 2, EquipMask.NeckWear);
            Lock(ring, DriftLockFamily.JewelryAspect, (int)AspectType.Attack);

            Assert.AreEqual("Aspects: Attack 6 (Locked) / Defense 2 / Utility 2", JewelryAspectDisplay.GetAppraisalLines(ring).First());
        }
    }
}
