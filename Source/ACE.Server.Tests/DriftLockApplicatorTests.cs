using System;
using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.WeaponMods;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    [TestClass]
    public class DriftLockApplicatorTests
    {
        private static uint nextGuid = 0x7EE10000;

        private static readonly string[] BoolKeys = { "weapon_mods_enabled", "equipment_mods_enabled", "jewelry_aspects_enabled" };
        private const string ScaleKey = "weapon_mod_magnitude_scale";

        private Func<WorldObject, bool> savedWeaponSealed;
        private Func<WorldObject, bool> savedArmorSealed;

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

            Assert.IsTrue(PropertyManager.ModifyDouble(ScaleKey, 1.0), ScaleKey);

            savedWeaponSealed = DriftLock.WeaponSealed;
            savedArmorSealed = DriftLock.ArmorSealed;
            DriftLock.WeaponSealed = _ => false;
            DriftLock.ArmorSealed = _ => false;
        }

        [TestCleanup]
        public void Cleanup()
        {
            DriftLock.WeaponSealed = savedWeaponSealed;
            DriftLock.ArmorSealed = savedArmorSealed;

            foreach (var key in BoolKeys)
                PropertyManager.ModifyBool(key, DefaultPropertyManager.DefaultBooleanProperties[key].Item);

            PropertyManager.ModifyDouble(ScaleKey, DefaultPropertyManager.DefaultDoubleProperties[ScaleKey].Item);
        }

        private static WorldObject Sword() => new MeleeWeapon(new Weenie
        {
            WeenieClassId = 1001930,
            WeenieType = WeenieType.MeleeWeapon,
            PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Lock Sword" } },
            PropertiesInt = new Dictionary<PropertyInt, int>
            {
                { PropertyInt.ItemType, (int)ItemType.MeleeWeapon },
                { PropertyInt.WeaponSkill, (int)Skill.HeavyWeapons },
                { PropertyInt.ItemWorkmanship, 10 },
                { PropertyInt.EncumbranceVal, 100 },
                { PropertyInt.Value, 500 },
            },
        }, new ObjectGuid(nextGuid++));

        private static WorldObject Necklace(int attack, int defense, int utility) =>
            JewelryAspectTestKit.Piece(attack, defense, utility, EquipMask.NeckWear);

        private static WorldObject SwordWithSpecial()
        {
            var sword = Sword();
            sword.SetProperty(WeaponModRegistry.Get(WeaponModId.Devastation).Record, 3.0);
            return sword;
        }

        private static Gem DriftLockGem(bool withProperty = true)
        {
            var weenie = new Weenie
            {
                WeenieClassId = 1001931,
                WeenieType = WeenieType.Gem,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Drift Lock" } },
            };

            if (withProperty)
                weenie.PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.DriftLockItem, true } };

            return new Gem(weenie, new ObjectGuid(nextGuid++));
        }

        [TestMethod]
        public void Verify_AlreadyLocked_Refuses()
        {
            var sword = SwordWithSpecial();
            DriftLock.Write(sword, new DriftLockCandidate(DriftLockFamily.WeaponSpecial, (int)WeaponModId.Devastation, 1.0, "Devastation"));

            Assert.AreEqual("Your Lock Sword already holds a Drift Lock.", DriftLockApplicator.Verify(sword));
        }

        [TestMethod]
        public void Verify_SwordWithNoSpecials_Refuses()
        {
            Assert.AreEqual("Your Lock Sword has no modifiers to lock.", DriftLockApplicator.Verify(Sword()));
        }

        [TestMethod]
        public void Verify_NotAnEligibleType_Refuses()
        {
            var rock = new Gem(new Weenie
            {
                WeenieClassId = 1001932,
                WeenieType = WeenieType.Gem,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Rock" } },
            }, new ObjectGuid(nextGuid++));

            Assert.AreEqual("The Drift Lock can only be used on weapons, armor and aspected jewelry.", DriftLockApplicator.Verify(rock));
        }

        [TestMethod]
        public void Verify_SealedWeaponWithNothingElse_RefusesCannotBeAltered()
        {
            DriftLock.WeaponSealed = _ => true;

            Assert.AreEqual("Your Lock Sword cannot be altered.", DriftLockApplicator.Verify(SwordWithSpecial()));
        }

        [TestMethod]
        public void Verify_SealedArmorWithNothingElse_RefusesCannotBeAltered()
        {
            DriftLock.ArmorSealed = _ => true;

            var armor = new Clothing(new Weenie
            {
                WeenieClassId = 1001933,
                WeenieType = WeenieType.Clothing,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Lock Breastplate" } },
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    { PropertyInt.ItemType, (int)ItemType.Armor },
                    { PropertyInt.ValidLocations, (int)EquipMask.ChestArmor },
                    { PropertyInt.ItemWorkmanship, 10 },
                },
            }, new ObjectGuid(nextGuid++));

            Assert.AreEqual("Your Lock Breastplate cannot be altered.", DriftLockApplicator.Verify(armor));
        }

        [TestMethod]
        public void Verify_Necklace_UnaspectedRefuses_AspectedAccepts()
        {
            var bare = Necklace(0, 0, 0);
            Assert.AreEqual($"Your {bare.Name} has no modifiers to lock.", DriftLockApplicator.Verify(bare));
            Assert.IsNull(DriftLockApplicator.Verify(Necklace(3, 1, 0)));
        }

        [TestMethod]
        public void Verify_Pack_ReturnsNullForAnEligibleSword()
        {
            Assert.IsNull(DriftLockApplicator.Verify(SwordWithSpecial()));
        }

        [TestMethod]
        public void ApplyTo_ThenVerify_SecondDriftLockRefuses()
        {
            var sword = SwordWithSpecial();

            DriftLockApplicator.ApplyTo(sword, new DriftLockCandidate(DriftLockFamily.WeaponSpecial, (int)WeaponModId.Devastation, 1.0, "Devastation"));

            Assert.AreEqual("Your Lock Sword already holds a Drift Lock.", DriftLockApplicator.Verify(sword));
        }

        [TestMethod]
        public void Choose_ThenApply_LocksTheTopCandidate()
        {
            var necklace = Necklace(5, 2, 1);

            var choice = DriftLockApplicator.Choose(necklace, n => 0);

            Assert.IsNotNull(choice);
            Assert.AreEqual(DriftLockFamily.JewelryAspect, choice.Value.Family);
            Assert.AreEqual((int)AspectType.Attack, choice.Value.Id);

            DriftLockApplicator.ApplyTo(necklace, choice.Value);

            Assert.AreEqual(AspectType.Attack, DriftLock.LockedAspect(necklace));
            Assert.AreEqual($"The Drift Lock seals the Attack aspect on your {necklace.Name}.", DriftLockApplicator.GetSuccessText(necklace, choice.Value));
        }

        [TestMethod]
        public void ConfirmationText_SingleAndTied()
        {
            var sword = Sword();
            var a = new DriftLockCandidate(DriftLockFamily.WeaponSpecial, 1, 1.0, "Alpha");
            var b = new DriftLockCandidate(DriftLockFamily.WeaponSpecial, 2, 1.0, "Beta");

            Assert.AreEqual("Use the Drift Lock on your Lock Sword? It will permanently lock Alpha. This cannot be undone.",
                DriftLockApplicator.GetConfirmationText(sword, new List<DriftLockCandidate> { a }));
            Assert.AreEqual("Use the Drift Lock on your Lock Sword? It will permanently lock one of: Alpha, Beta. This cannot be undone.",
                DriftLockApplicator.GetConfirmationText(sword, new List<DriftLockCandidate> { a, b }));
        }

        [TestMethod]
        public void SuccessText_WeaponOrArmor()
        {
            var sword = Sword();
            var c = new DriftLockCandidate(DriftLockFamily.WeaponSpecial, 1, 1.0, "Devastation");

            Assert.AreEqual("The Drift Lock seals Devastation on your Lock Sword.", DriftLockApplicator.GetSuccessText(sword, c));
        }

        [TestMethod]
        public void RareTier_DriftLock_IsTierThree()
        {
            Assert.AreEqual(3, LootGenerationFactory.GetRareTier(1008901));
            Assert.AreEqual(3, LootGenerationFactory.GetRareTier(30258));
        }

        [TestMethod]
        public void IsDriftLockItem_RequiresGemAndTheBool()
        {
            Assert.IsTrue(DriftLock.IsDriftLockItem(DriftLockGem()));
            Assert.IsFalse(DriftLock.IsDriftLockItem(DriftLockGem(withProperty: false)));

            var sword = Sword();
            sword.SetProperty(PropertyBool.DriftLockItem, true);
            Assert.IsFalse(DriftLock.IsDriftLockItem(sword));
        }
    }
}
