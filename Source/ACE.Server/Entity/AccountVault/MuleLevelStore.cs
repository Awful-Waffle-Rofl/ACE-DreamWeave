using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using log4net;

using ACE.Common.Extensions;
using ACE.Database;
using ACE.Database.Models.Shard;
using ACE.Server.Managers;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// One form's progress as readers see it, with the level floor applied (<see cref="MuleLevelStore.MinLevel"/>). An absent row
    /// is the floor level at the curve's XP for it, with no kills.
    /// </summary>
    public readonly record struct MuleLevelSnapshot(int Level, ulong TotalXp, uint MonsterKills, uint DuelKills);

    /// <summary>The levels before and after an award.</summary>
    public readonly record struct MuleLevelChange(int OldLevel, int NewLevel);

    /// <summary>
    /// Fighting Mules: the in-memory cache of per-(account, form) progress over the account_mule_level table
    /// (Docs/MuleVendor/2026-12-17-fighting-mules-design.md). Progress lives here and in that table, never on a
    /// mule object or a character.
    ///
    /// THREADING. Called from any game thread. Each account has one entry with one lock for its rows, and a
    /// SECOND lock that serializes that account's saves. The row lock is never held across a save: a save
    /// snapshots the dirty rows under the row lock, releases it, then writes. The save lock exists so two
    /// saves of the same account cannot reach the database out of order (an older snapshot overwriting a newer
    /// one); it is only ever taken with no row lock held, and the snapshot is taken AFTER it is acquired.
    ///
    /// LOAD. Lazy, per account, on first touch, serialized by a per-entry load lock so exactly one read runs, and
    /// NOT under the row lock. A failed read is never cached as "no progress": it only starts a short cooldown
    /// (<see cref="LoadRetryCooldown"/>) during which calls return at once without touching the database, so a
    /// down database costs one blocking read per account per cooldown rather than one per call. An award that
    /// arrives while the row cannot be read is DROPPED, because holding it as a delta on top of level 1 would
    /// overwrite the real row on the next save.
    ///
    /// SAVE. The DAO bypasses SerializedShardDatabase like AccountVaultStore's. A level-up is saved at once but
    /// on a thread-pool thread (<see cref="Schedule"/>), so a slow or retrying database never stalls the calling
    /// landblock; plain XP and kills mark the row dirty and <see cref="Tick"/> saves it once it has been dirty
    /// for mule_level_flush_seconds. A failed save leaves the
    /// row dirty, restarts its interval so a down database is retried once per interval rather than once per
    /// tick, and is logged once.
    /// </summary>
    public static class MuleLevelStore
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        internal const string FlushSecondsKey = "mule_level_flush_seconds";

        /// <summary>
        /// The lowest level a mule can be (owner ruling 2026-12-17): a new form starts here, and a stored row below it reads as it. A named
        /// constant rather than a setting because every mule test and the hot capacity read would then need the key seeded, and a
        /// per-read settings lookup falls through to the database when the key is not cached. THE ONE PLACE the floor is applied is
        /// <see cref="Effective"/>; no consumer applies it itself.
        /// </summary>
        public const int MinLevel = 10;

        /// <summary>Test seam: the reader. Default is the shard database's account_mule_level read.</summary>
        internal static Func<uint, (bool, List<AccountMuleLevel>)> LoadSource = DefaultLoad;

        /// <summary>Test seam: the writer. Default is the shard database's single-statement upsert.</summary>
        internal static Func<AccountMuleLevel, bool> SaveSource = DefaultSave;

        /// <summary>How long a failed load blocks further load attempts for that account.</summary>
        internal static readonly TimeSpan LoadRetryCooldown = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Test seam: runs a level-up save. Defaults to the thread pool so the caller never waits on the database;
        /// tests replace it with inline execution.
        /// </summary>
        internal static Action<Action> Schedule = DefaultSchedule;

        private static void DefaultSchedule(Action work)
        {
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    log.Error($"[MULELEVEL] a scheduled save threw: {ex.GetFullMessage()}");
                }
            }, null);
        }

        /// <summary>Test seam: the clock used to stamp rows dirty and rows saved.</summary>
        internal static Func<DateTime> Now = () => DateTime.UtcNow;

        /// <summary>
        /// Test seams: the XP curve and the level ceiling. Default to the live enlightenment chart, which is read
        /// from the portal dat, so a test that does not load dats replaces both.
        /// </summary>
        internal static Func<int, ulong> TotalFor = EnlightenmentXpCurve.GetTotalXPRequiredForLevel;
        internal static Func<int> Ceiling = () => EnlightenmentXpCurve.HardCeilingLevel;

        /// <summary>
        /// Test seam: the highest Level of any character on the account (0 when it has none). The default is
        /// <see cref="DefaultAccountCharacterMaxLevel"/>, which reads PlayerManager's account index and CACHES the answer per account
        /// (<see cref="CapCacheTtl"/>), because the deletion flags of an OFFLINE character are shard-database reads (OfflinePlayer.IsDeleted
        /// and IsPendingDeletion each query the character stub), and the cap is read on every XP award and every capacity read. Only called
        /// with NO store lock held (see <see cref="CapFor"/>).
        /// </summary>
        internal static Func<uint, int> AccountCharacterMaxLevel = DefaultAccountCharacterMaxLevel;

        /// <summary>Test seam: the characters of an account for the default cap source. Default is PlayerManager's in-memory account index.</summary>
        internal static Func<uint, IEnumerable<IPlayer>> CharacterSource = accountId => PlayerManager.GetAccountPlayersSnapshot(accountId);

        /// <summary>How long a computed best-character level is reused. Level-ups, logins and character delete or restore invalidate it sooner.</summary>
        internal static readonly TimeSpan CapCacheTtl = TimeSpan.FromSeconds(60);

        /// <summary>After a failed lookup the last known value (or the floor) is served for this long before another lookup is tried.</summary>
        internal static readonly TimeSpan CapFailureRetry = TimeSpan.FromSeconds(5);

        private sealed class CapEntry
        {
            public readonly int Best;
            public readonly DateTime ExpiresAt;

            public CapEntry(int best, DateTime expiresAt)
            {
                Best = best;
                ExpiresAt = expiresAt;
            }
        }

        private static readonly ConcurrentDictionary<uint, CapEntry> capCache = new ConcurrentDictionary<uint, CapEntry>();

        /// <summary>Lookups the default cap source has made (cache misses). For tests.</summary>
        internal static int CapLookups;

        /// <summary>
        /// Per-account invalidation counter, bumped by <see cref="InvalidateCap"/>. A lookup remembers it before it starts and stores its
        /// result only if it is unchanged, so a lookup that was already in flight when a level-up, delete or restore invalidated the account
        /// cannot write its stale answer back over the invalidation.
        /// </summary>
        private static readonly ConcurrentDictionary<uint, int> capGeneration = new ConcurrentDictionary<uint, int>();

        /// <summary>Bumped by <see cref="InvalidateAllCaps"/>: the same guard for every account, including ones with no entry yet.</summary>
        private static int capEpoch;

        /// <summary>
        /// Marks one account's cached best-character level stale (a character levelled up, logged in or out, was deleted or restored). The
        /// last value is kept as the fallback for a failed lookup. Takes no lock beyond the dictionary's own.
        /// </summary>
        internal static void InvalidateCap(uint accountId)
        {
            if (accountId == 0)
                return;

            capGeneration.AddOrUpdate(accountId, 1, (_, generation) => generation + 1);

            if (capCache.TryGetValue(accountId, out var entry))
                capCache[accountId] = new CapEntry(entry.Best, DateTime.MinValue);
        }

        /// <summary>Marks every account's cached level stale (a character was deleted and its account is not known).</summary>
        internal static void InvalidateAllCaps()
        {
            Interlocked.Increment(ref capEpoch);

            foreach (var accountId in capCache.Keys)
                InvalidateCap(accountId);
        }

        /// <summary>
        /// The default cap source: the cached best level of the account's characters, recomputed (through <see cref="CharacterSource"/>,
        /// which for offline characters reads the shard database) only on a miss, an expiry or an invalidation. A lookup that throws never
        /// propagates out of AddXp or a reader: it serves the last known value, or 0 (which <see cref="CapFor"/> lifts to the floor) when there
        /// is none, logs a warning, and is not retried for <see cref="CapFailureRetry"/>.
        /// </summary>
        internal static int DefaultAccountCharacterMaxLevel(uint accountId)
        {
            if (accountId == 0)
                return 0;

            var now = Now();

            capCache.TryGetValue(accountId, out var cached);

            if (cached != null && now < cached.ExpiresAt)
                return cached.Best;

            // remembered BEFORE the lookup: an invalidation that lands while it runs makes its answer stale (not stored)
            capGeneration.TryGetValue(accountId, out var generation);
            var epoch = Volatile.Read(ref capEpoch);

            bool Unchanged()
            {
                capGeneration.TryGetValue(accountId, out var current);

                return current == generation && Volatile.Read(ref capEpoch) == epoch;
            }

            try
            {
                Interlocked.Increment(ref CapLookups);

                var best = MaxCharacterLevel(CharacterSource(accountId));

                if (Unchanged())
                    capCache[accountId] = new CapEntry(best, Now() + CapCacheTtl);

                return best;
            }
            catch (Exception ex)
            {
                var last = cached?.Best ?? 0;

                // stamped from AFTER the failed lookup: a lookup that blocked for longer than the retry window before throwing (the shard
                // database retries internally) would otherwise store a backoff that had already expired, and the next caller would block again
                if (Unchanged())
                    capCache[accountId] = new CapEntry(last, Now() + CapFailureRetry);

                log.Warn($"[MULELEVEL] account {accountId}: reading its characters' levels for the mule level cap failed; using {(cached != null ? "the last known level " + last : "the level floor")}: {ex.GetFullMessage()}");

                return last;
            }
        }

        /// <summary>
        /// The pure half of the default cap source: the highest Level among <paramref name="characters"/>, skipping deleted and
        /// pending-deletion ones and converted IsMule storage characters (0 when none count). A storage mule's level is granted by the
        /// conversion, not earned, so it is not a character for this cap (the same skip as Player_AltCharacterBonus).
        /// </summary>
        internal static int MaxCharacterLevel(IEnumerable<IPlayer> characters)
        {
            var best = 0;

            foreach (var character in characters)
            {
                if (character.IsDeleted || character.IsPendingDeletion)
                    continue;

                if (character.GetProperty(ACE.Entity.Enum.Properties.PropertyBool.IsMule) ?? false)
                    continue;

                var level = character.Level ?? 1;

                if (level > best)
                    best = level;
            }

            return best;
        }

        /// <summary>
        /// THE LEVEL CAP (owner ruling 2026-12-18): a mule can be no higher than the account's highest-level character, so
        /// max(<see cref="MinLevel"/>, min(<see cref="Ceiling"/>, that level)). The floor wins: an account whose best character is level 5
        /// still has level-10 mules. Takes no store lock and MUST be called with none held, because it reaches PlayerManager's own lock;
        /// every caller computes it BEFORE taking <c>entry.Sync</c>.
        ///
        /// DAT DEPENDENCY. An account at or below the floor never touches <see cref="Ceiling"/>.
        /// </summary>
        public static int CapFor(uint accountId)
        {
            var best = AccountCharacterMaxLevel(accountId);

            if (best <= MinLevel)
                return MinLevel;

            return Math.Max(MinLevel, Math.Min(Ceiling(), best));
        }

        private static (bool, List<AccountMuleLevel>) DefaultLoad(uint accountId)
        {
            return DatabaseManager.Shard.BaseDatabase.GetAccountMuleLevels(accountId);
        }

        private static bool DefaultSave(AccountMuleLevel row)
        {
            return DatabaseManager.Shard.BaseDatabase.UpsertAccountMuleLevel(row);
        }

        private sealed class Row
        {
            public uint FormWcid;
            public int Level = 1;
            public ulong TotalXp;
            public uint MonsterKills;
            public uint DuelKills;
            public uint LastCharacterGuid;
            public string LastCharacterName = string.Empty;

            /// <summary>Bumped by every mutation; a save only cleans the row if this still matches its snapshot.</summary>
            public long Version;
            public long SavedVersion;
            public DateTime DirtySince;

            public bool IsDirty => Version != SavedVersion;
        }

        /// <summary>
        /// THE FLOOR. A row's level and XP as readers see them: a row below the floor reads as the floor with at least the curve's XP
        /// for it (more XP is kept, and then the level continues from it by the curve); a row at or above the floor is untouched. A
        /// fresh row (level 1, no XP) therefore reads as a new form at the floor. Stored values are corrected by the next save, which
        /// writes what this returns (see <see cref="Snapshot"/>). Pure over the row and the two seams; takes no lock.
        ///
        /// DAT DEPENDENCY. A row at or above the floor, and the capacity read of an account with no rows (<see cref="TryAccountMaxLevel"/>
        /// starts at <see cref="MinLevel"/> without calling this), never touch <see cref="TotalFor"/> or <see cref="Ceiling"/>. A row
        /// BELOW the floor does: both default to the client dat's chart, read under the account's row lock (cheap, it is a cached array).
        /// The floor is deliberately not clamped to <see cref="Ceiling"/>, which is far above it.
        /// </summary>
        private static (int Level, ulong TotalXp) Effective(Row row, int min)
        {
            if (row.Level >= min)
                return (row.Level, row.TotalXp);

            var total = Math.Max(row.TotalXp, TotalFor(min));
            var level = min;
            var ceiling = Ceiling();

            while (level < ceiling && total >= TotalFor(level + 1))
                level++;

            return (level, total);
        }

        /// <summary>
        /// THE READ CLAMP. <see cref="Effective"/> with the level held to <paramref name="cap"/>: a row stored ABOVE the cap (levelled past
        /// the account's best character, or the best character was deleted or lowered) reads as the cap with the curve's XP for it
        /// (<c>TotalFor(cap)</c>: the mule sits exactly on the level with no progress toward a level it cannot reach, so XP-to-next reads 0),
        /// while the stored row is untouched. A row AT the cap keeps its stored XP. Pure over the row and the seams; takes no lock.
        /// </summary>
        private static (int Level, ulong TotalXp) Clamped(Row row, int cap)
        {
            var (level, total) = Effective(row, MinLevel);

            return level > cap ? (cap, TotalFor(cap)) : (level, total);
        }

        /// <summary>
        /// The level and XP a STORED row reads as under <paramref name="cap"/> (the floor, then the read clamp), for readers that hold an
        /// entity row rather than a store entry, such as the /top mule board. Same code path as <see cref="Get"/>; takes no lock.
        /// </summary>
        public static (int Level, ulong TotalXp) ReadAs(AccountMuleLevel stored, int cap) =>
            Clamped(new Row { FormWcid = stored.FormWcid, Level = stored.Level, TotalXp = stored.TotalXp }, cap);

        private static MuleLevelSnapshot SnapshotOf(Row row, int cap)
        {
            var (level, total) = Clamped(row, cap);

            return new MuleLevelSnapshot(level, total, row.MonsterKills, row.DuelKills);
        }

        private static readonly Row NoRow = new Row();

        private sealed class Entry
        {
            /// <summary>Guards Rows. Never held across SaveSource or LoadSource.</summary>
            public readonly object Sync = new object();

            /// <summary>Serializes the first read so it happens once. Taken with no other lock held.</summary>
            public readonly object LoadLock = new object();

            /// <summary>Serializes saves of this account. Never taken while Sync is held.</summary>
            public readonly object SaveLock = new object();

            /// <summary>Set (after Rows is filled) only by a successful read. Never set by a failure.</summary>
            public volatile bool Loaded;

            /// <summary>No load is attempted before this time; set by a failed read. Guarded by LoadLock.</summary>
            public DateTime NextLoadAttempt = DateTime.MinValue;

            /// <summary>True once a read has failed; the next success then reports a recovery. Guarded by LoadLock.</summary>
            public bool HadLoadFailure;

            /// <summary>One row per form KEY (<see cref="MuleFormKey.Of"/>).</summary>
            public readonly Dictionary<uint, Row> Rows = new Dictionary<uint, Row>();

            /// <summary>
            /// The account's stored row under the Bokrok Lugian wcid, as it was read, or null. Its values are already folded into the
            /// default form's row in <see cref="Rows"/>, which is the only one read or awarded to. Kept only so that a lowering
            /// (<see cref="SetLevel"/>) can lower it too, or the next load would fold the old level back.
            /// </summary>
            public Row AliasRow;
        }

        private static readonly ConcurrentDictionary<uint, Entry> entries = new ConcurrentDictionary<uint, Entry>();

        private static int dirtyRows;
        private static DateTime nextScan = DateTime.MinValue;
        private static int tickInFlight;

        /// <summary>Rows currently waiting for a save. Exposed for tests and for a cheap Tick early-out.</summary>
        internal static int DirtyRowCount => Volatile.Read(ref dirtyRows);

        // ---------------------------------------------------------------- reads

        /// <summary>
        /// Progress for one form, floored. An absent row reads as a new form at the floor. A row that could not be read reads as the
        /// floor too (the guaranteed minimum), with no XP or kills.
        /// </summary>
        public static MuleLevelSnapshot Get(uint accountId, uint formWcid)
        {
            var entry = GetEntry(accountId);

            if (!EnsureLoaded(accountId, entry))
                return SnapshotOf(NoRow, MinLevel);

            var cap = CapFor(accountId);

            lock (entry.Sync)
            {
                return SnapshotOf(entry.Rows.TryGetValue(MuleFormKey.Of(formWcid), out var row) ? row : NoRow, cap);
            }
        }

        /// <summary>
        /// The highest level across the account's forms, never below the floor once the account's rows are read: an account with no
        /// rows is <see cref="MinLevel"/>, because every account can summon the default form and every mule is at least that level.
        /// 1 when the read failed (unknown, so no capacity term; see <see cref="TryAccountMaxLevel"/>). Read live by vault and market
        /// capacity, so after the first load it is a dictionary scan under a lock.
        /// </summary>
        public static int AccountMaxLevel(uint accountId)
        {
            TryAccountMaxLevel(accountId, out var max);

            return max;
        }

        /// <summary>
        /// <see cref="AccountMaxLevel"/> that says whether the read worked. False means the account's progress is unavailable
        /// (the value is then 1, which is "unknown", not a level: the capacity term is then 0 and the vault keeps the term it cached, so
        /// the quote, the market cap and the vault cap all agree during an outage), so a caller that caches the result can keep what it had.
        /// </summary>
        public static bool TryAccountMaxLevel(uint accountId, out int max)
        {
            var entry = GetEntry(accountId);

            max = 1;

            if (!EnsureLoaded(accountId, entry))
                return false;

            max = MinLevel;

            var cap = CapFor(accountId);

            lock (entry.Sync)
            {
                foreach (var row in entry.Rows.Values)
                {
                    var level = Clamped(row, cap).Level;

                    if (level > max)
                        max = level;
                }

                return true;
            }
        }

        /// <summary>
        /// Called (outside every store lock) when an account's progress loads successfully after an earlier failed read, so a
        /// consumer that cached a level-derived value while the read was down (the vault's capacity term) can recompute it.
        /// </summary>
        internal static Action<uint> LoadRecovered;

        /// <summary>
        /// Every form the account has progress rows for, lowest wcid first. False when the read is unavailable. Used by /mule status.
        /// </summary>
        public static bool TryGetForms(uint accountId, out List<KeyValuePair<uint, MuleLevelSnapshot>> forms)
        {
            forms = new List<KeyValuePair<uint, MuleLevelSnapshot>>();

            var entry = GetEntry(accountId);

            if (!EnsureLoaded(accountId, entry))
                return false;

            var cap = CapFor(accountId);

            lock (entry.Sync)
            {
                foreach (var row in entry.Rows.Values.OrderBy(r => r.FormWcid))
                    forms.Add(new KeyValuePair<uint, MuleLevelSnapshot>(row.FormWcid, SnapshotOf(row, cap)));
            }

            return true;
        }

        /// <summary><see cref="Get"/> that says whether the read worked: false means unavailable, not the floor.</summary>
        public static bool TryGet(uint accountId, uint formWcid, out MuleLevelSnapshot snapshot) => TryGet(accountId, formWcid, out snapshot, out _);

        /// <summary>
        /// <see cref="TryGet(uint, uint, out MuleLevelSnapshot)"/> that also returns the cap the snapshot was clamped with, so a caller that
        /// needs both reads the cap once and cannot see two different caps.
        /// </summary>
        public static bool TryGet(uint accountId, uint formWcid, out MuleLevelSnapshot snapshot, out int cap)
        {
            var entry = GetEntry(accountId);

            snapshot = default;
            cap = MinLevel;

            if (!EnsureLoaded(accountId, entry))
                return false;

            cap = CapFor(accountId);

            lock (entry.Sync)
            {
                snapshot = SnapshotOf(entry.Rows.TryGetValue(MuleFormKey.Of(formWcid), out var row) ? row : NoRow, cap);

                return true;
            }
        }

        // ---------------------------------------------------------------- writes

        /// <summary>
        /// Adds XP to (account, form). Returns the levels before and after; a level-up is saved before this
        /// returns. The award builds on the FLOORED level and XP, so a new form's first award levels up from the floor; a stored row
        /// below the floor is rewritten at the floored values (and saved with the next flush). If the account's progress cannot be read
        /// the award is dropped and both levels are the floor. <paramref name="capRead"/> is a cap the caller already read through
        /// <see cref="TryGet(uint, uint, out MuleLevelSnapshot, out int)"/> and decided on: passing it makes this award use the same
        /// cap as that check.
        /// </summary>
        public static MuleLevelChange AddXp(uint accountId, uint formWcid, long award, uint characterGuid, string characterName, int? capRead = null)
        {
            formWcid = MuleFormKey.Of(formWcid);

            var entry = GetEntry(accountId);
            int oldLevel;
            int newLevel;

            if (!EnsureLoaded(accountId, entry))
            {
                log.Warn($"[MULELEVEL] account {accountId}: dropped a {award} XP award for form {formWcid} because its progress could not be read.");
                return new MuleLevelChange(MinLevel, MinLevel);
            }

            // The cap reaches PlayerManager's lock, so it is computed BEFORE the row lock is taken (lock order: never PlayerManager inside Sync).
            var cap = capRead ?? CapFor(accountId);

            lock (entry.Sync)
            {
                var row = GetOrAddRowLocked(entry, formWcid);

                var (floorLevel, floorTotal) = Effective(row, MinLevel);

                // At or above the cap the award is DISCARDED, not banked: nothing changes, the stored row is never rewritten (a row stored
                // above the cap keeps its level and XP, and MuleProgress.Add must not run on it because it would clamp the total DOWN to
                // the cap), and the levels reported are the clamped ones every reader shows.
                if (floorLevel >= cap)
                {
                    oldLevel = newLevel = cap;
                    return new MuleLevelChange(oldLevel, newLevel);
                }

                oldLevel = floorLevel;

                var (level, total, _) = MuleProgress.Add(floorLevel, floorTotal, award, TotalFor, cap);

                newLevel = level;

                // An award that changes nothing (at the ceiling) must not dirty the row.
                if (award > 0 && (level != row.Level || total != row.TotalXp))
                {
                    row.Level = level;
                    row.TotalXp = total;
                    Touch(row, characterGuid, characterName);
                }
            }

            // Off the calling thread: the save may wait on SaveLock or on a retrying database. A failed save leaves
            // the row dirty and Tick retries it.
            if (newLevel > oldLevel)
                Schedule(() => FlushEntry(accountId, entry, formWcid, null, 0));

            return new MuleLevelChange(oldLevel, newLevel);
        }

        /// <summary>
        /// Developer test hook (@mulelevel): writes the row to exactly <paramref name="target"/> (held to the floor and the cap) with the
        /// curve's XP for it, whether that raises or lowers it. Kill counts and stamps are untouched. Same locking as <see cref="AddXp"/>
        /// (cap before the row lock, flush off the calling thread). Returns whether it wrote; false (nothing written, <paramref name="change"/>
        /// both the floor) when the account's progress cannot be read.
        /// </summary>
        internal static bool SetLevel(uint accountId, uint formWcid, int target, uint characterGuid, string characterName, out MuleLevelChange change)
        {
            formWcid = MuleFormKey.Of(formWcid);

            var entry = GetEntry(accountId);

            if (!EnsureLoaded(accountId, entry))
            {
                log.Warn($"[MULELEVEL] account {accountId}: dropped a set-level to {target} for form {formWcid} because its progress could not be read.");
                change = new MuleLevelChange(MinLevel, MinLevel);
                return false;
            }

            var cap = CapFor(accountId);
            var level = Math.Max(MinLevel, Math.Min(target, cap));
            int oldLevel;

            lock (entry.Sync)
            {
                var row = GetOrAddRowLocked(entry, formWcid);

                oldLevel = Clamped(row, cap).Level;

                var total = TotalFor(level);

                if (row.Level != level || row.TotalXp != total)
                {
                    row.Level = level;
                    row.TotalXp = total;
                    Touch(row, characterGuid, characterName);
                }

                // a row still stored under the Bokrok Lugian wcid must come down with it, or the next load folds it back up
                var alias = entry.AliasRow;

                if (formWcid == MuleFormKey.Default && alias != null && (alias.Level > level || alias.TotalXp > total))
                {
                    alias.Level = level;
                    alias.TotalXp = total;
                    Touch(alias, characterGuid, characterName);
                }
            }

            Schedule(() => FlushEntry(accountId, entry, formWcid, null, 0));

            change = new MuleLevelChange(oldLevel, level);
            return true;
        }

        /// <summary>Counts one kill (monster, or duel when <paramref name="duel"/>). Saved by the next Tick or Flush.</summary>
        public static void AddKill(uint accountId, uint formWcid, bool duel, uint characterGuid, string characterName)
        {
            formWcid = MuleFormKey.Of(formWcid);

            var entry = GetEntry(accountId);

            if (!EnsureLoaded(accountId, entry))
            {
                log.Warn($"[MULELEVEL] account {accountId}: dropped a {(duel ? "duel" : "monster")} kill for form {formWcid} because its progress could not be read.");
                return;
            }

            lock (entry.Sync)
            {
                var row = GetOrAddRowLocked(entry, formWcid);

                if (duel)
                    row.DuelKills++;
                else
                    row.MonsterKills++;

                Touch(row, characterGuid, characterName);
            }
        }

        // ---------------------------------------------------------------- flushing

        /// <summary>Saves every dirty row of one account now (a mule being dismissed, a player logging out).</summary>
        public static void Flush(uint accountId)
        {
            if (!entries.TryGetValue(accountId, out var entry))
                return;

            FlushEntry(accountId, entry, null, null, 0);
        }

        /// <summary>Saves every dirty row of every account, giving up after 10 seconds. See <see cref="FlushAll(TimeSpan)"/>.</summary>
        public static void FlushAll() => FlushAll(TimeSpan.FromSeconds(10));

        /// <summary>
        /// Saves every dirty row of every account, for a clean shutdown, and returns within roughly
        /// <paramref name="cap"/> however the database behaves: the work runs on a pool task that is waited on for
        /// the cap, it stops between rows once the cap has passed, and it stops at the first failed save (the
        /// database is evidently down, so paying a retry window per remaining row would only burn the cap). Logs how
        /// many rows were left unsaved. Never throws.
        /// </summary>
        public static void FlushAll(TimeSpan cap)
        {
            if (Volatile.Read(ref dirtyRows) == 0)
                return;

            var stopAt = Stopwatch.GetTimestamp() + (long)(cap.TotalSeconds * Stopwatch.Frequency);

            var task = Task.Run(() =>
            {
                foreach (var pair in entries.ToArray())
                {
                    if (Stopwatch.GetTimestamp() >= stopAt)
                        return;

                    if (!FlushEntry(pair.Key, pair.Value, null, null, stopAt))
                        return;
                }
            });

            try
            {
                task.Wait(cap);
            }
            catch (Exception ex)
            {
                log.Error($"[MULELEVEL] FlushAll failed: {ex.GetBaseException().Message}");
            }

            var left = Volatile.Read(ref dirtyRows);

            if (left > 0)
                log.Error($"[MULELEVEL] shutdown flush left {left} dirty mule level row(s) unsaved (cap {cap.TotalSeconds:0.#}s); that progress is lost.");
        }

        /// <summary>
        /// Saves rows that have been dirty for mule_level_flush_seconds as of <paramref name="now"/>. Returns at
        /// once when nothing is dirty, and scans at most once a second otherwise.
        /// </summary>
        public static void Tick(DateTime now)
        {
            if (Volatile.Read(ref dirtyRows) == 0)
                return;

            if (now < nextScan)
                return;

            nextScan = now.AddSeconds(1);

            foreach (var pair in entries.ToArray())
                FlushEntry(pair.Key, pair.Value, null, now, 0);
        }

        /// <summary>
        /// The world heartbeat's entry point. Does the same work as <see cref="Tick"/> but off the calling thread,
        /// so a slow database never stalls the world loop; a tick still running is not stacked on.
        /// </summary>
        public static void TickFromHeartbeat(DateTime now)
        {
            if (Volatile.Read(ref dirtyRows) == 0)
                return;

            if (now < nextScan)
                return;

            if (Interlocked.CompareExchange(ref tickInFlight, 1, 0) != 0)
                return;

            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                try
                {
                    Tick(now);
                }
                catch (Exception ex)
                {
                    log.Error($"[MULELEVEL] Tick threw: {ex.GetFullMessage()}");
                }
                finally
                {
                    Volatile.Write(ref tickInFlight, 0);
                }
            }, null);
        }

        /// <summary>
        /// Saves the dirty rows of one account. <paramref name="onlyForm"/> restricts it to one form;
        /// <paramref name="dueAt"/> restricts it to rows dirty for at least the flush interval as of that time
        /// (null saves every dirty row).
        /// </summary>
        /// <summary>
        /// Returns false if a save failed or <paramref name="stopAt"/> (a Stopwatch timestamp, 0 = none) passed
        /// before every row was written.
        /// </summary>
        private static bool FlushEntry(uint accountId, Entry entry, uint? onlyForm, DateTime? dueAt, long stopAt)
        {
            var allOk = true;

            lock (entry.SaveLock)
            {
                List<(Row Row, AccountMuleLevel Snapshot, long Version)> work = null;

                lock (entry.Sync)
                {
                    if (!entry.Loaded)
                        return true;

                    var interval = dueAt.HasValue ? FlushInterval() : TimeSpan.Zero;

                    var rows = entry.AliasRow == null ? entry.Rows.Values.AsEnumerable() : entry.Rows.Values.Append(entry.AliasRow);

                    foreach (var row in rows)
                    {
                        if (!row.IsDirty)
                            continue;

                        if (onlyForm.HasValue && MuleFormKey.Of(row.FormWcid) != onlyForm.Value)
                            continue;

                        if (dueAt.HasValue && dueAt.Value - row.DirtySince < interval)
                            continue;

                        work ??= new List<(Row, AccountMuleLevel, long)>();
                        work.Add((row, Snapshot(accountId, row), row.Version));
                    }
                }

                if (work == null)
                    return true;

                foreach (var item in work)
                {
                    if (stopAt != 0 && Stopwatch.GetTimestamp() >= stopAt)
                    {
                        allOk = false;
                        break;
                    }

                    var ok = false;

                    try
                    {
                        ok = SaveSource(item.Snapshot);
                    }
                    catch (Exception ex)
                    {
                        log.Error($"[MULELEVEL] account {accountId}, form {item.Row.FormWcid}: save threw: {ex.GetFullMessage()}");
                    }

                    lock (entry.Sync)
                    {
                        if (ok)
                        {
                            if (item.Row.Version == item.Version)
                            {
                                item.Row.SavedVersion = item.Version;
                                Interlocked.Decrement(ref dirtyRows);
                            }
                        }
                        else
                        {
                            allOk = false;
                            log.Error($"[MULELEVEL] account {accountId}, form {item.Row.FormWcid}: save failed, level {item.Snapshot.Level} stays in memory and will be retried.");

                            // Restart the interval from the failed attempt so a down database costs one retry
                            // and one log line per interval, not per heartbeat.
                            item.Row.DirtySince = dueAt ?? Now();
                        }
                    }

                    // A failed save means the database is down; do not pay a retry window per remaining row.
                    if (!ok && stopAt != 0)
                        break;
                }
            }

            return allOk;
        }

        // ---------------------------------------------------------------- helpers

        private static Entry GetEntry(uint accountId) => entries.GetOrAdd(accountId, _ => new Entry());

        private static TimeSpan FlushInterval()
        {
            var seconds = PropertyManager.GetLong(FlushSecondsKey, 60).Item;

            return TimeSpan.FromSeconds(seconds < 1 ? 1 : seconds);
        }

        /// <summary>
        /// Loads the account's rows once. Called with NO lock held. A failed read leaves Loaded false (never
        /// "no progress") and starts <see cref="LoadRetryCooldown"/>; calls inside the cooldown return false
        /// without reading or logging.
        /// </summary>
        private static bool EnsureLoaded(uint accountId, Entry entry)
        {
            if (entry.Loaded)
                return true;

            var ok = EnsureLoadedCore(accountId, entry, out var recovered);

            if (recovered)
            {
                try
                {
                    LoadRecovered?.Invoke(accountId);
                }
                catch (Exception ex)
                {
                    log.Error($"[MULELEVEL] account {accountId}: the load-recovered hook threw: {ex.GetFullMessage()}");
                }
            }

            return ok;
        }

        private static bool EnsureLoadedCore(uint accountId, Entry entry, out bool recovered)
        {
            recovered = false;

            if (entry.Loaded)
                return true;

            lock (entry.LoadLock)
            {
                if (entry.Loaded)
                    return true;

                var now = Now();

                if (now < entry.NextLoadAttempt)
                    return false;

                (bool Ok, List<AccountMuleLevel> Rows) result;

                try
                {
                    result = LoadSource(accountId);
                }
                catch (Exception ex)
                {
                    log.Error($"[MULELEVEL] account {accountId}: reading mule progress threw: {ex.GetFullMessage()}");
                    entry.NextLoadAttempt = now + LoadRetryCooldown;
                    entry.HadLoadFailure = true;
                    return false;
                }

                if (!result.Ok || result.Rows == null)
                {
                    log.Error($"[MULELEVEL] account {accountId}: could not read mule progress; treating it as unavailable (not as level 1) and retrying after {LoadRetryCooldown.TotalSeconds:0}s.");
                    entry.NextLoadAttempt = now + LoadRetryCooldown;
                    entry.HadLoadFailure = true;
                    return false;
                }

                lock (entry.Sync)
                {
                    // nothing is written here: the fold is repeated on every load, and only a later award or kill saves a row
                    foreach (var r in MergeForms(result.Rows))
                        entry.Rows[r.FormWcid] = RowOf(r);

                    var alias = result.Rows.FirstOrDefault(r => r.FormWcid == MuleFormKey.BokrokLugianWcid);
                    entry.AliasRow = alias == null ? null : RowOf(alias);
                }

                entry.Loaded = true;
                recovered = entry.HadLoadFailure;
                return true;
            }
        }

        private static Row RowOf(AccountMuleLevel stored) => new Row
        {
            FormWcid = stored.FormWcid,
            Level = stored.Level < 1 ? 1 : stored.Level,
            TotalXp = stored.TotalXp,
            MonsterKills = stored.MonsterKills,
            DuelKills = stored.DuelKills,
            LastCharacterGuid = stored.LastCharacterGuid,
            LastCharacterName = stored.LastCharacterName ?? string.Empty,
        };

        /// <summary>
        /// THE ONE PLACE stored rows of two wcids become one form (<see cref="MuleFormKey"/>): one row per (account, form key), each
        /// with the HIGHER of its sources' level, XP, monster kills and duel kills, never their sum, so folding twice changes
        /// nothing. The character stamp comes from the most recently written source. Rows come back in the order their key first
        /// appears. Builds new rows and never edits the ones passed in.
        /// </summary>
        internal static List<AccountMuleLevel> MergeForms(IEnumerable<AccountMuleLevel> stored)
        {
            var merged = new List<AccountMuleLevel>();

            foreach (var group in stored.GroupBy(r => (r.AccountId, Key: MuleFormKey.Of(r.FormWcid))))
            {
                var latest = group.OrderByDescending(r => r.UpdatedUnixTime).First();

                merged.Add(new AccountMuleLevel
                {
                    AccountId = group.Key.AccountId,
                    FormWcid = group.Key.Key,
                    Level = group.Max(r => r.Level),
                    TotalXp = group.Max(r => r.TotalXp),
                    MonsterKills = group.Max(r => r.MonsterKills),
                    DuelKills = group.Max(r => r.DuelKills),
                    LastCharacterGuid = latest.LastCharacterGuid,
                    LastCharacterName = latest.LastCharacterName,
                    UpdatedUnixTime = latest.UpdatedUnixTime,
                });
            }

            return merged;
        }

        private static Row GetOrAddRowLocked(Entry entry, uint formWcid)
        {
            if (!entry.Rows.TryGetValue(formWcid, out var row))
            {
                row = new Row { FormWcid = formWcid };
                entry.Rows[formWcid] = row;
            }

            return row;
        }

        /// <summary>Marks a row changed. Must be called with entry.Sync held.</summary>
        private static void Touch(Row row, uint characterGuid, string characterName)
        {
            if (characterGuid != 0)
                row.LastCharacterGuid = characterGuid;

            if (!string.IsNullOrEmpty(characterName))
                row.LastCharacterName = characterName.Length > NameMaxLength ? characterName.Substring(0, NameMaxLength) : characterName;

            if (!row.IsDirty)
            {
                row.DirtySince = Now();
                Interlocked.Increment(ref dirtyRows);
            }

            row.Version++;
        }

        /// <summary>Matches account_mule_level.last_Character_Name's varchar(64).</summary>
        private const int NameMaxLength = 64;

        private static AccountMuleLevel Snapshot(uint accountId, Row row)
        {
            var floored = Effective(row, MinLevel);

            return new AccountMuleLevel
            {
                AccountId = accountId,
                FormWcid = row.FormWcid,
                Level = floored.Level,
                TotalXp = floored.TotalXp,
                MonsterKills = row.MonsterKills,
                DuelKills = row.DuelKills,
                LastCharacterGuid = row.LastCharacterGuid,
                LastCharacterName = row.LastCharacterName,
                UpdatedUnixTime = (Now() - DateTime.UnixEpoch).TotalSeconds,
            };
        }

        /// <summary>Drops every cached account without saving. Tests only.</summary>
        internal static void ResetForTests()
        {
            entries.Clear();
            capCache.Clear();
            capGeneration.Clear();
            Volatile.Write(ref dirtyRows, 0);
            nextScan = DateTime.MinValue;
            Volatile.Write(ref tickInFlight, 0);
        }
    }
}
