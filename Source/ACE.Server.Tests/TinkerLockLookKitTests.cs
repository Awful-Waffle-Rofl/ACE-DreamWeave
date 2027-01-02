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
    /// Look kits (Tailoring.IsLookKit) pass the TinkerLocked lock and the Drift Atlan rule in production
    /// TinkerLock.IsRefused(WorldObject, WorldObject). Reduction tools, layering tools and salvage do not, and the
    /// salvage allow-list mask still decides for an item that carries one.
    /// </summary>
    [TestClass]
    public class TinkerLockLookKitTests
    {
        private static readonly uint[] LookKits =
        {
            Tailoring.ArmorTailoringKit, Tailoring.WeaponTailoringKit, 1004314, 1004315,
            Tailoring.LeatherVest, Tailoring.WingedCoat, Tailoring.PlatemailGauntlets, Tailoring.YoroiGirth, Tailoring.YoroiGreaves,
            Tailoring.Heaume, Tailoring.YoroiLeggings, Tailoring.AmuliLeggings, Tailoring.YoroiPauldrons, Tailoring.CeldonSleeves,
            Tailoring.LeatherBoots, Tailoring.Tentacles, Tailoring.DarkHeart,
        };

        private static readonly uint[] OtherTools =
        {
            Tailoring.ArmorMainReductionTool, Tailoring.ArmorLowerReductionTool, Tailoring.ArmorMiddleReductionTool,
            Tailoring.ArmorLayeringToolTop, Tailoring.ArmorLayeringToolBottom,
            1004312, 1004313, 1004316, 1004317, 1004318,
        };

        private const uint Steel = 20993;
        private const uint TargetWcid = 1007451;

        private static uint nextGuid = 0x7DF80000;

        private System.Func<uint, uint, bool> savedCookbook;

        [TestInitialize]
        public void Init()
        {
            savedCookbook = TinkerLock.HasCookbookRow;

            TinkerLock.HasCookbookRow = (src, tgt) => false;
            PropertyManager.ModifyBool("weapon_mods_enabled", true);
            PropertyManager.ModifyBool("equipment_mods_enabled", true);
        }

        [TestCleanup]
        public void Cleanup()
        {
            TinkerLock.HasCookbookRow = savedCookbook;
            PropertyManager.ModifyBool("weapon_mods_enabled", DefaultPropertyManager.DefaultBooleanProperties["weapon_mods_enabled"].Item);
            PropertyManager.ModifyBool("equipment_mods_enabled", DefaultPropertyManager.DefaultBooleanProperties["equipment_mods_enabled"].Item);
        }

        private static WorldObject Make(uint wcid, bool locked = false, bool driftAtlan = false, int? mask = null)
        {
            var bools = new Dictionary<PropertyBool, bool>();
            var ints = new Dictionary<PropertyInt, int>();

            if (locked) bools[PropertyBool.TinkerLocked] = true;
            if (driftAtlan) bools[PropertyBool.DriftAtlanWeapon] = true;
            if (mask.HasValue) ints[PropertyInt.ModSalvageAllowMask] = mask.Value;

            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                WeenieType = WeenieType.Generic,
                PropertiesInt = ints,
                PropertiesBool = bools,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Test Item" } },
            };

            return ACE.Server.Factories.WorldObjectFactory.CreateWorldObject(weenie, new ObjectGuid(nextGuid++));
        }

        [TestMethod]
        public void IsLookKit_KitsAndIntermediatesOnly()
        {
            foreach (var wcid in LookKits)
                Assert.IsTrue(Tailoring.IsLookKit(wcid), $"{wcid}");

            foreach (var wcid in OtherTools)
            {
                Assert.IsTrue(Tailoring.IsTailoringKit(wcid), $"{wcid} is still a tailoring kit");
                Assert.IsFalse(Tailoring.IsLookKit(wcid), $"{wcid}");
            }

            Assert.IsFalse(Tailoring.IsLookKit(Steel));
        }

        [TestMethod]
        public void LookKits_PassTheLockAndTheDriftAtlanRule()
        {
            foreach (var wcid in LookKits)
            {
                Assert.IsFalse(TinkerLock.IsRefused(Make(wcid), Make(TargetWcid, locked: true)), $"{wcid} locked");
                Assert.IsFalse(TinkerLock.IsRefused(Make(wcid), Make(TargetWcid, driftAtlan: true)), $"{wcid} drift");
                Assert.IsFalse(TinkerLock.IsRefused(Make(wcid), Make(TargetWcid, locked: true, driftAtlan: true)), $"{wcid} both");
            }
        }

        [TestMethod]
        public void OtherToolsAndSalvage_AreStillRefused()
        {
            foreach (var wcid in new List<uint>(OtherTools) { Steel })
            {
                Assert.IsTrue(TinkerLock.IsRefused(Make(wcid), Make(TargetWcid, locked: true)), $"{wcid} locked");
                Assert.IsTrue(TinkerLock.IsRefused(Make(wcid), Make(TargetWcid, driftAtlan: true)), $"{wcid} drift");
            }
        }

        [TestMethod]
        public void TheMaskStillDecides_ForLookKits()
        {
            var allowed = TinkerLock.ModSalvageTailoringBit;

            foreach (var wcid in LookKits)
            foreach (var locked in new[] { false, true })
            {
                Assert.IsFalse(TinkerLock.IsRefused(Make(wcid), Make(TargetWcid, locked: locked, mask: allowed)), $"{wcid} locked={locked} bit set");
                Assert.IsTrue(TinkerLock.IsRefused(Make(wcid), Make(TargetWcid, locked: locked, mask: 7)), $"{wcid} locked={locked} bit clear");
            }
        }
    }
}
