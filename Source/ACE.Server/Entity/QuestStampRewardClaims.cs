using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

using log4net;

using ACE.Server.Entity.RewardClaims;
using ACE.Server.Managers;
using ACE.Server.WorldEvents;
using ACE.Server.WorldObjects;

namespace ACE.Server.Entity
{
    public enum StampGrantKind
    {
        Crate,
        Pack
    }

    /// <summary>One reward the ladder owes the account: the ledger key, the weenie, and (for a crate) the reward profile to stamp on it.</summary>
    public sealed record StampGrant(uint Threshold, StampGrantKind Kind, string Key, uint Wcid, string Profile);

    /// <summary>What <see cref="QuestStampRewardClaims.Plan"/> decided: the grants that fit, ascending, and the owed ones that did not.</summary>
    public sealed record StampPlan(IReadOnlyList<StampGrant> Grants, IReadOnlyList<StampGrant> SkippedForRoom);

    /// <summary>
    /// A cumulative room reservation. Production wraps ONE <see cref="ItemsToReceive"/> for a whole claim, so a crate costs an inventory slot
    /// plus burden and a pack costs a container slot plus burden, summed over every reservation made so far.
    /// </summary>
    public interface IClaimRoom
    {
        /// <summary>Reserves room for one <paramref name="wcid"/>. FALSE reserves nothing (the reservation is rolled back) and the caller skips the grant.</summary>
        bool TryReserve(uint wcid);
    }

    /// <summary>One created reward object, as the executor sees it.</summary>
    public interface IClaimItem
    {
        string Name { get; }
    }

    /// <summary>The player-side half of a claim, behind a seam so the executor is testable without a Player or a weenie database.</summary>
    public interface IStampClaimHost
    {
        uint AccountId { get; }
        uint CharacterId { get; }

        /// <summary>The raw client address for the audit column (the claim is NOT keyed by it). May be null.</summary>
        string Address { get; }

        bool IsPvpTemplated { get; }

        /// <summary>The account quest stamp HIGH-WATER mark (Player.GetAccountQuestStampHighWater), never the live total.</summary>
        long HighWater { get; }

        /// <summary>A fresh cumulative room reservation over the player's current pack.</summary>
        IClaimRoom BeginRoom();

        /// <summary>Creates the object for <paramref name="grant"/>; a crate is stamped with its profile at multiplier 1.0. NULL = it could not be created.</summary>
        IClaimItem CreateItem(StampGrant grant);

        /// <summary>Puts the object into the player's pack with its networking. FALSE = it did not fit.</summary>
        bool TryGive(IClaimItem item);

        /// <summary>Whether the object is in the player's pack now. Asked only after TryGive threw, so a half-completed give is measured rather than guessed.</summary>
        bool Holds(IClaimItem item);

        void Destroy(IClaimItem item);

        void Say(string text);

        /// <summary>At least one claim changed (a give or a ledger denial): refresh the web ladder and anything else reading the cache.</summary>
        void OnClaimsChanged();
    }

    public enum StampClaimStatus
    {
        /// <summary>A switch is off, the ladder is empty, the account is 0 or the claimant is PvP-templated. Nothing was read or recorded.</summary>
        Closed,

        /// <summary>No crate or pack rung is reached, or every reached one is claimed. Silent.</summary>
        NothingToClaim,

        /// <summary>The ledger read or a claim insert failed. The claim stopped there.</summary>
        StoreFailed,

        /// <summary>A reward object could not be created (a content or world-database fault). Nothing was recorded for it and the claim stopped there.</summary>
        CreateFailed,

        /// <summary>The claim ran to its end (some, all or none of the owed rewards were given).</summary>
        Processed
    }

    public sealed record StampClaimResult(StampClaimStatus Status, IReadOnlyList<StampGrant> Given, IReadOnlyList<StampGrant> SkippedForRoom);

    /// <summary>
    /// The account-wide quest stamp reward claims: one reward crate per 250 stamps and one Drift Pack per 1000, each once per ACCOUNT, claimed from
    /// Deed-Counter Watari Jun with EmoteType.ClaimQuestStampRewards (9008).
    ///
    /// The ledger is reward_claim, written through <see cref="RewardClaimService.TryClaim"/> with ipKey NULL: once per account, and no household or
    /// address rule at all (owner ruling). The keys come only from <see cref="QuestStampRewardKeys"/>. The claim runs synchronously inside the
    /// emote, on the NPC's emote chain. Concurrent claims by two characters of one account (two Watari Jun instances or landblocks) are expected and
    /// safe: the ledger's primary key (claim_Key, account_Id) is the only adjudicator, and the loser of an insert is told DeniedAccount, destroys its
    /// object and gives nothing. Nothing here may be relied on to serialize them.
    ///
    /// FAIL CLOSED. The existing ClaimRewardOnce emote pays UNGATED when reward_claim_once_enabled is off (RewardClaimService.Evaluate,
    /// UngatedDisabled). Copying that would make a crate infinite, so this claim refuses outright, recording and giving nothing, whenever
    /// quest_stamp_milestones_enabled, quest_stamp_reward_claims_enabled or reward_claim_once_enabled is off.
    /// </summary>
    public static class QuestStampRewardClaims
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>Deed-Counter Watari Jun. The npc_Wcid written on every row, and the NPC the synthesized /rewardclaim entries belong to.</summary>
        public const uint NpcWcid = 1000310;

        /// <summary>This claim's own kill switch. Defaults TRUE (new settings default on).</summary>
        public const string EnabledKey = "quest_stamp_reward_claims_enabled";

        /// <summary>The multiplier a claimed crate is stamped with: exactly its profile's <c>draws</c> rolls (WorldEventRewardCrate.EffectiveRolls(draws, 1.0)).</summary>
        public const double CrateMultiplier = 1.0;

        public const string ClosedMessage = "The Deed-Counter's reward ledger is closed right now.";
        public const string StoreFailedMessage = "The reward ledger could not be reached. Nothing was given; please try again shortly.";

        /// <summary>A ledger failure after at least one grant of this claim already landed: "Nothing was given" would be false.</summary>
        public const string StoreFailedPartialMessage = "The reward ledger could not be reached. Your remaining rewards were not given; please try again shortly.";

        public const string CreateFailedMessage = "Something went wrong preparing your reward. Nothing more was given; please try again shortly.";

        // ---- pure planning ------------------------------------------------------------------------------------------------

        /// <summary>
        /// Walks the rungs with Threshold &lt;= <paramref name="level"/> in ascending order (a rung's crate before its pack) and decides each owed reward.
        /// A key in <paramref name="claimedKeys"/> is skipped without touching the room. Every other one reserves room through
        /// <paramref name="room"/>, cumulatively: the reservations of the grants already accepted count against the next. A reward that does not fit is
        /// returned in <see cref="StampPlan.SkippedForRoom"/>, and the walk goes on, so a full set of side-pack slots refuses a pack but still lets the
        /// crates through. Pure: no player, no database, no PropertyManager.
        /// </summary>
        public static StampPlan Plan(IReadOnlyList<MilestoneRow> ladder, long level, IReadOnlySet<string> claimedKeys, IClaimRoom room)
        {
            var grants = new List<StampGrant>();
            var skipped = new List<StampGrant>();

            if (ladder == null || ladder.Count == 0 || level <= 0)
                return new StampPlan(grants, skipped);

            claimedKeys ??= new HashSet<string>(StringComparer.Ordinal);

            var seen = new HashSet<string>(StringComparer.Ordinal);

            void Consider(StampGrant grant)
            {
                if (claimedKeys.Contains(grant.Key) || !seen.Add(grant.Key))
                    return;

                if (room == null || room.TryReserve(grant.Wcid))
                    grants.Add(grant);
                else
                    skipped.Add(grant);
            }

            foreach (var row in ladder.Where(r => r.Threshold <= level).OrderBy(r => r.Threshold))
            {
                if (row.Crate != null)
                    Consider(new StampGrant(row.Threshold, StampGrantKind.Crate, QuestStampRewardKeys.Crate(row.Threshold), row.Crate.Wcid, row.Crate.Profile));

                if (row.Pack != null)
                    Consider(new StampGrant(row.Threshold, StampGrantKind.Pack, QuestStampRewardKeys.Pack(row.Threshold), row.Pack.Wcid, null));
            }

            return new StampPlan(grants, skipped);
        }

        /// <summary>"No room for: 2 reward crates, 1 Drift Pack. Make room and speak to me again." Zero parts are omitted; null when nothing was skipped.</summary>
        public static string NoRoomLine(IEnumerable<StampGrant> skipped)
        {
            var list = skipped?.ToList();

            if (list == null || list.Count == 0)
                return null;

            var crates = list.Count(g => g.Kind == StampGrantKind.Crate);
            var packs = list.Count(g => g.Kind == StampGrantKind.Pack);
            var parts = new List<string>();

            if (crates > 0)
                parts.Add($"{crates} reward crate{(crates == 1 ? "" : "s")}");

            if (packs > 0)
                parts.Add($"{packs} Drift Pack{(packs == 1 ? "" : "s")}");

            return $"No room for: {string.Join(", ", parts)}. Make room and speak to me again.";
        }

        public static string ReceiveLine(string itemName, uint threshold) => $"You receive a {itemName} for reaching {threshold} quest stamps.";

        /// <summary>Whether any crate or pack rung is reached at <paramref name="level"/>. The cheap test that lets a talk with nothing to claim skip the ledger read.</summary>
        public static bool AnyReachedReward(IReadOnlyList<MilestoneRow> ladder, long level)
            => ladder != null && ladder.Any(r => r.Threshold <= level && (r.Crate != null || r.Pack != null));

        /// <summary>
        /// Builds the object for one grant: a crate is created, then stamped with its reward profile at <see cref="CrateMultiplier"/>
        /// (BEFORE it is given, so the object a player receives already carries what its opening needs); a pack is created as is. Returns null, creating
        /// NOTHING, when a crate's profile is not usable in the reward store (not loaded, no such profile, or no pool and no bundle): the crate would not
        /// open, and a null here is the retryable create-failed path, so no ledger key is recorded for it. Also null when <paramref name="create"/> yields nothing.
        /// </summary>
        public static WorldObject CreateGrantObject(StampGrant grant, Func<uint, WorldObject> create)
        {
            if (grant.Kind == StampGrantKind.Crate && !WorldEventHooks.RewardProfileOpens(grant.Profile))
            {
                log.Error($"[QSCLAIM] crate {grant.Key} (wcid {grant.Wcid}) not created: reward profile '{grant.Profile}' is unusable (store loaded={WorldEventHooks.RewardStoreLoaded}); nothing recorded, the player can retry");
                return null;
            }

            var item = create(grant.Wcid);

            if (item == null)
                return null;

            if (grant.Kind == StampGrantKind.Crate)
                WorldEventHooks.StampRewardCrate(item, grant.Profile, CrateMultiplier);

            return item;
        }

        // ---- switches -----------------------------------------------------------------------------------------------------

        /// <summary>The parent feature gate: with it off the whole quest stamp system is off (the command, the NPC read, the gems).</summary>
        public const string ParentKey = "quest_stamps_enabled";

        /// <summary>
        /// Why the SWITCHES close the claim, or null when they are all on: the parent feature gate, the milestone switch, this claim's own switch and the
        /// reward ledger switch. A switch that cannot be read is closed: this is the fail-closed reading, the opposite of the ClaimRewardOnce emote's
        /// ungated pass-through. The ledger switch uses RewardClaimService.Enabled (which has its own test seam). Reads no host and no database.
        /// </summary>
        public static string SwitchClosedReason()
        {
            if (!ReadBool(ParentKey))
                return ParentKey + " is off";

            if (!ReadBool("quest_stamp_milestones_enabled"))
                return "quest_stamp_milestones_enabled is off";

            if (!ReadBool(EnabledKey))
                return EnabledKey + " is off";

            if (!RewardClaimService.Enabled)
                return RewardClaimService.PropertyKey + " is off";

            return null;
        }

        /// <summary>
        /// False when a switch closes the claim. /quests and the web ladder read this so they never advertise a crate or pack the Deed-Counter would
        /// refuse. Switches only: the per-claimant reasons (account, templated) are not a property of the ladder.
        /// </summary>
        public static bool ClaimsOpen() => SwitchClosedReason() == null;

        /// <summary>Why the claim is closed for this claimant, or null when it may run: <see cref="SwitchClosedReason"/>, then the ladder, then the claimant.</summary>
        public static string ClosedReason(IStampClaimHost host, IReadOnlyList<MilestoneRow> ladder)
        {
            var switches = SwitchClosedReason();

            if (switches != null)
                return switches;

            if (ladder == null || ladder.Count == 0)
                return "the ladder is empty";

            if (host.AccountId == 0)
                return "the claimant has no account id";

            if (host.IsPvpTemplated)
                return "the claimant is PvP-templated";

            return null;
        }

        /// <summary>
        /// Whether the claimed-keys CACHE says this account has a reached crate or pack it has not claimed. Used only to decide whether a closed claim
        /// says so: a player with nothing owed hears nothing. An unloaded cache reads as nothing claimed, so it errs toward saying the ledger is closed.
        /// </summary>
        public static bool AnyReachedUnclaimedByCache(IReadOnlyList<MilestoneRow> ladder, long level, uint accountId)
            => ladder != null && ladder.Any(r => r.Threshold <= level
                && ((r.Crate != null && !QuestStampRewardClaimCache.IsClaimed(accountId, QuestStampRewardKeys.Crate(r.Threshold)))
                    || (r.Pack != null && !QuestStampRewardClaimCache.IsClaimed(accountId, QuestStampRewardKeys.Pack(r.Threshold)))));

        private static bool ReadBool(string key)
        {
            try
            {
                return PropertyManager.GetBool(key).Item;
            }
            catch (Exception ex)
            {
                log.Error($"[QSCLAIM] could not read {key}; treating the claim as closed", ex);
                return false;
            }
        }

        // ---- the claim ----------------------------------------------------------------------------------------------------

        /// <summary>
        /// One whole claim for one player. Order: switches (closed = one message, nothing read or recorded), the cheap no-reward exit, the AUTHORITATIVE
        /// ledger read (never the cache), the plan, then one grant at a time: create, record, give. A failure on one grant never leaves a recorded claim
        /// without its reward: a give that fails deletes the row it just wrote so the grant can be retried. Never throws.
        /// </summary>
        public static StampClaimResult Execute(IStampClaimHost host, IReadOnlyList<MilestoneRow> ladder = null)
        {
            var given = new List<StampGrant>();
            var skipped = new List<StampGrant>();

            try
            {
                ladder ??= QuestStampMilestones.Rows;

                var closed = ClosedReason(host, ladder);

                if (closed != null)
                {
                    log.Info($"[QSCLAIM] closed for account {host.AccountId}: {closed}");

                    // only a player who is owed something is told; anyone else gets nothing and the gem dialogue carries on
                    if (AnyReachedUnclaimedByCache(ladder, host.HighWater, host.AccountId))
                        host.Say(ClosedMessage);

                    return new StampClaimResult(StampClaimStatus.Closed, given, skipped);
                }

                var level = host.HighWater;

                if (!AnyReachedReward(ladder, level))
                    return new StampClaimResult(StampClaimStatus.NothingToClaim, given, skipped);

                if (!RewardClaimService.Store.TryGetRewardClaimKeysForAccount(host.AccountId, QuestStampRewardKeys.LadderKeys(ladder), out var keys) || keys == null)
                {
                    log.Error($"[QSCLAIM] account {host.AccountId}: the ledger read failed; nothing recorded");
                    host.Say(StoreFailedMessage);
                    return new StampClaimResult(StampClaimStatus.StoreFailed, given, skipped);
                }

                var claimed = new HashSet<string>(keys, StringComparer.Ordinal);

                // the authoritative answer also repairs the cache the /quests view and the web feed read
                if (QuestStampRewardClaimCache.Replace(host.AccountId, claimed))
                    host.OnClaimsChanged();

                var plan = Plan(ladder, level, claimed, host.BeginRoom());

                if (plan.Grants.Count == 0 && plan.SkippedForRoom.Count == 0)
                    return new StampClaimResult(StampClaimStatus.NothingToClaim, given, skipped);

                skipped.AddRange(plan.SkippedForRoom);

                foreach (var grant in plan.Grants)
                {
                    switch (ExecuteGrant(host, grant))
                    {
                        case GrantOutcome.Given:
                            given.Add(grant);
                            break;

                        case GrantOutcome.AlreadyClaimed:
                            break;

                        case GrantOutcome.NotGiven:
                            skipped.Add(grant);
                            break;

                        case GrantOutcome.CreateFailed:
                            SayNoRoom(host, skipped);
                            host.Say(CreateFailedMessage);
                            return Finish(host, StampClaimStatus.CreateFailed, given, skipped);

                        case GrantOutcome.StoreFailed:
                            SayNoRoom(host, skipped);
                            host.Say(given.Count > 0 ? StoreFailedPartialMessage : StoreFailedMessage);
                            return Finish(host, StampClaimStatus.StoreFailed, given, skipped);
                    }
                }

                SayNoRoom(host, skipped);

                return Finish(host, StampClaimStatus.Processed, given, skipped);
            }
            catch (Exception ex)
            {
                log.Error($"[QSCLAIM] account {host?.AccountId}: the claim threw; later grants were not attempted", ex);
                return new StampClaimResult(StampClaimStatus.StoreFailed, given, skipped);
            }
        }

        private static void SayNoRoom(IStampClaimHost host, List<StampGrant> skipped)
        {
            var line = NoRoomLine(skipped);

            if (line != null)
                host.Say(line);
        }

        private static StampClaimResult Finish(IStampClaimHost host, StampClaimStatus status, List<StampGrant> given, List<StampGrant> skipped)
        {
            if (given.Count > 0)
                host.OnClaimsChanged();

            return new StampClaimResult(status, given, skipped);
        }

        private enum GrantOutcome
        {
            Given,
            AlreadyClaimed,
            NotGiven,
            CreateFailed,
            StoreFailed
        }

        private static GrantOutcome ExecuteGrant(IStampClaimHost host, StampGrant grant)
        {
            // 1. create (and stamp) first, so a create failure stops BEFORE anything is recorded
            IClaimItem item = null;

            try
            {
                item = host.CreateItem(grant);
            }
            catch (Exception ex)
            {
                log.Error($"[QSCLAIM] account {host.AccountId}: creating wcid {grant.Wcid} for {grant.Key} threw", ex);
            }

            if (item == null)
            {
                log.Error($"[QSCLAIM] account {host.AccountId}: could not create wcid {grant.Wcid} for {grant.Key}; nothing recorded, the claim stops here");
                return GrantOutcome.CreateFailed;
            }

            // 2. record: ipKey NULL = once per account, no household rule (owner ruling)
            var outcome = RewardClaimService.TryClaim(grant.Key, host.AccountId, host.CharacterId, NpcWcid, null, host.Address);

            switch (outcome)
            {
                case RewardClaimOutcome.Granted:
                    break;

                case RewardClaimOutcome.DeniedAccount:
                    // another session or a lagging read: the ledger already holds it. Not an error, and not ours to give.
                    SafeDestroy(host, item);
                    QuestStampRewardClaimCache.Add(host.AccountId, grant.Key);
                    host.OnClaimsChanged();
                    log.Info($"[QSCLAIM] account {host.AccountId}: {grant.Key} was already claimed (denied:account)");
                    return GrantOutcome.AlreadyClaimed;

                default:
                    SafeDestroy(host, item);
                    log.Error($"[QSCLAIM] account {host.AccountId}: the ledger refused {grant.Key} ({outcome}); nothing given, the claim stops here");
                    return GrantOutcome.StoreFailed;
            }

            // 3. give. The row now exists, so a give that does not land MUST take it back.
            var name = item.Name;
            bool delivered;

            try
            {
                delivered = host.TryGive(item);
            }
            catch (Exception ex)
            {
                // TryCreateInInventoryWithNetworking can add the object and then throw (send, save): measure rather than guess
                delivered = SafeHolds(host, item);
                log.Error($"[QSCLAIM] account {host.AccountId}: giving {grant.Key} threw; the object {(delivered ? "IS" : "is NOT")} in the pack", ex);
            }

            if (delivered)
            {
                QuestStampRewardClaimCache.Add(host.AccountId, grant.Key);
                host.Say(ReceiveLine(name, grant.Threshold));
                log.Info($"[QSCLAIM] account {host.AccountId}: gave {name} (wcid {grant.Wcid}) for {grant.Key} to character 0x{host.CharacterId:X8}");
                return GrantOutcome.Given;
            }

            SafeDestroy(host, item);

            var deleted = 0;
            var undone = false;

            try
            {
                undone = RewardClaimService.Store.Delete(grant.Key, host.AccountId, null, out deleted);
            }
            catch (Exception ex)
            {
                log.Error($"[QSCLAIM] account {host.AccountId}: deleting the claim row {grant.Key} threw", ex);
            }

            if (undone)
                log.Error($"[QSCLAIM] account {host.AccountId}: could not give {grant.Key} (wcid {grant.Wcid}) to character 0x{host.CharacterId:X8}; the claim row was deleted ({deleted} row) so it can be retried");
            else
                log.Error($"[QSCLAIM] account {host.AccountId}: could not give {grant.Key} (wcid {grant.Wcid}) AND could not delete its claim row; the account is owed this reward. Recover with /rewardclaim clear {grant.Key} account <name>");

            return GrantOutcome.NotGiven;
        }

        private static void SafeDestroy(IStampClaimHost host, IClaimItem item)
        {
            try
            {
                host.Destroy(item);
            }
            catch (Exception ex)
            {
                log.Error("[QSCLAIM] destroying an unclaimed reward object threw", ex);
            }
        }

        private static bool SafeHolds(IStampClaimHost host, IClaimItem item)
        {
            try
            {
                return host.Holds(item);
            }
            catch (Exception ex)
            {
                log.Error("[QSCLAIM] checking whether the reward object is in the pack threw", ex);
                return false;
            }
        }
    }

    /// <summary>
    /// The per-ACCOUNT set of crate and pack ledger keys already claimed. Preloaded at login off the world thread, repaired by every claim's
    /// authoritative read, and read by /quests and the web tracker feed (which never touch the database). Immutable snapshots, swapped whole, so a
    /// reader on any thread sees a consistent set. <see cref="Version"/> changes exactly when the set does; it is part of the tracker's stamps
    /// signature so a change reaches the account's online characters.
    ///
    /// Entries are never evicted: one small set per account that has logged in since boot, replaced at every login.
    /// </summary>
    public static class QuestStampRewardClaimCache
    {
        private sealed class Snapshot
        {
            public readonly HashSet<string> Keys;
            public readonly long Version;

            public Snapshot(HashSet<string> keys, long version)
            {
                Keys = keys;
                Version = version;
            }
        }

        private static readonly ConcurrentDictionary<uint, Snapshot> accounts = new ConcurrentDictionary<uint, Snapshot>();
        private static long versions;

        /// <summary>True once a read for the account has landed. Until then every key reads as unclaimed.</summary>
        public static bool IsLoaded(uint accountId) => accounts.ContainsKey(accountId);

        /// <summary>The full ledger key (QuestStampRewardKeys.Crate/Pack). False when unloaded.</summary>
        public static bool IsClaimed(uint accountId, string key) => accounts.TryGetValue(accountId, out var s) && s.Keys.Contains(key);

        /// <summary>0 when unloaded; otherwise a number unique to the current set. Only compared for equality.</summary>
        public static long Version(uint accountId) => accounts.TryGetValue(accountId, out var s) ? s.Version : 0;

        /// <summary>The claimed keys right now (a copy).</summary>
        public static IReadOnlyCollection<string> Keys(uint accountId) => accounts.TryGetValue(accountId, out var s) ? s.Keys.ToList() : new List<string>();

        /// <summary>Installs <paramref name="keys"/> as the account's set. TRUE when that changed what readers see (first load, or a different set).</summary>
        public static bool Replace(uint accountId, IEnumerable<string> keys)
        {
            if (accountId == 0)
                return false;

            var set = new HashSet<string>(keys ?? Enumerable.Empty<string>(), StringComparer.Ordinal);

            while (true)
            {
                if (!accounts.TryGetValue(accountId, out var current))
                {
                    if (accounts.TryAdd(accountId, new Snapshot(set, System.Threading.Interlocked.Increment(ref versions))))
                        return true;

                    continue;
                }

                if (current.Keys.SetEquals(set))
                    return false;

                if (accounts.TryUpdate(accountId, new Snapshot(set, System.Threading.Interlocked.Increment(ref versions)), current))
                    return true;
            }
        }

        /// <summary>Adds one key to the account's set (creating it when unloaded). TRUE when the key was new.</summary>
        public static bool Add(uint accountId, string key)
        {
            if (accountId == 0 || string.IsNullOrEmpty(key))
                return false;

            while (true)
            {
                if (!accounts.TryGetValue(accountId, out var current))
                {
                    if (accounts.TryAdd(accountId, new Snapshot(new HashSet<string>(StringComparer.Ordinal) { key }, System.Threading.Interlocked.Increment(ref versions))))
                        return true;

                    continue;
                }

                if (current.Keys.Contains(key))
                    return false;

                var next = new HashSet<string>(current.Keys, StringComparer.Ordinal) { key };

                if (accounts.TryUpdate(accountId, new Snapshot(next, System.Threading.Interlocked.Increment(ref versions)), current))
                    return true;
            }
        }

        /// <summary>
        /// Reads which of the ladder's crate and pack keys the account holds from the ledger and installs the answer. For the login preload: it runs
        /// on a pool thread, never the world thread. A ladder with no crate or pack rows has nothing to read (no query, nothing installed, TRUE).
        /// A failed read leaves the cache as it was (unloaded reads as nothing claimed) and returns FALSE; the NPC path re-reads regardless.
        /// </summary>
        public static bool Load(uint accountId, IRewardClaimStore store, IReadOnlyList<MilestoneRow> ladder, out bool changed)
        {
            changed = false;

            if (accountId == 0 || store == null)
                return false;

            var ladderKeys = QuestStampRewardKeys.LadderKeys(ladder);

            if (ladderKeys.Count == 0)
                return true;

            if (!store.TryGetRewardClaimKeysForAccount(accountId, ladderKeys, out var keys) || keys == null)
                return false;

            changed = Replace(accountId, keys);
            return true;
        }

        /// <summary>Test seam: forgets everything.</summary>
        internal static void ResetForTesting() => accounts.Clear();
    }
}
