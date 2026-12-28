using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database.Models.Auth;
using ACE.Database.Models.Shard;
using ACE.Entity;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: the level cap (owner ruling 2026-12-18). A mule is held to the highest Level of any character on its account, the
    /// level floor (10) wins over a lower cap, XP stops at the cap and is discarded, and a row stored above the cap reads clamped but is
    /// never rewritten. The cap source (MuleLevelStore.AccountCharacterMaxLevel) is a seam, so no test needs real players; the database,
    /// the clock, the saver, the scheduler and the XP curve are seams too. A hand-checkable curve: level L needs (L-1) x 100 XP, so the
    /// floor (10) is 900 XP.
    ///
    /// Reads no PropertyManager key (every store seam is replaced), and restores EVERY seam it touches in TestCleanup, including the
    /// assembly-wide default cap source (MuleCharacterLevelTestDefault), so the class passes alone and cannot leak into another.
    /// </summary>
    [TestClass]
    public class MuleLevelCapTests
    {
        private const uint Account = 9701;
        private const uint Drudge = 1003150;
        private const uint Lugian = 1003151;
        private const uint Guid = 0x50000C01;

        private readonly object gate = new object();
        private List<AccountMuleLevel> stored;
        private List<AccountMuleLevel> saves;
        private int bestCharacter;
        private bool loadOk;

        private Func<uint, (bool, List<AccountMuleLevel>)> oldLoad;
        private Func<AccountMuleLevel, bool> oldSave;
        private Func<DateTime> oldNow;
        private Func<int, ulong> oldTotalFor;
        private Func<int> oldCeiling;
        private Action<Action> oldSchedule;
        private Func<uint, int> oldCap;

        private static ulong Linear(int level) => level < 1 ? 0UL : (ulong)(level - 1) * 100UL;

        [TestInitialize]
        public void Setup()
        {
            stored = new List<AccountMuleLevel>();
            saves = new List<AccountMuleLevel>();
            bestCharacter = 40;
            loadOk = true;

            oldLoad = MuleLevelStore.LoadSource;
            oldSave = MuleLevelStore.SaveSource;
            oldNow = MuleLevelStore.Now;
            oldTotalFor = MuleLevelStore.TotalFor;
            oldCeiling = MuleLevelStore.Ceiling;
            oldSchedule = MuleLevelStore.Schedule;
            oldCap = MuleLevelStore.AccountCharacterMaxLevel;

            MuleLevelStore.Schedule = work => work();
            MuleLevelStore.TotalFor = Linear;
            MuleLevelStore.Ceiling = () => 300;
            MuleLevelStore.Now = () => new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
            MuleLevelStore.AccountCharacterMaxLevel = id => bestCharacter;

            MuleLevelStore.LoadSource = id =>
            {
                lock (gate)
                    return loadOk ? (true, stored.Where(r => r.AccountId == id).Select(Copy).ToList()) : (false, null);
            };

            MuleLevelStore.SaveSource = row =>
            {
                lock (gate)
                {
                    saves.Add(Copy(row));
                    return true;
                }
            };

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
            MuleLevelStore.AccountCharacterMaxLevel = oldCap;
            MuleLevelStore.ResetForTests();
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
        };

        private void Store(uint form, int level, ulong totalXp)
        {
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = form, Level = level, TotalXp = totalXp, LastCharacterName = "Ann" });
            MuleLevelStore.ResetForTests();
        }

        private void SetBestCharacter(int level) => bestCharacter = level;

        // ------------------------------------------------------------------ the cap

        [TestMethod]
        public void The_cap_is_the_highest_character_level_bounded_by_the_floor_and_the_ceiling()
        {
            SetBestCharacter(40);
            Assert.AreEqual(40, MuleLevelStore.CapFor(Account));

            SetBestCharacter(10);
            Assert.AreEqual(10, MuleLevelStore.CapFor(Account));

            SetBestCharacter(500);
            Assert.AreEqual(300, MuleLevelStore.CapFor(Account), "the XP chart's hard ceiling (seam: 300) still bounds it");
        }

        [TestMethod]
        public void The_floor_beats_a_lower_cap()
        {
            foreach (var best in new[] { 0, 1, 5, 9 })
            {
                SetBestCharacter(best);
                Assert.AreEqual(MuleLevelStore.MinLevel, MuleLevelStore.CapFor(Account), "best character " + best);
            }

            SetBestCharacter(5);

            var snapshot = MuleLevelStore.Get(Account, Drudge);
            Assert.AreEqual(10, snapshot.Level, "a new form is level 10 even when the best character is level 5");
            Assert.AreEqual(900UL, snapshot.TotalXp);

            var change = MuleLevelStore.AddXp(Account, Drudge, 5000, Guid, "Ann");
            Assert.AreEqual(new MuleLevelChange(10, 10), change, "at the floor, which is also the cap, the award is discarded");
            Assert.AreEqual(10, MuleLevelStore.Get(Account, Drudge).Level);
            Assert.AreEqual(900UL, MuleLevelStore.Get(Account, Drudge).TotalXp);
        }

        [TestMethod]
        public void The_cap_source_is_asked_with_the_account_id()
        {
            uint asked = 0;
            MuleLevelStore.AccountCharacterMaxLevel = id => { asked = id; return 25; };

            Assert.AreEqual(25, MuleLevelStore.CapFor(Account));
            Assert.AreEqual(Account, asked);
        }

        [TestMethod]
        public void The_default_cap_source_skips_deleted_and_pending_deletion_characters()
        {
            var characters = new List<IPlayer>
            {
                new FakeCharacter(20),
                new FakeCharacter(45, deleted: true),
                new FakeCharacter(38, pendingDeletion: true),
                new FakeCharacter(33),
                new FakeCharacter(null),
            };

            Assert.AreEqual(33, MuleLevelStore.MaxCharacterLevel(characters));
            Assert.AreEqual(0, MuleLevelStore.MaxCharacterLevel(new List<IPlayer>()), "no characters: 0, which the floor then lifts to 10");
            Assert.AreEqual(1, MuleLevelStore.MaxCharacterLevel(new List<IPlayer> { new FakeCharacter(null) }), "an unset Level reads as 1, like every other caller");
        }

        [TestMethod]
        public void A_storage_mule_does_not_count_toward_the_cap()
        {
            var withMule = new List<IPlayer>
            {
                new FakeCharacter(180, isMule: true),
                new FakeCharacter(35),
                new FakeCharacter(20),
            };
            Assert.AreEqual(35, MuleLevelStore.MaxCharacterLevel(withMule), "the account's best non-mule character decides, not the level-180 storage mule");

            var onlyMules = new List<IPlayer> { new FakeCharacter(180, isMule: true), new FakeCharacter(90, isMule: true) };
            Assert.AreEqual(0, MuleLevelStore.MaxCharacterLevel(onlyMules), "no counting character at all");

            // through the cap: nothing counts, so the floor applies
            MuleLevelStore.AccountCharacterMaxLevel = id => MuleLevelStore.MaxCharacterLevel(onlyMules);
            Assert.AreEqual(MuleLevelStore.MinLevel, MuleLevelStore.CapFor(Account));

            MuleLevelStore.AccountCharacterMaxLevel = id => MuleLevelStore.MaxCharacterLevel(withMule);
            Assert.AreEqual(35, MuleLevelStore.CapFor(Account));
        }

        // ------------------------------------------------------------------ XP stops at the cap

        [TestMethod]
        public void An_award_that_would_pass_the_cap_stops_at_the_cap_and_the_rest_is_discarded()
        {
            SetBestCharacter(40);
            Store(Drudge, 38, Linear(38));

            var change = MuleLevelStore.AddXp(Account, Drudge, 1_000_000, Guid, "Ann");

            Assert.AreEqual(new MuleLevelChange(38, 40), change);
            var snapshot = MuleLevelStore.Get(Account, Drudge);
            Assert.AreEqual(40, snapshot.Level);
            Assert.AreEqual(Linear(40), snapshot.TotalXp, "the total stops exactly on the cap's level: surplus XP is discarded, not banked");
            Assert.AreEqual(1, saves.Count, "the level-up was saved");
            Assert.AreEqual(40, saves[0].Level);
            Assert.AreEqual(Linear(40), saves[0].TotalXp);
        }

        [TestMethod]
        public void An_award_at_the_cap_changes_nothing_and_does_not_dirty_the_row()
        {
            SetBestCharacter(40);
            Store(Drudge, 40, Linear(40) + 50);

            var change = MuleLevelStore.AddXp(Account, Drudge, 10_000, Guid, "Ann");

            Assert.AreEqual(new MuleLevelChange(40, 40), change);
            Assert.AreEqual(0, MuleLevelStore.DirtyRowCount, "a discarded award must not dirty the row");

            MuleLevelStore.Flush(Account);
            Assert.AreEqual(0, saves.Count, "nothing to save");
            Assert.AreEqual(Linear(40) + 50, MuleLevelStore.Get(Account, Drudge).TotalXp, "a row at the cap keeps the XP it had: nothing is lowered or added");
        }

        [TestMethod]
        public void XP_in_two_steps_stops_at_the_cap_the_same_as_in_one()
        {
            SetBestCharacter(12);
            Store(Drudge, 10, Linear(10));

            Assert.AreEqual(new MuleLevelChange(10, 12), MuleLevelStore.AddXp(Account, Drudge, 450, Guid, "Ann"));
            Assert.AreEqual(new MuleLevelChange(12, 12), MuleLevelStore.AddXp(Account, Drudge, 450, Guid, "Ann"));

            Assert.AreEqual(Linear(12), MuleLevelStore.Get(Account, Drudge).TotalXp);
        }

        // ------------------------------------------------------------------ a row stored above the cap

        [TestMethod]
        public void A_row_stored_above_the_cap_reads_clamped_through_every_reader_and_is_never_rewritten()
        {
            Store(Drudge, 50, Linear(50) + 30);
            Store(Lugian, 20, Linear(20));
            SetBestCharacter(30);

            var drudge = MuleLevelStore.Get(Account, Drudge);
            Assert.AreEqual(30, drudge.Level, "Get");
            Assert.AreEqual(Linear(30), drudge.TotalXp, "a clamped snapshot reports the curve's XP for the cap, so it sits on the level with no progress toward one it cannot reach");

            Assert.IsTrue(MuleLevelStore.TryGet(Account, Drudge, out var tryGet));
            Assert.AreEqual(new MuleLevelSnapshot(30, Linear(30), 0, 0), tryGet, "TryGet");

            Assert.IsTrue(MuleLevelStore.TryGetForms(Account, out var forms));
            CollectionAssert.AreEqual(new[] { 30, 20 }, forms.OrderBy(f => f.Key == Drudge ? 0 : 1).Select(f => f.Value.Level).ToArray(), "TryGetForms: the over-cap form is clamped, the other is untouched");

            Assert.IsTrue(MuleLevelStore.TryAccountMaxLevel(Account, out var max));
            Assert.AreEqual(30, max, "TryAccountMaxLevel (the capacity reader)");
            Assert.AreEqual(30, MuleLevelStore.AccountMaxLevel(Account), "AccountMaxLevel");

            var change = MuleLevelStore.AddXp(Account, Drudge, 100_000, Guid, "Ann");
            Assert.AreEqual(new MuleLevelChange(30, 30), change, "an award on a row above the cap is discarded and reports the clamped level on both sides");

            MuleLevelStore.Flush(Account);
            Assert.AreEqual(0, saves.Count, "the stored row is never rewritten: no save, so the database still holds level 50 and its XP");
            Assert.AreEqual(0, MuleLevelStore.DirtyRowCount);
        }

        [TestMethod]
        public void The_stored_level_shows_again_when_the_cap_rises()
        {
            Store(Drudge, 50, Linear(50) + 30);

            SetBestCharacter(30);
            Assert.AreEqual(30, MuleLevelStore.Get(Account, Drudge).Level);

            SetBestCharacter(45);
            Assert.AreEqual(45, MuleLevelStore.Get(Account, Drudge).Level);
            Assert.AreEqual(Linear(45), MuleLevelStore.Get(Account, Drudge).TotalXp);

            SetBestCharacter(60);
            var back = MuleLevelStore.Get(Account, Drudge);
            Assert.AreEqual(50, back.Level, "the stored level, not the cap");
            Assert.AreEqual(Linear(50) + 30, back.TotalXp, "and its stored XP");
        }

        [TestMethod]
        public void With_the_cap_above_a_stored_row_XP_levels_it_from_the_stored_values_not_from_a_clamped_read()
        {
            Store(Drudge, 50, Linear(50) + 30);
            SetBestCharacter(30);
            MuleLevelStore.AddXp(Account, Drudge, 1000, Guid, "Ann");

            SetBestCharacter(60);

            // 50 + 30 XP, plus 100 reaches level 51 (needs 5000): the row was never lowered by the clamped period
            var change = MuleLevelStore.AddXp(Account, Drudge, 100, Guid, "Ann");
            Assert.AreEqual(new MuleLevelChange(50, 51), change);

            var row = saves.Last();
            Assert.AreEqual(51, row.Level);
            Assert.AreEqual(Linear(50) + 130, row.TotalXp);
        }

        // ------------------------------------------------------------------ the capacity reader

        [TestMethod]
        public void The_capacity_reader_is_the_highest_clamped_level_and_never_below_the_floor()
        {
            Store(Drudge, 50, Linear(50));
            Store(Lugian, 20, Linear(20));

            SetBestCharacter(30);
            Assert.IsTrue(MuleLevelStore.TryAccountMaxLevel(Account, out var max));
            Assert.AreEqual(30, max);

            SetBestCharacter(15);
            Assert.IsTrue(MuleLevelStore.TryAccountMaxLevel(Account, out max));
            Assert.AreEqual(15, max, "both forms clamp to 15");

            SetBestCharacter(5);
            Assert.IsTrue(MuleLevelStore.TryAccountMaxLevel(Account, out max));
            Assert.AreEqual(10, max, "the floor wins");

            SetBestCharacter(60);
            Assert.IsTrue(MuleLevelStore.TryAccountMaxLevel(Account, out max));
            Assert.AreEqual(50, max, "above every stored level, the stored level");
        }

        [TestMethod]
        public void An_account_with_no_rows_is_the_floor_whatever_the_cap_and_an_unreadable_account_is_unknown()
        {
            SetBestCharacter(200);
            Assert.IsTrue(MuleLevelStore.TryAccountMaxLevel(Account, out var max));
            Assert.AreEqual(10, max);

            loadOk = false;
            MuleLevelStore.ResetForTests();
            Assert.IsFalse(MuleLevelStore.TryAccountMaxLevel(Account, out max));
            Assert.AreEqual(1, max, "unknown stays 1, unaffected by the cap");
        }

        // ------------------------------------------------------------------ consumers and lock order

        [TestMethod]
        public void The_status_line_says_when_the_mule_is_held_at_the_character_cap()
        {
            var held = MuleStatusText.Lines("Lugian", 40, 0, false, 195, 39, 40, 3, 1, true, 0, atCharacterCap: true);
            StringAssert.Contains(held[0], "level 40");
            StringAssert.Contains(held[0], "highest-level character");
            Assert.IsFalse(held[0].Contains("XP to level"), "no progress toward a level it cannot reach");

            var free = MuleStatusText.Lines("Lugian", 39, 100, false, 190, 38, 39, 3, 1, true, 0);
            StringAssert.Contains(free[0], "100 XP to level 40");

            Assert.IsTrue(held[0].All(c => c < 128), "ASCII only");

            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_FightingMule.cs"), "internal IReadOnlyList<string> BuildMuleStatusLines(");
            StringAssert.Contains(body, "out var snapshot, out var cap", "/mule status reads the cap once, with the snapshot, and measures XP-to-next against it");
            Assert.IsFalse(body.Contains("CapFor("), "and never reads it a second time");
        }

        [TestMethod]
        public void The_cap_is_computed_before_every_row_lock_is_taken()
        {
            // PlayerManager has its own lock; reading it inside entry.Sync would invert the lock order. Pinned on the source of every
            // method that both takes the row lock and uses the cap: CapFor( must come first in each.
            var source = PooledLootSourceText.Read("Source/ACE.Server/Entity/AccountVault/MuleLevelStore.cs");

            foreach (var signature in new[]
            {
                "public static MuleLevelSnapshot Get(",
                "public static bool TryAccountMaxLevel(",
                "public static bool TryGetForms(",
                "public static bool TryGet(uint accountId, uint formWcid, out MuleLevelSnapshot snapshot, out int cap)",
                "public static MuleLevelChange AddXp(",
            })
            {
                var body = PooledLootSourceText.MethodBody(source, signature);
                var cap = body.IndexOf("CapFor(", StringComparison.Ordinal);
                var rowLock = body.IndexOf("lock (entry.Sync)", StringComparison.Ordinal);

                Assert.IsTrue(cap >= 0, signature + " reads the cap");
                Assert.IsTrue(rowLock >= 0, signature + " takes the row lock");
                Assert.IsTrue(cap < rowLock, signature + " computes the cap BEFORE the row lock");
            }

            // and the cap function itself never takes a store lock
            var capBody = PooledLootSourceText.MethodBody(source, "public static int CapFor(");
            Assert.IsFalse(capBody.Contains("lock ("), "CapFor takes no lock");
        }

        // ------------------------------------------------------------------ a fake character

        internal sealed class FakeCharacter : IPlayer
        {
            private readonly bool isMule;
            private int flagReads;

            /// <summary>How many times IsDeleted or IsPendingDeletion was read (each is a shard-database query on a real offline character).</summary>
            public int FlagReads => System.Threading.Volatile.Read(ref flagReads);

            public FakeCharacter(int? level, bool deleted = false, bool pendingDeletion = false, bool isMule = false)
            {
                this.isMule = isMule;
                Level = level;
                isDeleted = deleted;
                isPendingDeletion = pendingDeletion;
            }

            public ObjectGuid Guid => new ObjectGuid(1);
            public Account Account => null;
            public string Name => "fake";
            public int? Level { get; }
            public int? Heritage => null;
            public int? Gender => null;
            private readonly bool isDeleted;
            private readonly bool isPendingDeletion;
            public bool IsDeleted { get { System.Threading.Interlocked.Increment(ref flagReads); return isDeleted; } }
            public bool IsPendingDeletion { get { System.Threading.Interlocked.Increment(ref flagReads); return isPendingDeletion; } }
            public uint? MonarchId { get; set; }
            public uint? PatronId { get; set; }
            public ulong AllegianceXPCached { get; set; }
            public ulong AllegianceXPGenerated { get; set; }
            public int? AllegianceRank { get; set; }
            public int? AllegianceOfficerRank { get; set; }
            public bool ExistedBeforeAllegianceXpChanges { get; set; }
            public uint? HouseId { get; set; }
            public uint? HouseInstance { get; set; }
            public int? HousePurchaseTimestamp { get; set; }
            public int? HouseRentTimestamp { get; set; }
            public Allegiance Allegiance { get; set; }
            public AllegianceNode AllegianceNode { get; set; }

            public bool? GetProperty(PropertyBool property) => property == PropertyBool.IsMule ? isMule : (bool?)null;
            public uint? GetProperty(PropertyDataId property) => null;
            public double? GetProperty(PropertyFloat property) => null;
            public uint? GetProperty(PropertyInstanceId property) => null;
            public int? GetProperty(PropertyInt property) => null;
            public long? GetProperty(PropertyInt64 property) => null;
            public string GetProperty(PropertyString property) => null;

            public void SetProperty(PropertyBool property, bool value) { }
            public void SetProperty(PropertyDataId property, uint value) { }
            public void SetProperty(PropertyFloat property, double value) { }
            public void SetProperty(PropertyInstanceId property, uint value) { }
            public void SetProperty(PropertyInt property, int value) { }
            public void SetProperty(PropertyInt64 property, long value) { }
            public void SetProperty(PropertyString property, string value) { }

            public void RemoveProperty(PropertyBool property) { }
            public void RemoveProperty(PropertyDataId property) { }
            public void RemoveProperty(PropertyFloat property) { }
            public void RemoveProperty(PropertyInstanceId property) { }
            public void RemoveProperty(PropertyInt property) { }
            public void RemoveProperty(PropertyInt64 property) { }
            public void RemoveProperty(PropertyString property) { }

            public uint GetCurrentLoyalty() => 0;
            public uint GetCurrentLeadership() => 0;

            public void SaveBiotaToDatabase(bool enqueueSave = true) { }
            public void UpdateProperty(PropertyInstanceId prop, uint? value, bool broadcast = false) { }
        }
    }
}
