using ACE.Entity.Enum;
using ACE.Server.AutoTest;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.AutoTest
{
    [TestClass]
    public class AutoTestGuardTests
    {
        [DataTestMethod]
        [DataRow(WeenieType.Generic)]
        [DataRow(WeenieType.Coin)]
        [DataRow(WeenieType.Food)]
        [DataRow(WeenieType.MeleeWeapon)]
        [DataRow(WeenieType.Caster)]
        [DataRow(WeenieType.Container)]
        [DataRow(WeenieType.Clothing)]
        [DataRow(WeenieType.Stackable)]
        [DataRow(WeenieType.Key)]
        [DataRow(WeenieType.Gem)]
        public void CanGive_CarriableItems(WeenieType type) => Assert.IsTrue(AutoTestGuard.CanGive(type));

        [DataTestMethod]
        [DataRow(WeenieType.Creature)]
        [DataRow(WeenieType.Portal)]
        [DataRow(WeenieType.House)]
        [DataRow(WeenieType.Hook)]
        [DataRow(WeenieType.Storage)]
        [DataRow(WeenieType.Vendor)]
        [DataRow(WeenieType.Door)]
        [DataRow(WeenieType.Chest)]
        [DataRow(WeenieType.Admin)]
        [DataRow(WeenieType.Corpse)]
        [DataRow(WeenieType.LifeStone)]
        [DataRow(WeenieType.Undef)]
        public void CanGive_RefusesFixturesAndCreatures(WeenieType type) => Assert.IsFalse(AutoTestGuard.CanGive(type));
    }
}
