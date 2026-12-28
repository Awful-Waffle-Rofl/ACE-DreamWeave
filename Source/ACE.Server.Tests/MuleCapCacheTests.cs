using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: the default level-cap source (MuleLevelStore.DefaultAccountCharacterMaxLevel) caches an account's best
    /// character level, because an OFFLINE character's IsDeleted and IsPendingDeletion are shard-database reads and the cap is read on
    /// every XP award and capacity read. A counting fake stands in for those reads (FakeCharacter.FlagReads). The cache is invalidated
    /// by a level-up, a login or logout, and a delete or restore, and a failing lookup serves the last known value, else the floor.
    ///
    /// Reads no PropertyManager key; every store seam it replaces, and Player's mule seams, are restored in TestCleanup, so the class passes alone.
    /// </summary>
    [TestClass]
    public class MuleCapCacheTests
    {
        private const uint Account = 9731;

        private DateTime clock;
        private List<MuleLevelCapTests.FakeCharacter> characters;
        private int sourceCalls;
        private bool sourceThrows;

        private Func<uint, int> oldCap;
        private Func<uint, IEnumerable<IPlayer>> oldSource;
        private Func<DateTime> oldNow;
        private Func<int, ulong> oldTotalFor;
        private Func<int> oldCeiling;

        [ClassInitialize]
        public static void Init(TestContext _) => FightingMuleTestKit.EnsureReady();

        [TestInitialize]
        public void Setup()
        {
            oldCap = MuleLevelStore.AccountCharacterMaxLevel;
            oldSource = MuleLevelStore.CharacterSource;
            oldNow = MuleLevelStore.Now;
            oldTotalFor = MuleLevelStore.TotalFor;
            oldCeiling = MuleLevelStore.Ceiling;

            clock = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
            characters = new List<MuleLevelCapTests.FakeCharacter>
            {
                new MuleLevelCapTests.FakeCharacter(20),
                new MuleLevelCapTests.FakeCharacter(35),
                new MuleLevelCapTests.FakeCharacter(28),
            };
            sourceCalls = 0;
            sourceThrows = false;

            MuleLevelStore.Now = () => clock;
            MuleLevelStore.TotalFor = lvl => lvl < 1 ? 0UL : (ulong)(lvl - 1) * 100UL;
            MuleLevelStore.Ceiling = () => 300;
            MuleLevelStore.CharacterSource = id =>
            {
                sourceCalls++;

                if (sourceThrows)
                    throw new InvalidOperationException("the shard database is down");

                return characters.ToList();
            };

            // the REAL default source (the test assembly otherwise replaces it with "uncapped")
            MuleLevelStore.AccountCharacterMaxLevel = MuleLevelStore.DefaultAccountCharacterMaxLevel;
            MuleLevelStore.ResetForTests();
            MuleLevelStore.CapLookups = 0;
        }

        [TestCleanup]
        public void Cleanup()
        {
            MuleLevelStore.AccountCharacterMaxLevel = oldCap;
            MuleLevelStore.CharacterSource = oldSource;
            MuleLevelStore.Now = oldNow;
            MuleLevelStore.TotalFor = oldTotalFor;
            MuleLevelStore.Ceiling = oldCeiling;
            MuleLevelStore.ResetForTests();
            Player.ResetMuleXpSeams();
        }

        private int FlagReads => characters.Sum(c => c.FlagReads);

        [TestMethod]
        public void Repeated_reads_inside_the_ttl_look_the_characters_up_once()
        {
            for (var i = 0; i < 25; i++)
                Assert.AreEqual(35, MuleLevelStore.CapFor(Account));

            Assert.AreEqual(1, sourceCalls, "one snapshot for 25 reads");
            Assert.AreEqual(1, MuleLevelStore.CapLookups);
            Assert.AreEqual(2 * characters.Count, FlagReads, "each character's deleted and pending-deletion flags were read once, not 25 times");

            clock = clock.AddSeconds(59);
            Assert.AreEqual(35, MuleLevelStore.CapFor(Account));
            Assert.AreEqual(1, sourceCalls, "59 seconds is still inside the 60 second ttl");
        }

        [TestMethod]
        public void The_cache_expires_after_the_ttl_and_sees_a_new_level()
        {
            Assert.AreEqual(35, MuleLevelStore.CapFor(Account));

            characters.Add(new MuleLevelCapTests.FakeCharacter(50));
            Assert.AreEqual(35, MuleLevelStore.CapFor(Account), "not yet: still cached");

            clock = clock.AddSeconds(61);
            Assert.AreEqual(50, MuleLevelStore.CapFor(Account));
            Assert.AreEqual(2, sourceCalls);
        }

        [TestMethod]
        public void The_cache_is_per_account()
        {
            MuleLevelStore.CapFor(Account);
            MuleLevelStore.CapFor(Account + 1);
            MuleLevelStore.CapFor(Account);
            MuleLevelStore.CapFor(Account + 1);

            Assert.AreEqual(2, sourceCalls);
        }

        [TestMethod]
        public void Invalidation_forces_a_fresh_lookup_for_that_account_only()
        {
            MuleLevelStore.CapFor(Account);
            MuleLevelStore.CapFor(Account + 1);
            Assert.AreEqual(2, sourceCalls);

            characters.Add(new MuleLevelCapTests.FakeCharacter(60));
            MuleLevelStore.InvalidateCap(Account);

            Assert.AreEqual(60, MuleLevelStore.CapFor(Account));
            Assert.AreEqual(3, sourceCalls);
            Assert.AreEqual(35, MuleLevelStore.CapFor(Account + 1), "the other account is still cached, so it still reads the old level");
            Assert.AreEqual(3, sourceCalls);

            MuleLevelStore.InvalidateAllCaps();
            MuleLevelStore.CapFor(Account);
            MuleLevelStore.CapFor(Account + 1);
            Assert.AreEqual(5, sourceCalls);
        }

        [TestMethod]
        public void A_character_level_up_invalidates_the_cache_through_the_refresh_path()
        {
            var refreshed = new List<uint>();
            Player.MuleRefreshVaultCaps = id => refreshed.Add(id);

            Assert.AreEqual(35, MuleLevelStore.CapFor(Account));

            characters.Add(new MuleLevelCapTests.FakeCharacter(44));

            var player = FightingMuleTestKit.BarePlayer(Account, "Ann");
            player.SetProperty(ACE.Entity.Enum.Properties.PropertyInt.Level, 44);
            player.RefreshMuleCapAfterLevelUp();

            CollectionAssert.AreEqual(new[] { Account }, refreshed);
            Assert.AreEqual(44, MuleLevelStore.CapFor(Account), "the next read sees the new level at once, not after the ttl");
        }

        [TestMethod]
        public void A_character_delete_or_restore_invalidates_and_refreshes_the_vault_capacity_on_the_world_thread()
        {
            var refreshed = new List<uint>();
            Player.MuleRefreshVaultCaps = id => refreshed.Add(id);
            Action queued = null;
            Player.MuleRunOnWorld = work => queued = work;

            MuleLevelStore.CapFor(Account);
            characters.RemoveAll(c => c.Level == 35);

            Player.MuleCapRosterChanged(Account);

            Assert.AreEqual(0, refreshed.Count, "the refresh is queued for the world thread, not run on the caller");
            Assert.IsNotNull(queued);
            queued();
            CollectionAssert.AreEqual(new[] { Account }, refreshed);
            Assert.AreEqual(28, MuleLevelStore.CapFor(Account), "the cap dropped with the deleted character");

            // an unknown account can only invalidate everything and refreshes nothing
            queued = null;
            refreshed.Clear();
            Player.MuleCapRosterChanged(0);
            Assert.IsNull(queued);
            Assert.AreEqual(0, refreshed.Count);
        }

        [TestMethod]
        public void The_roster_hooks_are_wired_at_delete_restore_login_and_logout()
        {
            Assert.IsTrue(PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Managers/PlayerManager.cs"), "public static void HandlePlayerDelete(").Contains("Player.MuleCapRosterChanged("));
            Assert.IsTrue(PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Managers/PlayerManager.cs"), "public static bool SwitchPlayerFromOfflineToOnline(").Contains("MuleLevelStore.InvalidateCap("));
            Assert.IsTrue(PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Managers/PlayerManager.cs"), "public static bool SwitchPlayerFromOnlineToOffline(").Contains("MuleLevelStore.InvalidateCap("));
            Assert.IsTrue(PooledLootSourceText.Read("Source/ACE.Server/Network/Handlers/CharacterHandler.cs").Contains("Player.MuleCapRosterChanged(session.AccountId)"));
        }

        [TestMethod]
        public void A_failing_lookup_with_nothing_cached_gives_the_floor_does_not_throw_and_is_not_retried_at_once()
        {
            sourceThrows = true;

            Assert.AreEqual(MuleLevelStore.MinLevel, MuleLevelStore.CapFor(Account), "no last known value: the floor, never uncapped");
            Assert.AreEqual(MuleLevelStore.MinLevel, MuleLevelStore.CapFor(Account));
            Assert.AreEqual(1, sourceCalls, "inside the retry window the failing source is not asked again");

            // a mule read and an award do not propagate the failure either
            var oldLoad = MuleLevelStore.LoadSource;
            try
            {
                MuleLevelStore.LoadSource = id => (true, new List<ACE.Database.Models.Shard.AccountMuleLevel>());
                MuleLevelStore.ResetForTests();
                sourceThrows = true;
                Assert.AreEqual(10, MuleLevelStore.Get(Account, 1003150).Level);
            }
            finally
            {
                MuleLevelStore.LoadSource = oldLoad;
                MuleLevelStore.ResetForTests();
            }

            sourceThrows = false;
            clock = clock.AddSeconds(6);
            Assert.AreEqual(35, MuleLevelStore.CapFor(Account), "after the short retry window it asks again and recovers");
        }

        [TestMethod]
        public void The_failure_backoff_runs_from_when_the_lookup_failed_not_from_when_it_started()
        {
            // the lookup "takes" 30 seconds (the shard database retrying) and then throws
            MuleLevelStore.CharacterSource = id =>
            {
                sourceCalls++;
                clock = clock.AddSeconds(30);
                throw new InvalidOperationException("the shard database is down");
            };

            Assert.AreEqual(MuleLevelStore.MinLevel, MuleLevelStore.CapFor(Account));
            Assert.AreEqual(1, sourceCalls);

            clock = clock.AddSeconds(2);
            Assert.AreEqual(MuleLevelStore.MinLevel, MuleLevelStore.CapFor(Account));
            Assert.AreEqual(1, sourceCalls, "2 seconds after the failure is inside its 5 second backoff: no second blocking lookup");

            clock = clock.AddSeconds(4);
            MuleLevelStore.CapFor(Account);
            Assert.AreEqual(2, sourceCalls, "past the backoff it tries again");
        }

        [TestMethod]
        public void A_lookup_in_flight_when_the_account_is_invalidated_does_not_store_its_stale_answer()
        {
            var first = true;
            MuleLevelStore.CharacterSource = id =>
            {
                sourceCalls++;
                var snapshot = characters.ToList();

                if (first)
                {
                    first = false;
                    // a level-up lands while this lookup is running: its refresh invalidates the account
                    MuleLevelStore.InvalidateCap(Account);
                }

                return snapshot;
            };

            Assert.AreEqual(35, MuleLevelStore.CapFor(Account), "the caller still gets the answer it computed");

            characters.Add(new MuleLevelCapTests.FakeCharacter(60));
            Assert.AreEqual(60, MuleLevelStore.CapFor(Account), "the stale answer was not cached: the next read looks again");
            Assert.AreEqual(2, sourceCalls);

            Assert.AreEqual(60, MuleLevelStore.CapFor(Account));
            Assert.AreEqual(2, sourceCalls, "and that fresh answer is cached");
        }

        [TestMethod]
        public void A_lookup_in_flight_when_every_account_is_invalidated_does_not_store_its_stale_answer()
        {
            var first = true;
            MuleLevelStore.CharacterSource = id =>
            {
                sourceCalls++;
                var snapshot = characters.ToList();

                if (first)
                {
                    first = false;
                    MuleLevelStore.InvalidateAllCaps();
                }

                return snapshot;
            };

            MuleLevelStore.CapFor(Account);
            MuleLevelStore.CapFor(Account);

            Assert.AreEqual(2, sourceCalls);
        }

        [TestMethod]
        public void A_failing_lookup_serves_the_last_known_level()
        {
            Assert.AreEqual(35, MuleLevelStore.CapFor(Account));

            MuleLevelStore.InvalidateCap(Account);
            sourceThrows = true;

            Assert.AreEqual(35, MuleLevelStore.CapFor(Account), "the database is down: the last known best level, not the floor");

            clock = clock.AddSeconds(6);
            Assert.AreEqual(35, MuleLevelStore.CapFor(Account), "still down after the retry window: still the last known level");
            Assert.AreEqual(3, sourceCalls);
        }

        [TestMethod]
        public void The_status_line_blames_the_floor_not_the_character_when_the_floor_holds_the_mule()
        {
            var floor = MuleStatusText.Lines("Lugian", 10, 0, false, 45, 9, 10, 0, 0, true, 0, atCharacterCap: false, atFloorCap: true);

            StringAssert.Contains(floor[0], "level 10");
            StringAssert.Contains(floor[0], "passes level 10");
            Assert.IsFalse(floor[0].Contains("highest-level character allows"));
            Assert.IsTrue(floor[0].All(c => c < 128));
        }
    }
}
