using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum.Properties;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: a character's level-up refreshes the account's cached vault capacity (the mule level cap follows the account's
    /// best character), through the same seam a mule level-up uses (Player.MuleRefreshVaultCaps). A storage mule and a character at or below
    /// the level floor cannot change the cap, so they do not refresh.
    ///
    /// Replaces Player.MuleRefreshVaultCaps with a recorder and restores it through Player.ResetMuleXpSeams in TestCleanup; reads no
    /// PropertyManager key, so the class passes alone.
    /// </summary>
    [TestClass]
    public class MuleCapRefreshOnLevelUpTests
    {
        private List<uint> refreshed;

        [ClassInitialize]
        public static void Init(TestContext _) => FightingMuleTestKit.EnsureReady();

        [TestInitialize]
        public void Setup()
        {
            refreshed = new List<uint>();
            Player.MuleRefreshVaultCaps = accountId => refreshed.Add(accountId);
        }

        [TestCleanup]
        public void Cleanup() => Player.ResetMuleXpSeams();

        private static Player Character(uint account, int level, bool isMule = false)
        {
            var player = FightingMuleTestKit.BarePlayer(account, "Ann");
            player.SetProperty(PropertyInt.Level, level);

            if (isMule)
                player.SetProperty(PropertyBool.IsMule, true);

            return player;
        }

        [TestMethod]
        public void A_character_above_the_floor_refreshes_its_accounts_capacity()
        {
            Character(9951, 25).RefreshMuleCapAfterLevelUp();

            CollectionAssert.AreEqual(new uint[] { 9951 }, refreshed);
        }

        [TestMethod]
        public void A_storage_mule_a_character_at_the_floor_and_an_unknown_account_do_not_refresh()
        {
            Character(9951, 180, isMule: true).RefreshMuleCapAfterLevelUp();
            Character(9951, MuleLevelStore.MinLevel).RefreshMuleCapAfterLevelUp();
            Character(9951, 3).RefreshMuleCapAfterLevelUp();
            Character(0, 50).RefreshMuleCapAfterLevelUp();

            Assert.AreEqual(0, refreshed.Count);
        }

        [TestMethod]
        public void The_level_up_path_calls_the_refresh_after_the_level_is_set_with_no_store_lock_involved()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Xp.cs"), "private void CheckForLevelup(");

            var call = body.IndexOf("RefreshMuleCapAfterLevelUp();", System.StringComparison.Ordinal);
            var level = body.IndexOf("Level++;", System.StringComparison.Ordinal);

            Assert.IsTrue(call > level && level >= 0, "the refresh runs after the level has been raised");
            Assert.IsFalse(body.Contains("lock ("), "CheckForLevelup holds no lock around it");
        }
    }
}
