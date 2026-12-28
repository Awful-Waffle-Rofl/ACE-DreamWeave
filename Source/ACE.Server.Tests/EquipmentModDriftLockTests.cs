using System;
using System.Collections.Generic;
using System.Linq;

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
    /// <summary>
    /// Obsidian reroll against a Drift Lock: the locked armor mod survives untouched, the refusal fires before any consume,
    /// and an unlocked reroll draws exactly what it drew before the lock existed.
    /// </summary>
    [TestClass]
    public class EquipmentModDriftLockTests
    {
        private static uint nextGuid = 0x7EF00000;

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

        private static WorldObject Breastplate(int capacity) => new Clothing(new Weenie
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
                { PropertyInt.GearModCapacity, capacity },
            },
        }, new ObjectGuid(nextGuid++));

        private static void Noop(PropertyInt p, int? v) { }

        private static List<(EquipmentModId Id, double Value)> Mods(WorldObject item) =>
            EquipmentModRegistry.AllMods
                .Where(d => item.GetProperty(d.Property) != null)
                .Select(d => (d.Id, item.GetProperty(d.Property).Value))
                .ToList();

        [TestMethod]
        public void ApplyConvertOrReroll_UnlockedReroll_Seed777_MatchesPreChangeGolden()
        {
            var item = Breastplate(3);
            item.SetProperty(EquipmentModRegistry.Get(EquipmentModId.Deadeye).Property, 0.5);

            var actual = new List<string>();

            ThreadSafeRandom.Reseed(777);

            for (var i = 0; i < 5; i++)
            {
                var applied = EquipmentModManager.ApplyConvertOrReroll(item, EquipmentModManager.ModAction.Reroll, 3, Noop);
                actual.Add(string.Join(",", applied) + " | " + string.Join(",", Mods(item).Select(m => $"{m.Id}={m.Value:R}")));
            }

            var golden = new string[]
            {
                "Hemorrhage [46%]: +2.31pp life vulnerability on marked targets,Harmonics [11%]: +0.05% magic damage per Resonance stack,Spellstorm [62%]: +2.05% Spellstorm proc chance | Hemorrhage=0.4629864306948085,Harmonics=0.10940765659762904,Spellstorm=0.6197325282822048",
                "Long Draw [81%]: +2.44% missile damage at maximum range,Frenzied Pace [76%]: +0.114% attack speed per Frenzy stack,Venom [31%]: +1.28 poison damage per hit | LongDraw=0.8139765931358451,Venom=0.3118289537084424,FrenziedPace=0.7583738457683352",
                "Spellblade [35%]: +1.28% Spellblade proc chance,Bloodletting [53%]: +0.53m Crimson Harvest radius,Surge [76%]: +0.388% war proc chance per Spellsurge stack | Bloodletting=0.5332308893712382,Spellblade=0.3547930696768654,Surge=0.7613417821290631",
                "Sanguinate [53%]: +0.062x Exsanguinate burst multiplier,Riposte [38%]: +3.78% counter-strike weapon damage,Long Draw [53%]: +1.58% missile damage at maximum range | LongDraw=0.5269360914020502,Riposte=0.37791569958343907,Sanguinate=0.5271992022763934",
                "Sundermark [21%]: +0.32% Sundermark proc chance,Lingering Fury [25%]: +0.74s Frenzy stack window,Bellow [86%]: +0.86m Taunt radius | LingeringFury=0.24788199399964977,Sundermark=0.21070447024456435,Bellow=0.860960736992285",
            };

            CollectionAssert.AreEqual(golden, actual);
        }

        [TestMethod]
        public void Reroll_LockedMod_SurvivesOneThousandRerolls()
        {
            var item = Breastplate(3);
            var deadeye = EquipmentModRegistry.Get(EquipmentModId.Deadeye);
            item.SetProperty(deadeye.Property, 0.9);
            item.SetProperty(EquipmentModRegistry.Get(EquipmentModId.EagleEye).Property, 0.4);
            item.SetProperty(PropertyInt.DriftLockFamily, (int)DriftLockFamily.ArmorMod);
            item.SetProperty(PropertyInt.DriftLockModId, (int)EquipmentModId.Deadeye);

            for (var i = 0; i < 1000; i++)
            {
                Assert.IsNull(EquipmentModManager.TargetStateRefusal(item, false, out var action, out var count));
                EquipmentModManager.ApplyConvertOrReroll(item, action, count, Noop);

                Assert.AreEqual(0.9, item.GetProperty(deadeye.Property).Value, "reroll " + i);
                Assert.AreEqual(3, EquipmentModManager.GetModCount(item), "reroll " + i);
                Assert.AreEqual(3, EquipmentModManager.GetModCapacity(item), "reroll " + i);
                Assert.AreEqual(2, Mods(item).Count(m => m.Id != EquipmentModId.Deadeye), "reroll " + i);
            }
        }

        [TestMethod]
        public void Reroll_CapacityOneAndLocked_RefusesBeforeConsume()
        {
            var item = Breastplate(1);
            item.SetProperty(EquipmentModRegistry.Get(EquipmentModId.Deadeye).Property, 0.9);
            item.SetProperty(PropertyInt.DriftLockFamily, (int)DriftLockFamily.ArmorMod);
            item.SetProperty(PropertyInt.DriftLockModId, (int)EquipmentModId.Deadeye);

            var refusal = EquipmentModManager.TargetStateRefusal(item, false, out _, out _);

            Assert.AreEqual("The only modifier on your Obsidian Breastplate is locked. The Obsidian has nothing to change.", refusal);
        }

        [TestMethod]
        public void Reroll_CapacityOneAndUnlocked_StillRerolls()
        {
            var item = Breastplate(1);
            item.SetProperty(EquipmentModRegistry.Get(EquipmentModId.Deadeye).Property, 0.9);

            Assert.IsNull(EquipmentModManager.TargetStateRefusal(item, false, out var action, out _));
            Assert.AreEqual(EquipmentModManager.ModAction.Reroll, action);
        }

        [TestMethod]
        public void Reroll_CapacityTwoAndLocked_MintsExactlyOneOther()
        {
            var item = Breastplate(2);
            var deadeye = EquipmentModRegistry.Get(EquipmentModId.Deadeye);
            item.SetProperty(deadeye.Property, 0.9);
            item.SetProperty(EquipmentModRegistry.Get(EquipmentModId.EagleEye).Property, 0.4);
            item.SetProperty(PropertyInt.DriftLockFamily, (int)DriftLockFamily.ArmorMod);
            item.SetProperty(PropertyInt.DriftLockModId, (int)EquipmentModId.Deadeye);

            Assert.IsNull(EquipmentModManager.TargetStateRefusal(item, false, out var action, out var count));

            var applied = EquipmentModManager.ApplyConvertOrReroll(item, action, count, Noop);
            var mods = Mods(item);

            Assert.AreEqual(2, mods.Count);
            Assert.AreEqual(0.9, item.GetProperty(deadeye.Property).Value);
            Assert.AreEqual(1, mods.Count(m => m.Id != EquipmentModId.Deadeye));
            Assert.AreEqual("The Drift Lock holds " + deadeye.DisplayName + " in place.", applied[0]);
            Assert.AreEqual(2, applied.Count);
        }

        [TestMethod]
        public void ApplyReroll_LockedAndCountOne_ReturnsNullAndTouchesNothing()
        {
            var item = Breastplate(1);
            var deadeye = EquipmentModRegistry.Get(EquipmentModId.Deadeye);
            item.SetProperty(deadeye.Property, 0.9);
            item.SetProperty(PropertyInt.DriftLockFamily, (int)DriftLockFamily.ArmorMod);
            item.SetProperty(PropertyInt.DriftLockModId, (int)EquipmentModId.Deadeye);

            Assert.IsNull(EquipmentModManager.ApplyConvertOrReroll(item, EquipmentModManager.ModAction.Reroll, 1, Noop));
            Assert.AreEqual(0.9, item.GetProperty(deadeye.Property).Value);
            Assert.AreEqual(1, Mods(item).Count);
        }

        [TestMethod]
        public void Convert_WithALockPresent_IsUnchanged()
        {
            var item = Breastplate(0);
            item.RemoveProperty(PropertyInt.GearModCapacity);
            var deadeye = EquipmentModRegistry.Get(EquipmentModId.Deadeye);
            item.SetProperty(deadeye.Property, 0.9);
            item.SetProperty(PropertyInt.DriftLockFamily, (int)DriftLockFamily.ArmorMod);
            item.SetProperty(PropertyInt.DriftLockModId, (int)EquipmentModId.Deadeye);

            var applied = EquipmentModManager.ApplyConvertOrReroll(item, EquipmentModManager.ModAction.Convert, 2, Noop);

            Assert.AreEqual(2, applied.Count);
            Assert.IsFalse(applied.Any(l => l.StartsWith("The Drift Lock holds")));
            Assert.AreEqual(0.9, item.GetProperty(deadeye.Property).Value);
            Assert.AreEqual(3, Mods(item).Count);
        }

        [TestMethod]
        public void ClearModsExcept_RemovesEveryModButTheKeptOneAndLeavesCapacity()
        {
            var item = Breastplate(3);
            var deadeye = EquipmentModRegistry.Get(EquipmentModId.Deadeye);
            item.SetProperty(deadeye.Property, 0.9);
            item.SetProperty(EquipmentModRegistry.Get(EquipmentModId.EagleEye).Property, 0.4);
            item.SetProperty(EquipmentModRegistry.Get(EquipmentModId.Venom).Property, 0.3);

            EquipmentModManager.ClearModsExcept(item, EquipmentModId.Deadeye);

            var left = Mods(item);
            Assert.AreEqual(1, left.Count);
            Assert.AreEqual(EquipmentModId.Deadeye, left[0].Id);
            Assert.AreEqual(0.9, left[0].Value);
            Assert.AreEqual(3, EquipmentModManager.GetModCapacity(item));
        }
    }
}
