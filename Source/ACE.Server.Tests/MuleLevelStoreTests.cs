using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database.Models.Shard;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: MuleLevelStore, the per-(account, form) progress cache. The database is replaced through the
    /// LoadSource / SaveSource seams and the clock through Now; nothing here touches MySQL.
    /// Seeds mule_level_flush_seconds and restores it in TestCleanup, so the class passes run alone.
    /// </summary>
    [TestClass]
    public class MuleLevelStoreTests
    {
        private const uint Account = 9101;
        private const uint Drudge = 1003150;
        private const uint Lugian = 1003151;
        private const uint Guid = 0x50000A01;

        private readonly object gate = new object();
        private List<AccountMuleLevel> stored;
        private List<AccountMuleLevel> saves;
        private int loads;
        private volatile bool loadOk;
        private volatile bool saveOk;
        private DateTime clock;

        private Func<uint, (bool, List<AccountMuleLevel>)> oldLoad;
        private Func<AccountMuleLevel, bool> oldSave;
        private Func<DateTime> oldNow;
        private Func<int, ulong> oldTotalFor;
        private Func<int> oldCeiling;
        private Action<Action> oldSchedule;

        // A hand-checkable curve (level L needs (L-1)*100 XP) so the class needs no dat files.
        private static ulong LinearTotal(int level) => level < 1 ? 0UL : (ulong)(level - 1) * 100UL;

        [TestInitialize]
        public void Setup()
        {
            Assert.IsTrue(PropertyManager.ModifyLong("mule_level_flush_seconds", 60));

            stored = new List<AccountMuleLevel>();
            saves = new List<AccountMuleLevel>();
            loads = 0;
            loadOk = true;
            saveOk = true;
            clock = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

            oldLoad = MuleLevelStore.LoadSource;
            oldSave = MuleLevelStore.SaveSource;
            oldNow = MuleLevelStore.Now;
            oldTotalFor = MuleLevelStore.TotalFor;
            oldCeiling = MuleLevelStore.Ceiling;
            oldSchedule = MuleLevelStore.Schedule;

            // Level-up saves run inline so a test sees them without waiting on the pool; the one test about the
            // async hop installs the real scheduler itself.
            MuleLevelStore.Schedule = work => work();

            MuleLevelStore.TotalFor = LinearTotal;
            MuleLevelStore.Ceiling = () => 300;

            MuleLevelStore.LoadSource = id =>
            {
                lock (gate)
                {
                    loads++;
                    return loadOk ? (true, stored.Where(r => r.AccountId == id).Select(Copy).ToList()) : (false, null);
                }
            };

            MuleLevelStore.SaveSource = row =>
            {
                lock (gate)
                {
                    if (!saveOk)
                        return false;

                    saves.Add(Copy(row));
                    return true;
                }
            };

            MuleLevelStore.Now = () => clock;
            MuleLevelStore.ResetForTests();
        }

        [TestCleanup]
        public void Cleanup()
        {
            MuleLevelStore.LoadSource = oldLoad;
            MuleLevelStore.SaveSource = oldSave;
            MuleLevelStore.Now = oldNow;
            MuleLevelStore.TotalFor = oldTotalFor;
            MuleLevelStore.Ceiling = oldCeiling;
            MuleLevelStore.Schedule = oldSchedule;
            MuleLevelStore.ResetForTests();

            PropertyManager.ModifyLong("mule_level_flush_seconds", DefaultPropertyManager.DefaultLongProperties["mule_level_flush_seconds"].Item);
        }

        private static AccountMuleLevel Copy(AccountMuleLevel r) => new AccountMuleLevel
        {
            AccountId = r.AccountId,
            FormWcid = r.FormWcid,
            Level = r.Level,
            TotalXp = r.TotalXp,
            MonsterKills = r.MonsterKills,
            DuelKills = r.DuelKills,
            LastCharacterGuid = r.LastCharacterGuid,
            LastCharacterName = r.LastCharacterName,
            UpdatedUnixTime = r.UpdatedUnixTime,
        };

        private void Seed(uint form, int level, ulong total = 0)
        {
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = form, Level = level, TotalXp = total, LastCharacterName = "Seed" });
        }

        private int SaveCount() { lock (gate) { return saves.Count; } }

        // The owner's level floor (2026-12-17): every form reads at least MuleLevelStore.MinLevel (10), at the curve's XP for it.
        private static readonly ulong FloorXp = LinearTotal(MuleLevelStore.MinLevel);

        [TestMethod]
        public void The_floor_is_level_ten()
        {
            Assert.AreEqual(10, MuleLevelStore.MinLevel);
            Assert.AreEqual(900UL, FloorXp, "the hand-checkable curve puts level 10 at 900 XP");
        }

        [TestMethod]
        public void Absent_row_reads_as_a_new_form_at_the_floor()
        {
            var snap = MuleLevelStore.Get(Account, Drudge);

            Assert.AreEqual(new MuleLevelSnapshot(10, FloorXp, 0, 0), snap);
            Assert.AreEqual(10, MuleLevelStore.AccountMaxLevel(Account), "an account with no rows still has the floor level: every account can summon the default form");
            Assert.IsTrue(MuleLevelStore.TryGet(Account, Drudge, out var tryGet));
            Assert.AreEqual(snap, tryGet);
        }

        [TestMethod]
        public void A_stored_row_below_the_floor_reads_as_the_floor_with_the_floor_xp()
        {
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = Drudge, Level = 3, TotalXp = 150, MonsterKills = 5, DuelKills = 2 });

            Assert.AreEqual(new MuleLevelSnapshot(10, FloorXp, 5, 2), MuleLevelStore.Get(Account, Drudge));
            Assert.IsTrue(MuleLevelStore.TryGetForms(Account, out var forms));
            Assert.AreEqual(new MuleLevelSnapshot(10, FloorXp, 5, 2), forms.Single().Value);
            Assert.AreEqual(10, MuleLevelStore.AccountMaxLevel(Account));
        }

        [TestMethod]
        public void A_stored_row_below_the_floor_with_more_xp_than_the_floor_keeps_its_xp_and_levels_by_the_curve()
        {
            // 1150 XP: past level 10 (900) and level 12 (1100), short of level 13 (1200).
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = Drudge, Level = 3, TotalXp = FloorXp + 250 });

            Assert.AreEqual(new MuleLevelSnapshot(12, FloorXp + 250, 0, 0), MuleLevelStore.Get(Account, Drudge));
        }

        [TestMethod]
        public void A_stored_row_above_the_floor_is_unchanged()
        {
            // The XP is deliberately NOT the curve's XP for level 25: a row at or above the floor is never touched.
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = Drudge, Level = 25, TotalXp = 777, MonsterKills = 5, DuelKills = 2 });

            Assert.AreEqual(new MuleLevelSnapshot(25, 777, 5, 2), MuleLevelStore.Get(Account, Drudge));
            Assert.AreEqual(25, MuleLevelStore.AccountMaxLevel(Account));
        }

        [TestMethod]
        public void A_stored_row_exactly_at_the_floor_is_unchanged()
        {
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = Drudge, Level = 10, TotalXp = 905 });

            Assert.AreEqual(new MuleLevelSnapshot(10, 905, 0, 0), MuleLevelStore.Get(Account, Drudge));
        }

        [TestMethod]
        public void First_award_to_a_new_form_levels_up_from_the_floor()
        {
            var change = MuleLevelStore.AddXp(Account, Drudge, 100, Guid, "Muleowner");

            Assert.AreEqual(10, change.OldLevel);
            Assert.AreEqual(11, change.NewLevel, "100 XP on top of the level-10 XP crosses the level-11 threshold");
            Assert.AreEqual(new MuleLevelSnapshot(11, FloorXp + 100, 0, 0), MuleLevelStore.Get(Account, Drudge));
        }

        [TestMethod]
        public void An_award_to_a_row_below_the_floor_builds_on_the_floor_and_is_no_level_up()
        {
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = Drudge, Level = 3, TotalXp = 150 });

            var change = MuleLevelStore.AddXp(Account, Drudge, 5, Guid, "Muleowner");

            Assert.AreEqual(10, change.OldLevel, "being lifted to the floor is not a level-up");
            Assert.AreEqual(10, change.NewLevel);
            Assert.AreEqual(0, SaveCount(), "no level-up, so no immediate save");
            Assert.AreEqual(1, MuleLevelStore.DirtyRowCount);
            Assert.AreEqual(FloorXp + 5, MuleLevelStore.Get(Account, Drudge).TotalXp);

            MuleLevelStore.Flush(Account);

            lock (gate)
            {
                Assert.AreEqual(10, saves.Single().Level, "the next save writes the floored level");
                Assert.AreEqual(FloorXp + 5, saves.Single().TotalXp);
            }
        }

        [TestMethod]
        public void A_kill_on_a_row_below_the_floor_saves_the_floored_level()
        {
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = Drudge, Level = 3, TotalXp = 150 });

            MuleLevelStore.AddKill(Account, Drudge, duel: false, Guid, "A");
            MuleLevelStore.Flush(Account);

            lock (gate)
            {
                Assert.AreEqual(10, saves.Single().Level);
                Assert.AreEqual(FloorXp, saves.Single().TotalXp);
                Assert.AreEqual(1u, saves.Single().MonsterKills);
            }
        }

        [TestMethod]
        public void Get_returns_the_stored_row()
        {
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = Drudge, Level = 25, TotalXp = 777, MonsterKills = 5, DuelKills = 2 });

            Assert.AreEqual(new MuleLevelSnapshot(25, 777, 5, 2), MuleLevelStore.Get(Account, Drudge));
        }

        [TestMethod]
        public void AddXp_level_up_flushes_immediately()
        {
            // one level above the floor: level 11 needs 1000 XP, a new form starts at 900
            var award = (long)(LinearTotal(11) - FloorXp);
            Assert.IsTrue(award > 0);

            var change = MuleLevelStore.AddXp(Account, Drudge, award, Guid, "Muleowner");

            Assert.AreEqual(10, change.OldLevel);
            Assert.AreEqual(11, change.NewLevel);
            Assert.AreEqual(1, SaveCount());

            lock (gate)
            {
                Assert.AreEqual(11, saves[0].Level);
                Assert.AreEqual(Account, saves[0].AccountId);
                Assert.AreEqual(Drudge, saves[0].FormWcid);
                Assert.AreEqual(FloorXp + (ulong)award, saves[0].TotalXp);
                Assert.AreEqual(Guid, saves[0].LastCharacterGuid);
                Assert.AreEqual("Muleowner", saves[0].LastCharacterName);
            }

            Assert.AreEqual(0, MuleLevelStore.DirtyRowCount);
        }

        [TestMethod]
        public void AddXp_without_level_up_is_dirty_until_tick()
        {
            var change = MuleLevelStore.AddXp(Account, Drudge, 1, Guid, "Muleowner");

            Assert.AreEqual(10, change.OldLevel);
            Assert.AreEqual(10, change.NewLevel);
            Assert.AreEqual(0, SaveCount());
            Assert.AreEqual(1, MuleLevelStore.DirtyRowCount);

            // Visible to readers before it is saved: the floor's XP plus the award.
            Assert.AreEqual(FloorXp + 1, MuleLevelStore.Get(Account, Drudge).TotalXp);

            MuleLevelStore.Tick(clock.AddSeconds(30));
            Assert.AreEqual(0, SaveCount(), "not due yet at 30s of a 60s interval");

            MuleLevelStore.Tick(clock.AddSeconds(61));
            Assert.AreEqual(1, SaveCount());
            Assert.AreEqual(0, MuleLevelStore.DirtyRowCount);

            MuleLevelStore.Tick(clock.AddSeconds(200));
            Assert.AreEqual(1, SaveCount(), "a clean row is not saved again");
        }

        [TestMethod]
        public void Tick_reads_the_flush_interval_from_the_setting()
        {
            Assert.IsTrue(PropertyManager.ModifyLong("mule_level_flush_seconds", 5));

            MuleLevelStore.AddXp(Account, Drudge, 1, Guid, "Muleowner");

            MuleLevelStore.Tick(clock.AddSeconds(6));

            Assert.AreEqual(1, SaveCount());
        }

        [TestMethod]
        public void Dismiss_flushes_dirty_row()
        {
            MuleLevelStore.AddXp(Account, Drudge, 1, Guid, "Muleowner");
            MuleLevelStore.AddKill(Account, Lugian, duel: false, Guid, "Muleowner");
            Assert.AreEqual(0, SaveCount());

            MuleLevelStore.Flush(Account);

            Assert.AreEqual(2, SaveCount());
            Assert.AreEqual(0, MuleLevelStore.DirtyRowCount);

            MuleLevelStore.Flush(Account);
            Assert.AreEqual(2, SaveCount(), "nothing dirty, nothing saved");
        }

        [TestMethod]
        public void AddKill_counts_monster_and_duel_separately()
        {
            MuleLevelStore.AddKill(Account, Drudge, duel: false, Guid, "A");
            MuleLevelStore.AddKill(Account, Drudge, duel: false, Guid, "A");
            MuleLevelStore.AddKill(Account, Drudge, duel: true, Guid, "A");

            var snap = MuleLevelStore.Get(Account, Drudge);

            Assert.AreEqual(2u, snap.MonsterKills);
            Assert.AreEqual(1u, snap.DuelKills);
            Assert.AreEqual(10, snap.Level, "a kill alone leaves the form at the floor");
        }

        [TestMethod]
        public void Failed_load_is_not_cached()
        {
            loadOk = false;

            Assert.AreEqual(10, MuleLevelStore.Get(Account, Drudge).Level, "an unreadable account reads as the floor, the guaranteed minimum");
            Assert.AreEqual(1, loads);

            loadOk = true;
            Seed(Drudge, 40);

            // Inside the cooldown nothing touches the database, and a failure is still never read as the real row.
            Assert.AreEqual(10, MuleLevelStore.Get(Account, Drudge).Level);
            Assert.AreEqual(1, loads, "inside the cooldown the database is not touched");

            clock = clock.Add(MuleLevelStore.LoadRetryCooldown).AddSeconds(1);

            Assert.AreEqual(40, MuleLevelStore.Get(Account, Drudge).Level, "the first Get after the cooldown retries and sees the real row");
            Assert.AreEqual(2, loads);

            Assert.AreEqual(40, MuleLevelStore.Get(Account, Drudge).Level);
            Assert.AreEqual(2, loads, "a successful load is cached");
        }

        [TestMethod]
        public void Failed_load_never_triggers_a_save()
        {
            loadOk = false;
            Seed(Drudge, 40, 1000);

            var change = MuleLevelStore.AddXp(Account, Drudge, 10_000_000, Guid, "Muleowner");
            MuleLevelStore.AddKill(Account, Drudge, duel: true, Guid, "Muleowner");
            MuleLevelStore.Flush(Account);
            MuleLevelStore.Tick(clock.AddSeconds(500));

            Assert.AreEqual(change.OldLevel, change.NewLevel);
            Assert.AreEqual(0, SaveCount(), "a dropped award must not overwrite real progress");
            Assert.AreEqual(0, MuleLevelStore.DirtyRowCount);

            // Once the database is back the real row is intact and untouched by the dropped award.
            loadOk = true;
            clock = clock.Add(MuleLevelStore.LoadRetryCooldown).AddSeconds(1);
            Assert.AreEqual(40, MuleLevelStore.Get(Account, Drudge).Level);
            Assert.AreEqual(1000UL, MuleLevelStore.Get(Account, Drudge).TotalXp);
        }

        [TestMethod]
        public void AccountMaxLevel_is_max_across_forms()
        {
            Seed(Drudge, 100);
            Seed(Lugian, 1);

            Assert.AreEqual(100, MuleLevelStore.AccountMaxLevel(Account));
        }

        [TestMethod]
        public void AccountMaxLevel_is_one_when_the_read_failed()
        {
            // Unknown, not a level: the capacity term is then 0, which is what the vault's cached term does too (it keeps what it had),
            // so the upgrade quote, the market cap and the vault cap agree during an outage.
            Seed(Drudge, 100);
            loadOk = false;

            Assert.AreEqual(1, MuleLevelStore.AccountMaxLevel(Account));
            Assert.IsFalse(MuleLevelStore.TryAccountMaxLevel(Account, out var max));
            Assert.AreEqual(1, max);
        }

        [TestMethod]
        public void AccountMaxLevel_never_drops_below_the_floor_even_when_every_form_is_lower()
        {
            Seed(Drudge, 3);
            Seed(Lugian, 1);

            Assert.AreEqual(10, MuleLevelStore.AccountMaxLevel(Account));
        }

        [TestMethod]
        public void AccountMaxLevel_follows_a_level_up()
        {
            Seed(Drudge, 12, LinearTotal(12));

            // Lugian starts at the floor (900 XP); 600 more is 1500 XP, which is level 16 on the linear curve.
            MuleLevelStore.AddXp(Account, Lugian, 600, Guid, "A");

            Assert.AreEqual(16, MuleLevelStore.AccountMaxLevel(Account));
        }

        [TestMethod]
        public void A_failed_save_keeps_the_row_dirty_and_a_later_tick_retries()
        {
            MuleLevelStore.AddXp(Account, Drudge, 1, Guid, "Muleowner");
            saveOk = false;

            MuleLevelStore.Tick(clock.AddSeconds(61));
            Assert.AreEqual(1, MuleLevelStore.DirtyRowCount, "still dirty after the failure");

            saveOk = true;

            // The failure restarts the interval at the failed tick: not retried every tick while the database is down.
            MuleLevelStore.Tick(clock.AddSeconds(61 + 30));
            Assert.AreEqual(0, SaveCount());

            MuleLevelStore.Tick(clock.AddSeconds(61 + 61));
            Assert.AreEqual(1, SaveCount());
            Assert.AreEqual(0, MuleLevelStore.DirtyRowCount);
        }

        [TestMethod]
        public void A_failed_level_up_save_stays_dirty_and_flush_retries_it()
        {
            saveOk = false;
            var award = (long)(LinearTotal(11) - FloorXp);

            var change = MuleLevelStore.AddXp(Account, Drudge, award, Guid, "Muleowner");

            Assert.AreEqual(11, change.NewLevel, "the in-memory level still advances");
            Assert.AreEqual(1, MuleLevelStore.DirtyRowCount);

            saveOk = true;
            MuleLevelStore.Flush(Account);

            Assert.AreEqual(1, SaveCount());
            Assert.AreEqual(0, MuleLevelStore.DirtyRowCount);
        }

        [TestMethod]
        public void SaveSource_is_never_called_under_the_account_lock()
        {
            var reachedFromOtherThread = false;

            MuleLevelStore.SaveSource = row =>
            {
                // If the per-account lock were held here, this Get from another thread would block.
                var t = Task.Run(() => MuleLevelStore.Get(Account, Drudge));
                reachedFromOtherThread = t.Wait(TimeSpan.FromSeconds(5));
                return true;
            };

            MuleLevelStore.AddXp(Account, Drudge, 1, Guid, "A");
            MuleLevelStore.Flush(Account);

            Assert.IsTrue(reachedFromOtherThread, "Get blocked while a save was in flight");
        }

        [TestMethod]
        public void A_failed_load_costs_one_read_not_one_per_call()
        {
            loadOk = false;

            for (var i = 0; i < 50; i++)
                MuleLevelStore.AddKill(Account, Drudge, duel: false, Guid, "A");

            MuleLevelStore.AddXp(Account, Drudge, 10, Guid, "A");
            MuleLevelStore.AccountMaxLevel(Account);

            Assert.AreEqual(1, loads, "50 kills, an award and a capacity read during an outage make one load attempt");
            Assert.AreEqual(0, MuleLevelStore.DirtyRowCount);
            Assert.AreEqual(0, SaveCount());
        }

        [TestMethod]
        public void A_second_failure_restarts_the_cooldown()
        {
            loadOk = false;

            MuleLevelStore.Get(Account, Drudge);
            clock = clock.Add(MuleLevelStore.LoadRetryCooldown).AddSeconds(1);
            MuleLevelStore.Get(Account, Drudge);
            Assert.AreEqual(2, loads);

            MuleLevelStore.Get(Account, Drudge);
            Assert.AreEqual(2, loads, "the failed retry started a fresh cooldown");
        }

        [TestMethod]
        public void FlushAll_saves_every_dirty_row_of_every_account()
        {
            stored.Add(new AccountMuleLevel { AccountId = Account + 1, FormWcid = Drudge, Level = 2, TotalXp = 100 });
            stored.Add(new AccountMuleLevel { AccountId = Account + 2, FormWcid = Drudge, Level = 2, TotalXp = 100 });

            MuleLevelStore.AddXp(Account, Drudge, 1, Guid, "A");
            MuleLevelStore.AddXp(Account, Lugian, 1, Guid, "A");
            MuleLevelStore.AddKill(Account + 1, Drudge, duel: false, Guid, "B");
            MuleLevelStore.AddKill(Account + 2, Drudge, duel: true, Guid, "C");
            Assert.AreEqual(4, MuleLevelStore.DirtyRowCount);

            MuleLevelStore.FlushAll();

            Assert.AreEqual(4, SaveCount());
            Assert.AreEqual(0, MuleLevelStore.DirtyRowCount);
        }

        [TestMethod]
        public void FlushAll_is_bounded_by_its_cap_and_leaves_the_rest_dirty()
        {
            for (uint a = 0; a < 20; a++)
            {
                stored.Add(new AccountMuleLevel { AccountId = 500 + a, FormWcid = Drudge, Level = 2, TotalXp = 100 });
                MuleLevelStore.AddKill(500 + a, Drudge, duel: false, Guid, "A");
            }

            Assert.AreEqual(20, MuleLevelStore.DirtyRowCount);

            MuleLevelStore.SaveSource = row =>
            {
                Thread.Sleep(200);
                return true;
            };

            var watch = System.Diagnostics.Stopwatch.StartNew();
            MuleLevelStore.FlushAll(TimeSpan.FromMilliseconds(300));
            watch.Stop();

            Assert.IsTrue(watch.ElapsedMilliseconds < 900, $"FlushAll took {watch.ElapsedMilliseconds} ms against a 300 ms cap");
            Assert.IsTrue(MuleLevelStore.DirtyRowCount > 0, "rows past the cap stay dirty");

            // Let the pool task finish its in-flight row so it cannot touch the next test's state.
            Thread.Sleep(500);
        }

        [TestMethod]
        public void FlushAll_stops_at_the_first_failed_save()
        {
            for (uint a = 0; a < 5; a++)
            {
                stored.Add(new AccountMuleLevel { AccountId = 600 + a, FormWcid = Drudge, Level = 2, TotalXp = 100 });
                MuleLevelStore.AddKill(600 + a, Drudge, duel: false, Guid, "A");
            }

            var attempts = 0;
            MuleLevelStore.SaveSource = row =>
            {
                Interlocked.Increment(ref attempts);
                return false;
            };

            MuleLevelStore.FlushAll(TimeSpan.FromSeconds(5));

            Assert.AreEqual(1, attempts, "a down database is tried once, not once per remaining row");
            Assert.AreEqual(5, MuleLevelStore.DirtyRowCount);
        }

        [TestMethod]
        public void A_level_up_save_does_not_run_on_the_calling_thread()
        {
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                MuleLevelStore.Schedule = oldSchedule;
                var callerThread = Environment.CurrentManagedThreadId;
                var saveThread = -1;

                MuleLevelStore.SaveSource = row =>
                {
                    saveThread = Environment.CurrentManagedThreadId;
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                    lock (gate) { saves.Add(Copy(row)); }
                    return true;
                };

                var change = MuleLevelStore.AddXp(Account, Drudge, (long)(LinearTotal(12) - FloorXp), Guid, "A");

                Assert.AreEqual(12, change.NewLevel, "the change is returned while the save is still blocked");
                Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)), "the save did start");
                Assert.AreNotEqual(callerThread, saveThread);
                Assert.AreEqual(0, SaveCount());

                release.Set();

                var end = DateTime.UtcNow.AddSeconds(5);
                while (SaveCount() == 0 && DateTime.UtcNow < end)
                    Thread.Sleep(10);

                Assert.AreEqual(1, SaveCount());
            }
        }

        [TestMethod]
        public void An_award_that_changes_nothing_at_the_ceiling_does_not_dirty_the_row()
        {
            Seed(Drudge, 300, LinearTotal(300));

            MuleLevelStore.AddXp(Account, Drudge, 5000, Guid, "A");

            Assert.AreEqual(0, MuleLevelStore.DirtyRowCount);
            Assert.AreEqual(0, SaveCount());
        }

        [TestMethod]
        public void Two_threads_first_touching_one_account_load_it_once()
        {
            MuleLevelStore.LoadSource = id =>
            {
                lock (gate) { loads++; }
                Thread.Sleep(30);
                return (true, new List<AccountMuleLevel>());
            };

            for (var run = 0; run < 20; run++)
            {
                MuleLevelStore.ResetForTests();
                lock (gate) { loads = 0; }

                using (var barrier = new Barrier(3))
                {
                    var tasks = new[]
                    {
                        Task.Run(() => { barrier.SignalAndWait(); MuleLevelStore.Get(Account, Drudge); }),
                        Task.Run(() => { barrier.SignalAndWait(); MuleLevelStore.AccountMaxLevel(Account); }),
                    };

                    barrier.SignalAndWait();
                    Task.WaitAll(tasks);
                }

                Assert.AreEqual(1, loads, $"run {run}");
            }
        }

        [TestMethod]
        public void Saves_of_one_account_reach_the_database_in_order()
        {
            // SaveSource is slow by a random 0-2 ms, which opens the window between taking a snapshot and
            // recording it. Without the per-account save lock a thread holding an older snapshot records after a
            // thread holding a newer one, and the recorded totals go backwards.
            MuleLevelStore.Ceiling = () => 100000;

            var order = new List<ulong>();
            var rng = new ThreadLocal<Random>(() => new Random(Environment.CurrentManagedThreadId));

            MuleLevelStore.SaveSource = row =>
            {
                Thread.Sleep(rng.Value.Next(0, 3));

                lock (gate) { order.Add(row.TotalXp); }

                return true;
            };

            for (var run = 0; run < 5; run++)
            {
                MuleLevelStore.ResetForTests();
                lock (gate) { order.Clear(); }

                using (var barrier = new Barrier(2))
                {
                    void Work()
                    {
                        barrier.SignalAndWait();

                        // 100 XP is one level on the linear curve, so every award schedules a save.
                        for (var i = 0; i < 100; i++)
                            MuleLevelStore.AddXp(Account, Drudge, 100, Guid, "T");
                    }

                    Task.WaitAll(Task.Run(Work), Task.Run(Work));
                }

                lock (gate)
                {
                    Assert.IsTrue(order.Count >= 2);

                    for (var i = 1; i < order.Count; i++)
                        Assert.IsTrue(order[i] >= order[i - 1], $"run {run}: save {i} wrote {order[i]} after {order[i - 1]}");
                }
            }
        }

        [TestMethod]
        public void Two_threads_adding_xp_lose_nothing()
        {
            // The brief asks for 20 runs; loop here so every run of the class is already 20.
            for (var run = 0; run < 20; run++)
            {
                MuleLevelStore.ResetForTests();
                lock (gate) { saves.Clear(); loads = 0; }

                const int perThread = 1000;
                const long award = 3;

                using (var barrier = new Barrier(2))
                {
                    void Work()
                    {
                        barrier.SignalAndWait();

                        for (var i = 0; i < perThread; i++)
                            MuleLevelStore.AddXp(Account, Drudge, award, Guid, "T");
                    }

                    var a = Task.Run(Work);
                    var b = Task.Run(Work);
                    Task.WaitAll(a, b);
                }

                // a new form starts at the floor's XP, so the total is that plus every award
                var expected = FloorXp + (ulong)(2 * perThread * award);
                var snap = MuleLevelStore.Get(Account, Drudge);

                Assert.AreEqual(expected, snap.TotalXp, $"run {run}");
                Assert.AreEqual(1, loads, $"run {run}: two first-touching threads load the account once");

                MuleLevelStore.Flush(Account);

                lock (gate)
                {
                    Assert.AreEqual(expected, saves.Last().TotalXp, $"run {run}: the last save is the final state");
                    Assert.AreEqual(expected, saves.Max(s => s.TotalXp), $"run {run}: no save went backwards past the final one");
                }
            }
        }
    }
}
