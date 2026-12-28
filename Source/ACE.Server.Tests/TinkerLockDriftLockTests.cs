using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Drift Lock admission in the tinker-lock gate (owner ask 2026-12-09): the Drift Lock gem passes TinkerLock.IsRefused on a
    /// target exactly when the gate would admit at least one of Tourmaline, Amethyst, Obsidian or Green Jade on it. The
    /// production tests seed the two PropertyManager keys that path reads and restore them in a finally, and replace the
    /// TinkerLock.HasCookbookRow seam (no world database under the harness).
    /// </summary>
    [TestClass]
    public class TinkerLockDriftLockTests
    {
        private static uint nextWcid = 9_440_000;
        private static uint nextGuid = 0x7E3D0000;

        [ClassInitialize]
        public static void Setup(TestContext context)
        {
            DefaultPropertyManager.LoadDefaultProperties();
        }

        // ---- the pure core -----------------------------------------------------------------------------------------

        private static bool Admits(bool locked = false, bool shield = false, bool aspectable = false, bool atlan = false, int? mask = null,
            bool weaponMods = true, bool equipmentMods = true)
            => TinkerLock.DriftLockAdmits(locked, shield, aspectable, atlan, mask, weaponMods, equipmentMods);

        [TestMethod]
        public void Pure_DriftAtlanWeapon_AdmitsWhileWeaponModsEnabled()
        {
            Assert.IsTrue(Admits(atlan: true));
            Assert.IsFalse(Admits(atlan: true, weaponMods: false), "weapon mods off: Tourmaline/Amethyst refused, no other material qualifies");
        }

        [TestMethod]
        public void Pure_LockedShield_AdmitsWhileWeaponModsEnabled()
        {
            Assert.IsTrue(Admits(locked: true, shield: true));
            Assert.IsFalse(Admits(locked: true, shield: true, weaponMods: false));
        }

        [TestMethod]
        public void Pure_LockedJewelry_AdmitsRegardlessOfFlags()
        {
            Assert.IsTrue(Admits(locked: true, aspectable: true));
            Assert.IsTrue(Admits(locked: true, aspectable: true, weaponMods: false, equipmentMods: false));
        }

        [TestMethod]
        public void Pure_BluespireStyleLock_Refuses()
        {
            Assert.IsFalse(Admits(locked: true), "locked, not shield or jewelry, no mask, not Drift Atlan");
        }

        [TestMethod]
        public void Pure_Mask_FollowsTheMaterialBitsAndFlags()
        {
            Assert.IsFalse(Admits(mask: 0), "an empty mask refuses all four");
            Assert.IsTrue(Admits(mask: TinkerLock.ModSalvageObsidianBit), "Obsidian bit, equipment mods on");
            Assert.IsFalse(Admits(mask: TinkerLock.ModSalvageObsidianBit, equipmentMods: false), "Obsidian bit, equipment mods off");
            Assert.IsTrue(Admits(mask: TinkerLock.ModSalvageTourmalineBit));
            Assert.IsFalse(Admits(mask: TinkerLock.ModSalvageTourmalineBit, weaponMods: false));
            Assert.IsFalse(Admits(mask: TinkerLock.ModSalvageTailoringBit), "a tailoring-only mask admits none of the four");
        }

        [TestMethod]
        public void Pure_MaskRefusesGreenJade_SoLockedJewelryWithEmptyMaskIsRefused()
        {
            // Green Jade classifies as Other: a mask refuses it, so the jewelry lock exception cannot rescue a masked piece
            Assert.IsFalse(Admits(locked: true, aspectable: true, mask: 0));
            // and the lock still refuses Obsidian (no lock exception for it), so the masked locked piece admits none of the four
            Assert.IsFalse(Admits(locked: true, aspectable: true, mask: TinkerLock.ModSalvageObsidianBit));
        }

        [TestMethod]
        public void Pure_UnlockedPlainTarget_IsNotRefused()
        {
            Assert.IsTrue(Admits(), "no lock, no mask, not Drift Atlan: nothing gates it");
        }

        // ---- production ------------------------------------------------------------------------------------------

        private static WorldObject Make(ItemType itemType, EquipMask? locations = null, MaterialType? material = null,
            bool locked = false, bool atlan = false, CombatUse? combatUse = null, int? mask = null)
        {
            var ints = new Dictionary<PropertyInt, int> { { PropertyInt.ItemType, (int)itemType } };
            if (locations.HasValue)
                ints[PropertyInt.ValidLocations] = (int)locations.Value;
            if (material.HasValue)
                ints[PropertyInt.MaterialType] = (int)material.Value;
            if (combatUse.HasValue)
                ints[PropertyInt.CombatUse] = (int)combatUse.Value;
            if (mask.HasValue)
                ints[PropertyInt.ModSalvageAllowMask] = mask.Value;

            var bools = new Dictionary<PropertyBool, bool>();
            if (locked)
                bools[PropertyBool.TinkerLocked] = true;
            if (atlan)
                bools[PropertyBool.DriftAtlanWeapon] = true;

            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Generic,
                PropertiesInt = ints,
                PropertiesBool = bools,
            };

            return new GenericObject(weenie, new ObjectGuid(nextGuid++));
        }

        private static Gem MakeGem(bool driftLock)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Gem,
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.ItemType, (int)ItemType.Gem } },
                PropertiesBool = driftLock ? new Dictionary<PropertyBool, bool> { { PropertyBool.DriftLockItem, true } } : new Dictionary<PropertyBool, bool>(),
            };

            return new Gem(weenie, new ObjectGuid(nextGuid++));
        }

        private static void WithProductionLock(bool weaponMods, bool equipmentMods, System.Action body)
        {
            var savedCookbook = TinkerLock.HasCookbookRow;
            try
            {
                PropertyManager.ModifyBool("weapon_mods_enabled", weaponMods);
                PropertyManager.ModifyBool("equipment_mods_enabled", equipmentMods);
                TinkerLock.HasCookbookRow = (_, __) => false;

                body();
            }
            finally
            {
                TinkerLock.HasCookbookRow = savedCookbook;
                PropertyManager.ModifyBool("weapon_mods_enabled", DefaultPropertyManager.DefaultBooleanProperties["weapon_mods_enabled"].Item);
                PropertyManager.ModifyBool("equipment_mods_enabled", DefaultPropertyManager.DefaultBooleanProperties["equipment_mods_enabled"].Item);
            }
        }

        [TestMethod]
        public void Production_DriftLockGem_PassesOnDriftAtlanWeaponAndLockedJewelry_NonDriftLockGemStaysRefused()
        {
            WithProductionLock(true, true, () =>
            {
                var atlan = Make(ItemType.MeleeWeapon, atlan: true);
                var bracelet = Make(ItemType.Jewelry, (EquipMask)196608, locked: true);

                Assert.IsFalse(TinkerLock.IsRefused(MakeGem(true), atlan), "Drift Lock on a Drift Atlan weapon");
                Assert.IsFalse(TinkerLock.IsRefused(MakeGem(true), bracelet), "Drift Lock on locked jewelry");

                Assert.IsTrue(TinkerLock.IsRefused(MakeGem(false), atlan), "positive control: an ordinary gem on the Drift Atlan weapon");
                Assert.IsTrue(TinkerLock.IsRefused(MakeGem(false), bracelet), "positive control: an ordinary gem on locked jewelry");
            });
        }

        [TestMethod]
        public void Production_DriftLockGem_OnShieldMaskAndBluespireTargets()
        {
            WithProductionLock(true, true, () =>
            {
                var shield = Make(ItemType.Armor, EquipMask.Shield, locked: true, combatUse: CombatUse.Shield);
                Assert.IsFalse(TinkerLock.IsRefused(MakeGem(true), shield), "locked shield");
                Assert.IsFalse(TinkerLock.IsRefused(MakeGem(true), Make(ItemType.Armor, EquipMask.ChestArmor, mask: TinkerLock.ModSalvageObsidianBit)), "Obsidian mask");
                Assert.IsTrue(TinkerLock.IsRefused(MakeGem(true), Make(ItemType.Armor, EquipMask.ChestArmor, mask: 0)), "empty mask");
                Assert.IsTrue(TinkerLock.IsRefused(MakeGem(true), Make(ItemType.MeleeWeapon, locked: true)), "Bluespire-style lock");
            });
        }

        /// <summary>
        /// Parity: over every combination of the inputs the gate reads, the Drift Lock passes exactly when at least one of the
        /// four real salvage sources (ItemType TinkeringMaterial, matching MaterialType) passes on the same real target.
        /// </summary>
        [TestMethod]
        public void Production_DriftLockGate_MatchesAnyOfTheFourMaterials_OverTheWholeMatrix()
        {
            var materials = new[] { MaterialType.Tourmaline, MaterialType.Amethyst, MaterialType.Obsidian, MaterialType.GreenJade };
            var masks = new int?[] { null, 0, 1, 2, 4, 7 };
            var bools = new[] { false, true };
            var checkedCount = 0;
            var admitted = 0;
            var refused = 0;

            foreach (var weaponMods in bools)
                foreach (var equipmentMods in bools)
                    WithProductionLock(weaponMods, equipmentMods, () =>
                    {
                        foreach (var locked in bools)
                            foreach (var atlan in bools)
                                foreach (var kind in new[] { "plain", "shield", "jewelry" })
                                    foreach (var mask in masks)
                                    {
                                        WorldObject Target() => kind == "shield"
                                            ? Make(ItemType.Armor, EquipMask.Shield, locked: locked, atlan: atlan, combatUse: CombatUse.Shield, mask: mask)
                                            : kind == "jewelry"
                                                ? Make(ItemType.Jewelry, (EquipMask)196608, locked: locked, atlan: atlan, mask: mask)
                                                : Make(ItemType.MeleeWeapon, locked: locked, atlan: atlan, mask: mask);

                                        var gemPasses = !TinkerLock.IsRefused(MakeGem(true), Target());
                                        var anyPasses = false;
                                        var detail = "";
                                        foreach (var m in materials)
                                        {
                                            var passes = !TinkerLock.IsRefused(Make(ItemType.TinkeringMaterial, material: m), Target());
                                            detail += $" {m}={passes}";
                                            anyPasses |= passes;
                                        }

                                        var label = $"locked={locked} atlan={atlan} kind={kind} mask={mask?.ToString() ?? "null"} weaponMods={weaponMods} equipmentMods={equipmentMods} gem={gemPasses}{detail}";
                                        Assert.AreEqual(anyPasses, gemPasses, label);

                                        checkedCount++;
                                        if (gemPasses && (locked || atlan || mask.HasValue))
                                            admitted++;
                                        else if (!gemPasses)
                                            refused++;
                                    }
                    });

            Assert.AreEqual(288, checkedCount, "2 x 2 flags, 2 x 2 x 3 x 6 targets");
            Assert.IsTrue(admitted > 0 && refused > 0, "the matrix exercises both outcomes");
        }

        [TestMethod]
        public void Production_DriftAtlanWithWeaponModsOff_RefusesDriftLock()
        {
            WithProductionLock(false, true, () =>
            {
                Assert.IsTrue(TinkerLock.IsRefused(MakeGem(true), Make(ItemType.MeleeWeapon, atlan: true)));
            });
        }
    }
}
