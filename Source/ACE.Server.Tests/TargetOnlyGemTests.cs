using System.Collections.Generic;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The Gem.UseGem target-less guard keys on Gem.IsTargetOnlyGem: the Drift Lock and the Jewelers Aspect Gem must
    /// not reach the generic consume at the bottom of UseGem. UseGem needs a live Player, so the predicate is the seam.
    /// </summary>
    [TestClass]
    public class TargetOnlyGemTests
    {
        private static int nextGuid = 0x7F5C0000;

        private static Gem Make(PropertyBool? marker)
        {
            var bools = new Dictionary<PropertyBool, bool>();
            if (marker.HasValue) bools[marker.Value] = true;

            var weenie = new Weenie
            {
                WeenieClassId = 1998000,
                WeenieType = WeenieType.Gem,
                PropertiesBool = bools,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Test Gem" } },
            };

            return new Gem(weenie, new ObjectGuid((uint)nextGuid++));
        }

        [TestMethod]
        public void DriftLock_IsTargetOnly() => Assert.IsTrue(Gem.IsTargetOnlyGem(Make(PropertyBool.DriftLockItem)));

        [TestMethod]
        public void JewelersAspectGem_IsTargetOnly() => Assert.IsTrue(Gem.IsTargetOnlyGem(Make(PropertyBool.JewelryAspectGem)));

        [TestMethod]
        public void OrdinaryGem_IsNotTargetOnly() => Assert.IsFalse(Gem.IsTargetOnlyGem(Make(null)));
    }
}
