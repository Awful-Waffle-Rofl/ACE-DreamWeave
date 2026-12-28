using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.WebCharacterSelect;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.WebCharacterSelect
{
    /// <summary>
    /// Which equipped items become look.held, and where. Items are real WorldObjects (no Player, so no static
    /// poisoning) given a CurrentWieldedLocation; the ObjDesc comes from a stub so no dat is needed.
    /// </summary>
    [TestClass]
    public class WebHeldSelectionTests
    {
        private static uint nextGuid = 0x7D300000;
        private static uint nextWcid = 993000;

        [ClassInitialize]
        public static void TestSetup(TestContext context)
        {
            DefaultPropertyManager.LoadDefaultProperties();
        }

        private static Weenie MakeWeenie(WeenieType type, ItemType itemType, uint setup, string name)
        {
            return new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = type,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, name } },
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.ItemType, (int)itemType } },
                PropertiesDID = new Dictionary<PropertyDataId, uint> { { PropertyDataId.Setup, setup } },
            };
        }

        private static WorldObject Sword(EquipMask slot, uint setup = 0x02000010)
        {
            var w = MakeWeenie(WeenieType.MeleeWeapon, ItemType.MeleeWeapon, setup, "Sword");
            w.PropertiesInt[PropertyInt.WeaponType] = (int)WeaponType.Sword;
            return new MeleeWeapon(w, new ObjectGuid(nextGuid++)) { CurrentWieldedLocation = slot };
        }

        private static WorldObject Claw(uint setup = 0x02000011)
        {
            var w = MakeWeenie(WeenieType.MeleeWeapon, ItemType.MeleeWeapon, setup, "Claw");
            w.PropertiesInt[PropertyInt.WeaponType] = (int)WeaponType.Unarmed;
            return new MeleeWeapon(w, new ObjectGuid(nextGuid++)) { CurrentWieldedLocation = EquipMask.Shield };
        }

        private static WorldObject Shield(uint setup = 0x02000012)
        {
            var w = MakeWeenie(WeenieType.Clothing, ItemType.Armor, setup, "Shield");
            w.PropertiesInt[PropertyInt.CombatUse] = (int)CombatUse.Shield;
            return new Clothing(w, new ObjectGuid(nextGuid++)) { CurrentWieldedLocation = EquipMask.Shield };
        }

        private static WorldObject Launcher(CombatStyle style, uint setup = 0x02000013)
        {
            var w = MakeWeenie(WeenieType.MissileLauncher, ItemType.MissileWeapon, setup, "Launcher");
            w.PropertiesInt[PropertyInt.DefaultCombatStyle] = (int)style;
            return new MissileLauncher(w, new ObjectGuid(nextGuid++)) { CurrentWieldedLocation = EquipMask.MissileWeapon };
        }

        private static WorldObject Wand(uint setup = 0x02000014)
        {
            var w = MakeWeenie(WeenieType.Caster, ItemType.Caster, setup, "Wand");
            return new Caster(w, new ObjectGuid(nextGuid++)) { CurrentWieldedLocation = EquipMask.Held };
        }

        private static WorldObject Arrows(uint setup = 0x02000015)
        {
            var w = MakeWeenie(WeenieType.Ammunition, ItemType.MissileWeapon, setup, "Arrows");
            return new Ammunition(w, new ObjectGuid(nextGuid++)) { CurrentWieldedLocation = EquipMask.MissileAmmo };
        }

        private static WorldObject Armor(EquipMask slot, uint setup = 0x02000016)
        {
            var w = MakeWeenie(WeenieType.Clothing, ItemType.Armor, setup, "Cuirass");
            return new Clothing(w, new ObjectGuid(nextGuid++)) { CurrentWieldedLocation = slot };
        }

        private static List<WebHeldSource> Select(params WorldObject[] items) => WebHeldSelection.Select(items, _ => new ObjDesc());

        [TestMethod]
        public void SwordAndShield_PinsBothHoldPoints()
        {
            var held = Select(Sword(EquipMask.MeleeWeapon), Shield());

            Assert.AreEqual(2, held.Count);
            Assert.AreEqual((uint)ParentLocation.RightHand, held[0].Loc);
            Assert.AreEqual((uint)Placement.RightHandCombat, held[0].Placement);
            Assert.AreEqual((uint)ParentLocation.Shield, held[1].Loc);
            Assert.AreEqual((uint)Placement.Shield, held[1].Placement);
        }

        [TestMethod]
        public void DualWield_OffHandSwordHoldsAtLeftWeapon()
        {
            var held = Select(Sword(EquipMask.MeleeWeapon, 0x02000020), Sword(EquipMask.Shield, 0x02000021));

            CollectionAssert.AreEqual(new[] { (uint)ParentLocation.RightHand, (uint)ParentLocation.LeftWeapon }, held.Select(h => h.Loc).ToArray());
            Assert.AreEqual((uint)Placement.RightHandNonCombat, held[1].Placement);
        }

        [TestMethod]
        public void Claw_HoldsAtLeftUnarmed()
        {
            var held = Select(Claw());

            Assert.AreEqual((uint)ParentLocation.LeftUnarmed, held.Single().Loc);
            Assert.AreEqual((uint)Placement.RightHandNonCombat, held.Single().Placement);
        }

        [TestMethod]
        public void Bow_HoldsInTheLeftHand_AndCrossbowToo_ButAThrownLauncherUsesTheRight()
        {
            Assert.AreEqual((uint)ParentLocation.LeftHand, Select(Launcher(CombatStyle.Bow)).Single().Loc);
            Assert.AreEqual((uint)Placement.LeftHand, Select(Launcher(CombatStyle.Bow)).Single().Placement);
            Assert.AreEqual((uint)ParentLocation.LeftHand, Select(Launcher(CombatStyle.Crossbow)).Single().Loc);
            Assert.AreEqual((uint)ParentLocation.RightHand, Select(Launcher(CombatStyle.ThrownWeapon)).Single().Loc);
        }

        [TestMethod]
        public void TwoHanded_AndCaster_HoldInTheRightHand()
        {
            var held = Select(Sword(EquipMask.TwoHanded), Wand());

            Assert.AreEqual(2, held.Count);
            Assert.IsTrue(held.All(h => h.Loc == (uint)ParentLocation.RightHand && h.Placement == (uint)Placement.RightHandCombat));
        }

        [TestMethod]
        public void Ammo_IsNeverSelected_EvenWithABowEquipped()
        {
            var held = Select(Launcher(CombatStyle.Bow), Arrows());

            Assert.AreEqual(1, held.Count);
            Assert.AreEqual(0x02000013u, held[0].SetupId);
        }

        [TestMethod]
        public void WornArmorAndClothing_AreNeverSelected()
        {
            Assert.AreEqual(0, Select(Armor(EquipMask.ChestArmor), Armor(EquipMask.HeadWear), Armor(EquipMask.Cloak), Armor(EquipMask.ChestArmor | EquipMask.AbdomenArmor)).Count);
        }

        [TestMethod]
        public void UnwieldedItems_AndNullEntries_AreIgnored()
        {
            var loose = Sword(EquipMask.MeleeWeapon);
            loose.CurrentWieldedLocation = null;

            Assert.AreEqual(0, Select(loose, null).Count);
            Assert.AreEqual(0, WebHeldSelection.Select(null, _ => new ObjDesc()).Count);
        }

        [TestMethod]
        public void Order_IsLocAscendingThenSetup_WhateverTheInputOrder()
        {
            var a = Select(Shield(0x02000099), Sword(EquipMask.MeleeWeapon, 0x02000050), Claw(0x02000040), Sword(EquipMask.MeleeWeapon, 0x02000030));

            CollectionAssert.AreEqual(new[] { 1u, 1u, 3u, 9u }, a.Select(h => h.Loc).ToArray());
            CollectionAssert.AreEqual(new[] { 0x02000030u, 0x02000050u, 0x02000099u, 0x02000040u }, a.Select(h => h.SetupId).ToArray());
        }

        [TestMethod]
        public void FullTies_AreBrokenByGuid_SoBothInputOrdersAgree()
        {
            // Same loc, setup and placement: only the guid tells them apart.
            var first = Sword(EquipMask.MeleeWeapon, 0x02000077);
            var second = Sword(EquipMask.Held, 0x02000077);

            var ab = Select(first, second).Select(h => h.Guid).ToArray();
            var ba = Select(second, first).Select(h => h.Guid).ToArray();

            CollectionAssert.AreEqual(ab, ba);
            CollectionAssert.AreEqual(new[] { first.Guid.Full, second.Guid.Full }, ab);
        }

        [TestMethod]
        public void Scale_IsTheItemsObjScale_AndTheObjDescIsTheOnePassedFor_ThatItem()
        {
            var big = Sword(EquipMask.MeleeWeapon);
            big.ObjScale = 1.5f;
            var od = new ObjDesc { PaletteID = 0x0400ABCD };

            var held = WebHeldSelection.Select(new[] { big }, item => ReferenceEquals(item, big) ? od : null);

            Assert.AreEqual(1.5f, held.Single().Scale);
            Assert.AreSame(od, held.Single().ObjDesc);
            Assert.IsNull(Select(Sword(EquipMask.MeleeWeapon)).Single().Scale);
        }

        [TestMethod]
        public void SelectedItems_EncodeAndDecodeThroughTheCodec()
        {
            var text = WebHeldSnapshot.Encode(Select(Sword(EquipMask.MeleeWeapon), Shield()));

            Assert.IsTrue(WebHeldSnapshot.TryDecode(text, out var items));
            CollectionAssert.AreEqual(new[] { 1u, 3u }, items.Select(i => i.Loc).ToArray());
        }
    }
}
