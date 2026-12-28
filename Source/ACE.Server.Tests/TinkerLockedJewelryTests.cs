using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The tinker-locked-jewelry exception (owner ruling 2026-11-30, player report "Aspect on Glass Turtle Bracelet"; today
    /// only the Glass Turtle Bracelet, 1007453): a target that is TinkerLocked AND a ring, bracelet or necklace
    /// (JewelryAspectMath.IsAspectablePiece) admits the Jewelers Aspect Gem and Green Jade (bag or Hammer). Every other source
    /// stays refused, and the other Grael rares (orb, shield, gauntlets) are unaffected. Keyed on properties, never on wcid.
    /// The production IsRefused(WorldObject, WorldObject) test seeds the two PropertyManager keys that path reads and restores
    /// them in a finally, and replaces the TinkerLock.HasCookbookRow seam (no world database under the harness).
    /// </summary>
    [TestClass]
    public class TinkerLockedJewelryTests
    {
        private static uint nextWcid = 9_420_000;
        private static uint nextGuid = 0x7E3B0000;

        [ClassInitialize]
        public static void Setup(TestContext context)
        {
            DefaultPropertyManager.LoadDefaultProperties();
        }

        // ---- the pure core -----------------------------------------------------------------------------------------

        private static bool Refused(bool locked, bool aspectable, bool gem, bool jade, bool manaStone = false, bool cookbook = false)
        {
            // the production shape: the exception's answer is computed once and handed to the core (the shield exception
            // is false for jewelry, so the OR production applies reduces to this)
            var admits = TinkerLock.LockedJewelryAdmits(locked, aspectable, gem, jade);

            return TinkerLock.IsRefused(targetLocked: locked, lockExceptionAdmits: admits, targetIsDriftAtlan: false, sourceIsManaStone: manaStone,
                hasCookbookRow: cookbook, sourceIsWeaponModMaterial: false, weaponModsEnabled: true, sourceIsParagonModSource: false, ivoryAdmits: false);
        }

        [TestMethod]
        public void LockedJewelry_AspectGemAndGreenJade_AreAdmitted()
        {
            Assert.IsTrue(TinkerLock.LockedJewelryAdmits(true, true, sourceIsAspectGem: true, sourceIsGreenJade: false), "Aspect Gem");
            Assert.IsTrue(TinkerLock.LockedJewelryAdmits(true, true, sourceIsAspectGem: false, sourceIsGreenJade: true), "Green Jade");

            Assert.IsFalse(Refused(locked: true, aspectable: true, gem: true, jade: false), "Aspect Gem passes the lock");
            Assert.IsFalse(Refused(locked: true, aspectable: true, gem: false, jade: true), "Green Jade passes the lock");
        }

        [TestMethod]
        public void LockedJewelry_OrdinarySalvage_StaysRefused()
        {
            Assert.IsFalse(TinkerLock.LockedJewelryAdmits(true, true, false, false));
            Assert.IsTrue(Refused(locked: true, aspectable: true, gem: false, jade: false), "e.g. Steel on the locked bracelet");

            // the lock's own exemptions still stand
            Assert.IsFalse(Refused(locked: true, aspectable: true, gem: false, jade: false, manaStone: true), "mana stone");
            Assert.IsFalse(Refused(locked: true, aspectable: true, gem: false, jade: false, cookbook: true), "exact cook_book pair");
        }

        [TestMethod]
        public void LockedNonJewelry_IsNotAffected_ByTheJewelryException()
        {
            Assert.IsFalse(TinkerLock.LockedJewelryAdmits(true, false, true, false), "Aspect Gem on a locked non-jewelry piece");
            Assert.IsFalse(TinkerLock.LockedJewelryAdmits(true, false, false, true), "Green Jade on a locked non-jewelry piece");
            Assert.IsTrue(Refused(locked: true, aspectable: false, gem: true, jade: false));
            Assert.IsTrue(Refused(locked: true, aspectable: false, gem: false, jade: true));
        }

        [TestMethod]
        public void NotLocked_NeedsNoException()
        {
            foreach (var aspectable in new[] { true, false })
                foreach (var gem in new[] { true, false })
                    foreach (var jade in new[] { true, false })
                    {
                        Assert.IsFalse(TinkerLock.LockedJewelryAdmits(false, aspectable, gem, jade), "the exception needs the lock");
                        Assert.IsFalse(Refused(locked: false, aspectable: aspectable, gem: gem, jade: jade));
                    }
        }

        // ---- the production predicate over real objects ------------------------------------------------------------

        private static WorldObject Make(ItemType itemType, EquipMask? locations = null, MaterialType? material = null, bool locked = false,
            CombatUse? combatUse = null)
        {
            var ints = new Dictionary<PropertyInt, int> { { PropertyInt.ItemType, (int)itemType } };

            if (locations.HasValue)
                ints[PropertyInt.ValidLocations] = (int)locations.Value;
            if (material.HasValue)
                ints[PropertyInt.MaterialType] = (int)material.Value;
            if (combatUse.HasValue)
                ints[PropertyInt.CombatUse] = (int)combatUse.Value;

            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Generic,
                PropertiesInt = ints,
                PropertiesBool = locked ? new Dictionary<PropertyBool, bool> { { PropertyBool.TinkerLocked, true } } : new Dictionary<PropertyBool, bool>(),
            };

            return new GenericObject(weenie, new ObjectGuid(nextGuid++));
        }

        /// <summary>The Glass Turtle Bracelet's own shape (1007453): ItemType 8 Jewelry, ValidLocations 196608 WristWear, TinkerLocked.</summary>
        private static WorldObject LockedBracelet() => Make(ItemType.Jewelry, (EquipMask)196608, locked: true);

        private static WorldObject AspectGem()
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Gem,
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.ItemType, (int)ItemType.Gem } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.JewelryAspectGem, true } },
            };

            return new Gem(weenie, new ObjectGuid(nextGuid++));
        }

        private static WorldObject Bag(MaterialType m) => Make(ItemType.TinkeringMaterial, material: m);

        private static IEnumerable<(string name, WorldObject source)> AdmittedSources()
        {
            yield return ("Jewelers Aspect Gem", AspectGem());
            yield return ("Green Jade bag (or Hammer: same ItemType and MaterialType)", Bag(MaterialType.GreenJade));
        }

        [TestMethod]
        public void Production_LockedBracelet_AdmitsTheGemAndGreenJade()
        {
            Assert.IsTrue(TinkerLock.IsLockedJewelry(LockedBracelet()), "harness: the bracelet shape is locked jewelry");

            foreach (var (name, source) in AdmittedSources())
            {
                Assert.IsTrue(TinkerLock.LockedJewelryAdmits(source, LockedBracelet()), name);
                Assert.IsFalse(TinkerLock.LockedShieldAdmits(source, LockedBracelet()), name + ": the shield exception plays no part");
            }
        }

        [TestMethod]
        public void Production_LockedBracelet_OrdinarySalvageIsNotAdmitted()
        {
            Assert.IsFalse(TinkerLock.LockedJewelryAdmits(Bag(MaterialType.Steel), LockedBracelet()), "Steel");
            Assert.IsFalse(TinkerLock.LockedJewelryAdmits(Bag(MaterialType.Sunstone), LockedBracelet()), "Sunstone");
            Assert.IsFalse(TinkerLock.LockedJewelryAdmits(Make(ItemType.Gem, material: MaterialType.GreenJade), LockedBracelet()),
                "a green jade GEM (not salvage) is not Green Jade");
            Assert.IsFalse(TinkerLock.LockedJewelryAdmits(null, LockedBracelet()), "a station has no source");
        }

        [TestMethod]
        public void Production_OtherGraelRares_AreNotAffected()
        {
            var orb = Make(ItemType.Caster, EquipMask.Held, locked: true);
            var shield = Make(ItemType.Armor, EquipMask.Shield, locked: true, combatUse: CombatUse.Shield);
            var gauntlets = Make(ItemType.Armor, EquipMask.HandWear, locked: true);

            foreach (var (name, source) in AdmittedSources())
            {
                Assert.IsFalse(TinkerLock.LockedJewelryAdmits(source, orb), name + " on the locked orb");
                Assert.IsFalse(TinkerLock.LockedJewelryAdmits(source, shield), name + " on the locked shield");
                Assert.IsFalse(TinkerLock.LockedJewelryAdmits(source, gauntlets), name + " on the locked gauntlets");
            }
        }

        [TestMethod]
        public void IsLockedJewelry_KeysOnTinkerLockedAndAspectablePiece()
        {
            Assert.IsTrue(TinkerLock.IsLockedJewelry(LockedBracelet()));
            Assert.IsTrue(TinkerLock.IsLockedJewelry(Make(ItemType.Jewelry, EquipMask.NeckWear, locked: true)), "a locked necklace");
            Assert.IsFalse(TinkerLock.IsLockedJewelry(Make(ItemType.Jewelry, (EquipMask)196608)), "an unlocked bracelet needs no exception");
            Assert.IsFalse(TinkerLock.IsLockedJewelry(Make(ItemType.Jewelry, EquipMask.TrinketOne, locked: true)), "a locked trinket is not aspectable");
            Assert.IsFalse(TinkerLock.IsLockedJewelry(null));
        }

        [TestMethod]
        public void RefusalText_LockedKnotBracelet_KeepsTheKnotText()
        {
            var bracelet = LockedBracelet();
            bracelet.SetProperty(PropertyFloat.KnotTraitShieldTrade, 0.5);
            Assert.IsTrue(TinkerLock.IsKnotItem(bracelet), "harness: a Knot item");

            Assert.AreEqual(TinkerLock.KnotRefusalText, TinkerLock.RefusalMessage(Bag(MaterialType.Steel), bracelet), "a refused source keeps the existing text");
        }

        /// <summary>A Salvage Hammer of a material: TinkeringMaterial with charges, the shape SalvageTool.IsSalvageTool reads.</summary>
        internal static WorldObject Hammer(MaterialType m)
        {
            var hammer = Bag(m);
            hammer.SetProperty(PropertyInt.SalvageToolCharges, 10);
            hammer.SetProperty(PropertyInt.Structure, 10);
            hammer.SetProperty(PropertyInt.MaxStructure, 10);
            return hammer;
        }

        /// <summary>
        /// Runs <paramref name="body"/> with the keys production IsRefused reads seeded, and no cook_book rows. Restores both
        /// keys to their defaults and the cook_book seam in a finally.
        /// </summary>
        internal static void WithProductionLock(System.Action body)
        {
            var savedCookbook = TinkerLock.HasCookbookRow;
            try
            {
                PropertyManager.ModifyBool("weapon_mods_enabled", true);
                PropertyManager.ModifyBool("equipment_mods_enabled", true);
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
        public void ProductionIsRefused_LockedBracelet_AdmitsGemAndGreenJade_RefusesSteel()
        {
            WithProductionLock(() =>
            {
                var bracelet = LockedBracelet();


                Assert.IsFalse(TinkerLock.IsRefused(AspectGem(), bracelet), "Jewelers Aspect Gem");
                Assert.IsFalse(TinkerLock.IsRefused(Bag(MaterialType.GreenJade), bracelet), "Green Jade bag");
                Assert.IsFalse(TinkerLock.IsRefused(Hammer(MaterialType.GreenJade), bracelet), "Green Jade Hammer");

                Assert.IsTrue(TinkerLock.IsRefused(Bag(MaterialType.Steel), bracelet), "Steel bag");
                Assert.IsTrue(TinkerLock.IsRefused(Hammer(MaterialType.Steel), bracelet), "Steel Hammer");

                // the other Grael rares: the gem and the jade stay refused on the locked gauntlets
                var gauntlets = Make(ItemType.Armor, EquipMask.HandWear, locked: true);
                Assert.IsTrue(TinkerLock.IsRefused(AspectGem(), gauntlets), "Aspect Gem on locked gauntlets");
                Assert.IsTrue(TinkerLock.IsRefused(Bag(MaterialType.GreenJade), gauntlets), "Green Jade on locked gauntlets");
            });
        }

        [TestMethod]
        public void ProductionIsRefused_UsesLockedJewelryAdmits_SourceScan()
        {
            var source = PooledLootSourceText.Read("Source/ACE.Server/Entity/TinkerLock.cs");
            var body = PooledLootSourceText.MethodBody(source, "public static bool IsRefused(WorldObject source, WorldObject target)");

            StringAssert.Contains(body, "var lockedJewelryAdmits = LockedJewelryAdmits(source, target);");
            StringAssert.Contains(body, "if (IsRefused(targetLocked, lockedShieldAdmits || lockedJewelryAdmits, ");
        }
    }
}
