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
    [TestClass]
    public class DriftLockTests
    {
        private static uint nextGuid = 0x7EE00000;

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

        // ---------------- fixtures ----------------

        private static WorldObject Sword() => new MeleeWeapon(new Weenie
        {
            WeenieClassId = 1001920,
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

        private static WorldObject Breastplate() => new Clothing(new Weenie
        {
            WeenieClassId = 1001921,
            WeenieType = WeenieType.Clothing,
            PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Lock Breastplate" } },
            PropertiesInt = new Dictionary<PropertyInt, int>
            {
                { PropertyInt.ItemType, (int)ItemType.Armor },
                { PropertyInt.ValidLocations, (int)EquipMask.ChestArmor },
                { PropertyInt.ItemWorkmanship, 10 },
                { PropertyInt.EncumbranceVal, 100 },
                { PropertyInt.Value, 500 },
            },
        }, new ObjectGuid(nextGuid++));

        private static WorldObject Shield() => new Clothing(new Weenie
        {
            WeenieClassId = 1001922,
            WeenieType = WeenieType.Clothing,
            PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Lock Shield" } },
            PropertiesInt = new Dictionary<PropertyInt, int>
            {
                { PropertyInt.ItemType, (int)ItemType.Armor },
                { PropertyInt.ValidLocations, (int)EquipMask.Shield },
                { PropertyInt.CombatUse, (int)CombatUse.Shield },
                { PropertyInt.ItemWorkmanship, 10 },
                { PropertyInt.EncumbranceVal, 100 },
                { PropertyInt.Value, 500 },
            },
        }, new ObjectGuid(nextGuid++));

        private static WorldObject Ring(int attack, int defense, int utility) =>
            JewelryAspectTestKit.Piece(attack, defense, utility, EquipMask.NeckWear);

        private static void SetMod(WorldObject item, WeaponModId id, double record) =>
            item.SetProperty(WeaponModRegistry.Get(id).Record, record);

        private static void SetArmorMod(WorldObject item, EquipmentModId id, double potency) =>
            item.SetProperty(EquipmentModRegistry.Get(id).Property, potency);

        private static List<DriftLockCandidate> Cands(WorldObject item) =>
            DriftLock.Candidates(item, 1.0, key => PropertyManager.GetBool(key).Item);

        private static Dictionary<int, int> Tally(List<DriftLockCandidate> cands, int picks)
        {
            var r = new Random(20261206);
            Func<int, int> next = n => r.Next(n);
            var counts = new Dictionary<int, int>();

            for (var i = 0; i < picks; i++)
            {
                var id = DriftLock.Pick(cands, next).Value.Id;
                counts[id] = counts.GetValueOrDefault(id) + 1;
            }

            return counts;
        }

        // ---------------- tests ----------------

        [TestMethod]
        public void WriteThenRead_WeaponSpecial_RoundTrips()
        {
            var sword = Sword();
            SetMod(sword, WeaponModId.Devastation, 3);

            var c = Cands(sword).Single();
            DriftLock.Write(sword, c);

            Assert.AreEqual(1, sword.GetProperty(PropertyInt.DriftLockFamily));
            Assert.AreEqual(1, sword.GetProperty(PropertyInt.DriftLockModId));
            Assert.AreEqual(WeaponModId.Devastation, DriftLock.LockedWeaponSpecial(sword).Id);
            Assert.AreEqual(DriftLockFamily.WeaponSpecial, DriftLock.ReadFamily(sword));
        }

        [TestMethod]
        public void LockedWeaponSpecial_WhenTheRecordIsGone_IsNull()
        {
            var sword = Sword();
            SetMod(sword, WeaponModId.Devastation, 3);
            DriftLock.Write(sword, Cands(sword).Single());

            sword.RemoveProperty(WeaponModRegistry.Get(WeaponModId.Devastation).Record);

            Assert.IsNull(DriftLock.LockedWeaponSpecial(sword));
            Assert.IsTrue(DriftLock.HasLock(sword));
        }

        [TestMethod]
        public void Candidates_TierAAndTierB_NormalizeToTheRollFraction()
        {
            var sword = Sword();
            SetMod(sword, WeaponModId.Devastation, 3);
            SetMod(sword, WeaponModId.Ambush, 0.6);

            var cands = Cands(sword);
            Assert.AreEqual(0.5, cands.Single(c => c.Id == (int)WeaponModId.Devastation).Score, 1e-12);
            Assert.AreEqual(0.6, cands.Single(c => c.Id == (int)WeaponModId.Ambush).Score, 1e-12);
            Assert.AreEqual((int)WeaponModId.Ambush, DriftLock.Pick(cands, n => 0).Value.Id);

            SetMod(sword, WeaponModId.Devastation, 6);
            cands = Cands(sword);
            Assert.AreEqual(1.0, cands.Single(c => c.Id == (int)WeaponModId.Devastation).Score, 1e-12);
            Assert.AreEqual((int)WeaponModId.Devastation, DriftLock.Pick(cands, n => 0).Value.Id);
        }

        [TestMethod]
        public void Pick_TwoTiedSpecials_SplitsNearHalf()
        {
            var sword = Sword();
            SetMod(sword, WeaponModId.Devastation, 3);
            SetMod(sword, WeaponModId.Bloodthirst, 3);

            var counts = Tally(Cands(sword), 10000);

            Assert.AreEqual(2, counts.Count);
            Assert.IsTrue(counts[(int)WeaponModId.Devastation] is >= 4500 and <= 5500, counts[(int)WeaponModId.Devastation].ToString());
            Assert.IsTrue(counts[(int)WeaponModId.Bloodthirst] is >= 4500 and <= 5500, counts[(int)WeaponModId.Bloodthirst].ToString());
        }

        [TestMethod]
        public void Pick_JewelryTieOfTwo_NeverPicksTheLowerType()
        {
            var ring = Ring(4, 4, 2);

            var counts = Tally(Cands(ring), 10000);

            Assert.IsTrue(counts[(int)AspectType.Attack] is >= 4500 and <= 5500);
            Assert.IsTrue(counts[(int)AspectType.Defense] is >= 4500 and <= 5500);
            Assert.IsFalse(counts.ContainsKey((int)AspectType.Utility));
        }

        [TestMethod]
        public void Candidates_ArmorMods_HighestStoredFractionWins()
        {
            var armor = Breastplate();
            SetArmorMod(armor, EquipmentModId.Deadeye, 0.8);
            SetArmorMod(armor, EquipmentModId.EagleEye, 0.6);

            var cands = Cands(armor);

            Assert.AreEqual(2, cands.Count);
            Assert.IsTrue(cands.All(c => c.Family == DriftLockFamily.ArmorMod));
            Assert.AreEqual((int)EquipmentModId.Deadeye, DriftLock.Pick(cands, n => 0).Value.Id);
        }

        [TestMethod]
        public void Candidates_ShieldWithAnArmorMod_OffersOnlyTheWeaponSpecials()
        {
            var shield = Shield();
            SetMod(shield, WeaponModId.Devastation, 3);
            SetArmorMod(shield, EquipmentModId.Deadeye, 0.95);

            var cands = Cands(shield);

            Assert.AreEqual(1, cands.Count);
            Assert.AreEqual(DriftLockFamily.WeaponSpecial, cands[0].Family);
            Assert.AreEqual((int)WeaponModId.Devastation, cands[0].Id);
        }

        [TestMethod]
        public void Candidates_ParagonOnlyMod_IsNotACandidate()
        {
            var sword = Sword();
            SetMod(sword, WeaponModId.Devastation, 3);
            sword.SetProperty(PropertyInt.ParagonModSlot1, (int)WeaponModId.Ambush);

            var cands = Cands(sword);

            Assert.AreEqual(1, cands.Count);
            Assert.AreEqual((int)WeaponModId.Devastation, cands[0].Id);
        }

        [TestMethod]
        public void Candidates_WeaponWithoutWorkmanship_OffersNoWeaponSpecials()
        {
            var sword = Sword();
            SetMod(sword, WeaponModId.Devastation, 3);
            sword.RemoveProperty(PropertyInt.ItemWorkmanship);

            Assert.AreEqual(0, Cands(sword).Count);
        }

        [TestMethod]
        public void Candidates_ArmorWithoutWorkmanship_OffersNoArmorMods()
        {
            var armor = Breastplate();
            SetArmorMod(armor, EquipmentModId.Deadeye, 0.8);

            Assert.IsTrue(Cands(armor).Any(c => c.Family == DriftLockFamily.ArmorMod), "harness: with workmanship the mod is a candidate");

            armor.RemoveProperty(PropertyInt.ItemWorkmanship);

            Assert.AreEqual(0, Cands(armor).Count(c => c.Family == DriftLockFamily.ArmorMod));
        }

        [TestMethod]
        public void Candidates_ArmorSealed_OffersNoArmorMods()
        {
            var armor = Breastplate();
            SetArmorMod(armor, EquipmentModId.Deadeye, 0.8);
            DriftLock.ArmorSealed = _ => true;

            Assert.AreEqual(0, Cands(armor).Count);
        }

        [TestMethod]
        public void Candidates_EquipmentSwitchOff_DropsArmor()
        {
            var armor = Breastplate();
            SetArmorMod(armor, EquipmentModId.Deadeye, 0.8);

            Assert.AreEqual(0, DriftLock.Candidates(armor, 1.0, key => key != "equipment_mods_enabled").Count);
        }

        [TestMethod]
        public void Candidates_JewelrySwitchOff_IsEmpty()
        {
            Assert.AreEqual(0, DriftLock.Candidates(Ring(4, 4, 2), 1.0, key => key != "jewelry_aspects_enabled").Count);
        }

        [TestMethod]
        public void Candidates_UnaspectedRing_IsEmpty()
        {
            Assert.AreEqual(0, Cands(Ring(0, 0, 0)).Count);
        }

        [TestMethod]
        public void LockedArmorMod_WhenThePropertyIsGone_IsNull()
        {
            var armor = Breastplate();
            SetArmorMod(armor, EquipmentModId.Deadeye, 0.8);
            DriftLock.Write(armor, Cands(armor).Single());
            Assert.AreEqual(EquipmentModId.Deadeye, DriftLock.LockedArmorMod(armor).Id);

            armor.RemoveProperty(EquipmentModRegistry.Get(EquipmentModId.Deadeye).Property);

            Assert.IsNull(DriftLock.LockedArmorMod(armor));
            Assert.IsTrue(DriftLock.HasLock(armor));
        }

        [TestMethod]
        public void LockedAspect_OutOfRangeId_IsNull()
        {
            var ring = Ring(4, 4, 2);
            ring.SetProperty(PropertyInt.DriftLockFamily, (int)DriftLockFamily.JewelryAspect);

            ring.SetProperty(PropertyInt.DriftLockModId, 3);
            Assert.IsNull(DriftLock.LockedAspect(ring));

            ring.SetProperty(PropertyInt.DriftLockModId, -1);
            Assert.IsNull(DriftLock.LockedAspect(ring));

            ring.SetProperty(PropertyInt.DriftLockModId, 2);
            Assert.AreEqual(AspectType.Utility, DriftLock.LockedAspect(ring));
        }

        [TestMethod]
        public void Candidates_DriftStoneSealedWeapon_OffersNoWeaponSpecials()
        {
            var sword = Sword();
            SetMod(sword, WeaponModId.Devastation, 3);
            DriftLock.WeaponSealed = _ => true;

            Assert.AreEqual(0, Cands(sword).Count);
        }

        [TestMethod]
        public void Candidates_SwitchOff_FamilyIsDropped()
        {
            var sword = Sword();
            SetMod(sword, WeaponModId.Devastation, 3);

            Assert.AreEqual(0, DriftLock.Candidates(sword, 1.0, key => key != "weapon_mods_enabled").Count);
        }
    }
}
