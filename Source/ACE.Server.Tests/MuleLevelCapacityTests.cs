using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: MuleLevelCapacity, per-level setting x (max level - 1) floored at 0. Seeds both settings in
    /// TestInitialize and restores them in TestCleanup, so the class passes alone.
    /// </summary>
    [TestClass]
    public class MuleLevelCapacityTests
    {
        private long savedVault;
        private long savedListings;

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        [TestInitialize]
        public void Setup()
        {
            savedVault = PropertyManager.GetLong(MuleLevelCapacity.VaultKey).Item;
            savedListings = PropertyManager.GetLong(MuleLevelCapacity.ListingsKey).Item;
            Assert.IsTrue(PropertyManager.ModifyLong(MuleLevelCapacity.VaultKey, 5));
            Assert.IsTrue(PropertyManager.ModifyLong(MuleLevelCapacity.ListingsKey, 1));
        }

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyLong(MuleLevelCapacity.VaultKey, savedVault);
            PropertyManager.ModifyLong(MuleLevelCapacity.ListingsKey, savedListings);
        }

        [TestMethod]
        public void LevelOne_GivesNothing()
        {
            Assert.AreEqual(0, MuleLevelCapacity.VaultEntries(1));
            Assert.AreEqual(0, MuleLevelCapacity.Listings(1));
        }

        [TestMethod]
        public void TheFloorLevel_GivesFortyFiveEntriesAndNineListings()
        {
            // the owner's level floor (MuleLevelStore.MinLevel = 10): 5 x 9 and 1 x 9, from literals
            Assert.AreEqual(10, MuleLevelStore.MinLevel);
            Assert.AreEqual(45, MuleLevelCapacity.VaultEntries(MuleLevelStore.MinLevel));
            Assert.AreEqual(9, MuleLevelCapacity.Listings(MuleLevelStore.MinLevel));
        }

        [TestMethod]
        public void LevelHundred_GivesNinetyNineLevelsOfBonus()
        {
            Assert.AreEqual(495, MuleLevelCapacity.VaultEntries(100));
            Assert.AreEqual(99, MuleLevelCapacity.Listings(100));
        }

        [TestMethod]
        public void BelowOneOrANegativeSetting_FloorsAtZero()
        {
            Assert.AreEqual(0, MuleLevelCapacity.VaultEntries(0));
            Assert.AreEqual(0, MuleLevelCapacity.Listings(-5));

            Assert.IsTrue(PropertyManager.ModifyLong(MuleLevelCapacity.VaultKey, -3));
            Assert.AreEqual(0, MuleLevelCapacity.VaultEntries(100));
        }

        [TestMethod]
        public void AnAbsurdSetting_ClampsToIntMax()
        {
            Assert.IsTrue(PropertyManager.ModifyLong(MuleLevelCapacity.VaultKey, long.MaxValue / 2));
            Assert.AreEqual(int.MaxValue, MuleLevelCapacity.VaultEntries(100));
        }

        [TestMethod]
        public void ChangedSetting_IsReadLive()
        {
            Assert.IsTrue(PropertyManager.ModifyLong(MuleLevelCapacity.ListingsKey, 3));
            Assert.AreEqual(30, MuleLevelCapacity.Listings(11));
        }

        [TestMethod]
        public void Declared_defaults_match_the_fallbacks_and_the_shipped_defaults()
        {
            // A truly absent key cannot be exercised here: PropertyManager.GetLong falls through to the shard config database,
            // which a unit test has no connection to. So this pins the two places the default is written.
            Assert.AreEqual(5L, MuleLevelCapacity.DefaultVaultPerLevel);
            Assert.AreEqual(1L, MuleLevelCapacity.DefaultListingsPerLevel);
            Assert.AreEqual(5L, DefaultPropertyManager.DefaultLongProperties[MuleLevelCapacity.VaultKey].Item);
            Assert.AreEqual(1L, DefaultPropertyManager.DefaultLongProperties[MuleLevelCapacity.ListingsKey].Item);
        }

        [TestMethod]
        public void Level_one_reads_no_setting_at_all()
        {
            // Removing the cached keys would force a DB read, which has no connection here; level 1 must not need one.
            Assert.AreEqual(0, MuleLevelCapacity.VaultEntries(1));
            Assert.AreEqual(0, MuleLevelCapacity.Listings(1));
        }
    }
}
