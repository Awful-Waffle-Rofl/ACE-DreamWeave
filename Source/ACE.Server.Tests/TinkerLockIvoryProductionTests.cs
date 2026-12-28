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
    /// Production TinkerLock.IsRefused(WorldObject, WorldObject) / IvoryAdmits(WorldObject, WorldObject) over real objects
    /// (owner ask 2026-12-06): an Ivory source (21055, 30092) is admitted by the TinkerLocked lock, the Drift Atlan rule and
    /// the salvage allow-list mask only when the target's own Ivoryable bool is true.
    /// </summary>
    [TestClass]
    public class TinkerLockIvoryProductionTests
    {
        private const uint Ivory = 21055;
        private const uint RareEternalIvory = 30092;
        private const uint TargetWcid = 1008269;

        private static uint nextGuid = 0x7DE00000;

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

        private static WorldObject Make(uint wcid, string name, Dictionary<PropertyBool, bool> bools = null, Dictionary<PropertyInt, int> ints = null)
        {
            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                WeenieType = WeenieType.Generic,
                PropertiesInt = ints ?? new Dictionary<PropertyInt, int>(),
                PropertiesBool = bools ?? new Dictionary<PropertyBool, bool>(),
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, name } },
            };

            return ACE.Server.Factories.WorldObjectFactory.CreateWorldObject(weenie, new ObjectGuid(nextGuid++));
        }

        private enum Kind { Locked, DriftAtlan, Mask }

        // ivoryable: null = property absent
        private static WorldObject Target(Kind kind, bool? ivoryable)
        {
            var bools = new Dictionary<PropertyBool, bool>();
            var ints = new Dictionary<PropertyInt, int>();

            if (kind == Kind.Locked) bools[PropertyBool.TinkerLocked] = true;
            if (kind == Kind.DriftAtlan) bools[PropertyBool.DriftAtlanWeapon] = true;
            if (kind == Kind.Mask) ints[PropertyInt.ModSalvageAllowMask] = 11;
            if (ivoryable.HasValue) bools[PropertyBool.Ivoryable] = ivoryable.Value;

            return Make(TargetWcid, "Test Weapon", bools, ints);
        }

        private static WorldObject IvorySource(uint wcid) => Make(wcid, "Ivory");

        [TestMethod]
        public void IvorySources_AreAdmittedByEveryLockKind_OnlyOnAnIvoryableTarget()
        {
            foreach (var kind in new[] { Kind.Locked, Kind.DriftAtlan, Kind.Mask })
            foreach (var wcid in new[] { Ivory, RareEternalIvory })
            {
                var source = IvorySource(wcid);

                Assert.IsFalse(TinkerLock.IsRefused(source, Target(kind, true)), $"{kind} {wcid} Ivoryable=true admitted");
                Assert.IsTrue(TinkerLock.IsRefused(source, Target(kind, null)), $"{kind} {wcid} Ivoryable absent refused");
                Assert.IsTrue(TinkerLock.IsRefused(source, Target(kind, false)), $"{kind} {wcid} Ivoryable=false refused");
            }
        }

        [TestMethod]
        public void NonIvorySource_IsStillRefused_OnAnIvoryableTarget()
        {
            foreach (var kind in new[] { Kind.Locked, Kind.DriftAtlan, Kind.Mask })
            foreach (var wcid in new uint[] { 21054, 21056, 30091, 30093, 20986 })
            {
                var target = Target(kind, true);
                Assert.IsTrue(TinkerLock.IsRefused(Make(wcid, "Other Salvage"), target), $"{kind} {wcid} refused");
            }
        }

        [TestMethod]
        public void IvoryAdmits_ReadsTheTargetsOwnIvoryable_AndTheSourcesWcid()
        {
            Assert.IsTrue(TinkerLock.IvoryAdmits(IvorySource(Ivory), Target(Kind.Locked, true)));
            Assert.IsTrue(TinkerLock.IvoryAdmits(IvorySource(RareEternalIvory), Target(Kind.Mask, true)));
            Assert.IsFalse(TinkerLock.IvoryAdmits(IvorySource(Ivory), Target(Kind.Locked, null)));
            Assert.IsFalse(TinkerLock.IvoryAdmits(IvorySource(Ivory), Target(Kind.Locked, false)));
            Assert.IsFalse(TinkerLock.IvoryAdmits(Make(21054, "Other"), Target(Kind.Locked, true)));

            // Ivoryable on the SOURCE does not count.
            var ivoryableSource = Make(21054, "Other", new Dictionary<PropertyBool, bool> { { PropertyBool.Ivoryable, true } });
            Assert.IsFalse(TinkerLock.IvoryAdmits(ivoryableSource, Target(Kind.Locked, false)));
        }

        [TestMethod]
        public void RefusalMessage_AgreesWithIsRefused_ForTheMaskCase()
        {
            var maskText = TinkerLock.ModSalvageMaskRefusalText(11);

            // Ivory on a non-Ivoryable masked target: refused, with the mask text.
            var refusedTarget = Target(Kind.Mask, false);
            Assert.IsTrue(TinkerLock.IsRefused(IvorySource(Ivory), refusedTarget));
            Assert.AreEqual(maskText, TinkerLock.RefusalMessage(IvorySource(Ivory), refusedTarget));

            // Ivory on an Ivoryable masked target: admitted, and the mask text is NOT what the message path picks.
            var admittedTarget = Target(Kind.Mask, true);
            Assert.IsFalse(TinkerLock.IsRefused(IvorySource(Ivory), admittedTarget));
            Assert.AreNotEqual(maskText, TinkerLock.RefusalMessage(IvorySource(Ivory), admittedTarget));
        }
    }
}
