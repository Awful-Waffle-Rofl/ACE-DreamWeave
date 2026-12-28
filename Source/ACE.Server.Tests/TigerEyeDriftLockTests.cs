using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Common;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.EquipmentMods;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>Tiger Eye's additive mod grant must never overwrite a Drift-locked armor mod.</summary>
    [TestClass]
    public class TigerEyeDriftLockTests
    {
        private static uint nextGuid = 0x7EE00000;

        private const string EnabledKey = "equipment_mods_enabled";
        private const string ScaleKey = "equipment_mod_potency_scale";

        private bool savedEnabled;
        private double savedScale;

        [ClassInitialize]
        public static void ClassSetup(TestContext context)
        {
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            savedEnabled = PropertyManager.GetBool(EnabledKey).Item;
            savedScale = PropertyManager.GetDouble(ScaleKey).Item;

            Assert.IsTrue(PropertyManager.ModifyBool(EnabledKey, true));
            Assert.IsTrue(PropertyManager.ModifyDouble(ScaleKey, 1.0));
        }

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyBool(EnabledKey, savedEnabled);
            PropertyManager.ModifyDouble(ScaleKey, savedScale);
        }

        private static WorldObject LockedBreastplate()
        {
            var item = new Clothing(new Weenie
            {
                WeenieClassId = 1001931,
                WeenieType = WeenieType.Clothing,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Obsidian Breastplate" } },
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    { PropertyInt.ItemType, (int)ItemType.Armor },
                    { PropertyInt.ValidLocations, (int)EquipMask.ChestArmor },
                    { PropertyInt.ItemWorkmanship, 10 },
                    { PropertyInt.EncumbranceVal, 100 },
                    { PropertyInt.Value, 500 },
                    { PropertyInt.GearModCapacity, 2 },
                },
            }, new ObjectGuid(nextGuid++));

            item.SetProperty(EquipmentModRegistry.Get(EquipmentModId.Deadeye).Property, 0.5);
            item.SetProperty(PropertyInt.DriftLockFamily, (int)DriftLockFamily.ArmorMod);
            item.SetProperty(PropertyInt.DriftLockModId, (int)EquipmentModId.Deadeye);
            return item;
        }

        [TestMethod]
        public void ApplyToArmor_LockedArmorMod_NeverOverwritten_In2000Applications()
        {
            var deadeye = EquipmentModRegistry.Get(EquipmentModId.Deadeye);

            ThreadSafeRandom.Reseed(1);

            for (var i = 0; i < 2000; i++)
            {
                var item = LockedBreastplate();

                TigerEyeArmorTinker.ApplyToArmor(item, true);

                Assert.AreEqual(0.5, item.GetProperty(deadeye.Property).Value, "application " + i);
                Assert.AreEqual((int)EquipmentModId.Deadeye, item.GetProperty(PropertyInt.DriftLockModId), "application " + i);
                Assert.AreEqual(EquipmentModId.Deadeye, DriftLock.LockedArmorMod(item).Id, "application " + i);
            }
        }
    }
}
