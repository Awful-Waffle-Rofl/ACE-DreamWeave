using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;

using log4net;

using ACE.Entity.Enum.Properties;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.WorldEvents;

namespace ACE.Server.Entity
{
    /// <summary>One effect a milestone grants. Kind is one of <see cref="QuestStampMilestones.KnownKinds"/>.</summary>
    public sealed record MilestoneEffect(string Kind, double Amount);

    /// <summary>A portal gem claimed from Deed-Counter Watari Jun with the named claim quest.</summary>
    public sealed record MilestoneGem(string ClaimQuest, uint Wcid);

    /// <summary>A reward crate claimed from Deed-Counter Watari Jun. Tier is one of <see cref="QuestStampMilestones.CrateTiers"/>; Profile is a rewards.json profile id; Wcid is the crate weenie.</summary>
    public sealed record MilestoneCrate(string Tier, string Profile, uint Wcid);

    /// <summary>A Drift Pack (a container) claimed from Deed-Counter Watari Jun.</summary>
    public sealed record MilestonePack(uint Wcid);

    /// <summary>One rung of the quest stamp ladder. Gem, Crate and Pack are null when the rung grants none of them. Label may be empty on a crate/pack-only rung.</summary>
    public sealed record MilestoneRow(uint Threshold, IReadOnlyList<MilestoneEffect> Effects, MilestoneGem Gem, string Label, MilestoneCrate Crate = null, MilestonePack Pack = null);

    /// <summary>
    /// The ONLY place the reward_claim ledger keys of the crate and pack grants are built. These keys live in the reward_claim ledger, not the quest
    /// registry; the "QuestStamp" prefix is in QuestStamps.ExcludedPrefixes, so even a stray quest row of that name could never pay a stamp.
    /// </summary>
    public static class QuestStampRewardKeys
    {
        public const string CratePrefix = "QuestStampCrate";
        public const string PackPrefix = "QuestStampPack";

        public static string Crate(uint threshold) => CratePrefix + threshold.ToString(System.Globalization.CultureInfo.InvariantCulture);

        public static string Pack(uint threshold) => PackPrefix + threshold.ToString(System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>Every crate and pack ledger key the ladder can owe, in ladder order. The keys the claim reads the account's ledger rows for.</summary>
        public static List<string> LadderKeys(IReadOnlyList<MilestoneRow> ladder)
        {
            var keys = new List<string>();

            if (ladder == null)
                return keys;

            foreach (var row in ladder)
            {
                if (row.Crate != null)
                    keys.Add(Crate(row.Threshold));

                if (row.Pack != null)
                    keys.Add(Pack(row.Threshold));
            }

            return keys;
        }

        /// <summary>
        /// The inverse of <see cref="Crate"/> / <see cref="Pack"/>: true when <paramref name="key"/> is exactly a prefix plus a canonical positive integer
        /// (no sign, no leading zero, no spaces), the only shape the builders produce. A stray or hand-typed variant is refused, so it can never name a row.
        /// </summary>
        public static bool TryParse(string key, out bool isPack, out uint threshold)
        {
            isPack = false;
            threshold = 0;

            if (string.IsNullOrEmpty(key))
                return false;

            string digits;

            if (key.StartsWith(CratePrefix, StringComparison.Ordinal))
                digits = key.Substring(CratePrefix.Length);
            else if (key.StartsWith(PackPrefix, StringComparison.Ordinal))
            {
                isPack = true;
                digits = key.Substring(PackPrefix.Length);
            }
            else
                return false;

            if (digits.Length == 0 || digits[0] == '0' || !uint.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out threshold))
            {
                isPack = false;
                threshold = 0;
                return false;
            }

            return true;
        }
    }

    /// <summary>The summed effects of every rung at or below a level. Pure function of the ladder and the level.</summary>
    public sealed record MilestoneTotals(int Mule, int Market, double BuffDuration, double PickupCap);

    /// <summary>
    /// The quest stamp milestone ladder: one data file, Content/quest-stamps/milestones.json, loaded at boot and on
    /// @questguides reload. Effects are a pure function of ladder + level (<see cref="TotalsAt"/>); nothing is granted or
    /// stored per milestone, so a retune applies to everyone at next evaluation. The level is the account HIGH-WATER mark
    /// (Player.GetAccountQuestStampHighWater), not the live total, so a lost stamp never shrinks an effect.
    ///
    /// A file that breaks any rule is rejected whole (the previous ladder stays live); <see cref="Parse"/> is pure.
    /// </summary>
    public static class QuestStampMilestones
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        public const string FolderName = "quest-stamps";
        public const string FileName = "milestones.json";

        public const string KindMule = "mule";
        public const string KindMarket = "market";
        public const string KindBuffDuration = "buffDuration";
        public const string KindPickupCap = "pickupCap";

        public static readonly IReadOnlyList<string> KnownKinds = new[] { KindMule, KindMarket, KindBuffDuration, KindPickupCap };

        public const string TierLow = "low";
        public const string TierMedium = "medium";
        public const string TierHigh = "high";

        public static readonly IReadOnlyList<string> CrateTiers = new[] { TierLow, TierMedium, TierHigh };

        /// <summary>The NPC the gems are claimed from; the player text names it.</summary>
        public const string GemNpcName = "Deed-Counter Watari Jun";

        private static IReadOnlyList<MilestoneRow> rows = Array.Empty<MilestoneRow>();
        private static readonly object reloadLock = new object();

        /// <summary>The live ladder, ascending by threshold. Empty until <see cref="Initialize"/> (or when the file is missing).</summary>
        public static IReadOnlyList<MilestoneRow> Rows => Volatile.Read(ref rows);

        /// <summary>Swaps the live ladder (also the test seam).</summary>
        public static void SetRows(IReadOnlyList<MilestoneRow> ladder) => Volatile.Write(ref rows, ladder ?? Array.Empty<MilestoneRow>());

        public static bool Enabled => PropertyManager.GetBool("quest_stamp_milestones_enabled").Item;

        // ---- totals -------------------------------------------------------------------------------------------------------

        /// <summary>Sum of every rung's effects with Threshold &lt;= level. Pure; independent of the kill switch.</summary>
        public static MilestoneTotals TotalsAt(long level) => TotalsAt(Rows, level);

        public static MilestoneTotals TotalsAt(IReadOnlyList<MilestoneRow> ladder, long level)
        {
            long mule = 0, market = 0;
            double buff = 0, pickup = 0;

            foreach (var row in ladder)
            {
                if (row.Threshold > level)
                    break;

                foreach (var e in row.Effects)
                {
                    switch (e.Kind)
                    {
                        case KindMule: mule += (long)e.Amount; break;
                        case KindMarket: market += (long)e.Amount; break;
                        case KindBuffDuration: buff += e.Amount; break;
                        case KindPickupCap: pickup += e.Amount; break;
                    }
                }
            }

            // rounded so 0.05 added six times reads 0.3, not 0.30000000000000004
            return new MilestoneTotals((int)Math.Min(mule, int.MaxValue), (int)Math.Min(market, int.MaxValue), Math.Round(buff, 6), Math.Round(pickup, 6));
        }

        /// <summary>No effects: what every consumer sees when the kill switch is off or the account has reached no rung.</summary>
        public static readonly MilestoneTotals ZeroTotals = new MilestoneTotals(0, 0, 0, 0);

        /// <summary>
        /// Applies the kill switch to a raw total: zero when quest_stamp_milestones_enabled is off, otherwise the total unchanged.
        /// Every effect consumer reads through this at READ time, so flipping the switch takes effect on the next read of the
        /// consumer (immediately for market, duration and pick-up; for the mule vault the cached ladder total is gated the same way
        /// inside EffectiveEntryCap). A zero total never reads the property, so a server that has reached no rung is untouched.
        /// </summary>
        public static MilestoneTotals Gate(MilestoneTotals raw)
            => raw == ZeroTotals ? ZeroTotals : Enabled ? raw : ZeroTotals;

        /// <summary>
        /// The account-level milestone level from a snapshot of the account's characters: the max stored high-water mark (PropertyInt64
        /// 9031), including deleted and pending-deletion characters for as long as they are readable (see
        /// Player.CarryQuestStampHighWaterOnDelete). Pure.
        /// </summary>
        public static long AccountHighWater(IEnumerable<IPlayer> characters)
            => HighWater((characters ?? Enumerable.Empty<IPlayer>()).Select(c => c.GetProperty(PropertyInt64.AccountQuestStampHighWater) ?? 0), 0);

        /// <summary>Test seam: where an account's characters come from. Production reads PlayerManager's in-memory index.</summary>
        internal static Func<uint, IEnumerable<IPlayer>> SnapshotSource = accountId => PlayerManager.GetAccountPlayersSnapshot(accountId);

        /// <summary>
        /// The RAW (kill switch not applied) totals for an account, from its characters' stored marks: what the ladder grants at the
        /// account's high-water mark. Zero for account 0 and, without reading PlayerManager at all, for an empty ladder. It deliberately
        /// does NOT short-circuit on the kill switch: the mule vault caches this raw total so that flipping the switch back on applies at
        /// the next cap read without a refresh. Reaches PlayerManager's read lock, so never call it while holding another subsystem's
        /// lock (see AccountVaultStore.RefreshCapacityBonuses).
        /// </summary>
        public static MilestoneTotals AccountTotals(uint accountId)
            => accountId == 0 || Rows.Count == 0 ? ZeroTotals : TotalsAt(AccountHighWater(SnapshotSource(accountId)));

        /// <summary>
        /// Totals with the kill switch applied (see <see cref="Gate"/>), for callers that read live (market listing cap, upgrade quote).
        /// An empty ladder or a switched-off feature returns zero BEFORE PlayerManager's snapshot is touched.
        /// </summary>
        public static MilestoneTotals ActiveAccountTotals(uint accountId)
            => Rows.Count == 0 || !Enabled ? ZeroTotals : AccountTotals(accountId);

        // ---- per-character decisions (pure, so a test can pin them without a Player) ------------------------------------------

        /// <summary>
        /// The buff duration bonus (a fraction, 0.05 = +5%) a caster gets: zero when the kill switch is off or the caster is
        /// <paramref name="suppressed"/> (PvP-templated, or the facet / arena pick-up suppression: milestone rewards follow the fork-power
        /// rule, not the retail-augmentation rule), otherwise the ladder's total.
        /// </summary>
        public static double BuffBonusFor(MilestoneTotals raw, bool enabled, bool suppressed)
            => enabled && !suppressed ? raw.BuffDuration : 0;

        /// <summary>The amount pickup_animation_speed_max is raised by for a character: zero when off or <paramref name="suppressed"/>.</summary>
        public static double PickupCapRaiseFor(MilestoneTotals raw, bool enabled, bool suppressed)
            => enabled && !suppressed ? raw.PickupCap : 0;

        /// <summary>
        /// The pickup_animation_speed_max a character is held to: the configured max raised by <see cref="PickupCapRaiseFor"/>, still inside
        /// the hard [1, 10] clamp. Unchanged (exactly the configured value) when the raise is zero.
        /// </summary>
        public static double PickupMaxFor(double configuredMax, MilestoneTotals raw, bool enabled, bool suppressed)
            => PickupSpeed.RaiseMax(configuredMax, PickupCapRaiseFor(raw, enabled, suppressed));

        /// <summary>The /pickupspeed line naming a milestone-raised cap, or null when nothing raises it for this character.</summary>
        public static string PickupCapStatusLine(double configuredMax, MilestoneTotals raw, bool enabled, bool suppressed)
            => PickupSpeed.FormatMilestoneCapLine(configuredMax, PickupCapRaiseFor(raw, enabled, suppressed));

        /// <summary>
        /// What a crossing (or login) does to account-level caches: re-derives the mule vault's cached bonus from the account's marks.
        /// Market needs nothing (EffectiveListingCap reads live). No-op for account 0 and for an account with no loaded vault store.
        /// Must be called outside any vault store lock.
        /// </summary>
        public static void RefreshAccountEffects(uint accountId) => AccountVaultManager.RefreshCapacityBonuses(accountId);

        /// <summary>The first rung strictly above level, or null at the top.</summary>
        public static MilestoneRow NextAfter(long level) => NextAfter(Rows, level);

        public static MilestoneRow NextAfter(IReadOnlyList<MilestoneRow> ladder, long level)
        {
            foreach (var row in ladder)
            {
                if (row.Threshold > level)
                    return row;
            }

            return null;
        }

        /// <summary>Rungs with before &lt; Threshold &lt;= after, ascending.</summary>
        public static List<MilestoneRow> CrossedBetween(IReadOnlyList<MilestoneRow> ladder, long before, long after)
            => ladder.Where(r => r.Threshold > before && r.Threshold <= after).ToList();

        /// <summary>The high-water rule: never below any stored value, never below the live total, never negative.</summary>
        public static long HighWater(IEnumerable<long> storedValues, long liveTotal)
        {
            var best = Math.Max(0, liveTotal);

            foreach (var v in storedValues)
            {
                if (v > best)
                    best = v;
            }

            return best;
        }

        // ---- high-water planning ------------------------------------------------------------------------------------------

        /// <summary>What one high-water raise should do. Hook = call OnQuestStampMilestoneCrossed once per Crossed row (regardless of
        /// the kill switch); SendChat = send the Advancement lines; Refreshed = silent pass (login or mid-session enable) that should
        /// call OnQuestStampMilestonesRefreshed.</summary>
        public sealed record RaisePlan(long NewStored, IReadOnlyList<MilestoneRow> Crossed, bool SendChat, bool Refreshed);

        /// <summary>
        /// The pure decision behind Player.RaiseQuestStampHighWater. <paramref name="storedAcrossAccount"/> are the stored 9031 values of
        /// EVERY character on the account including this one and including deleted or pending-deletion ones, so a deleted main's mark
        /// still counts while it is readable. before = that max; after = max(before, live). NewStored = max(ownStored, after), so the
        /// mark never decreases. A silent raise (login, mid-session enable) writes the mark and announces nothing.
        /// </summary>
        public static RaisePlan PlanRaise(IReadOnlyList<MilestoneRow> ladder, IReadOnlyList<long> storedAcrossAccount, long ownStored, long live, bool enabled, bool silent)
        {
            var before = HighWater(storedAcrossAccount, 0);
            var after = HighWater(storedAcrossAccount, live);
            var newStored = Math.Max(ownStored, after);

            if (silent)
                return new RaisePlan(newStored, Array.Empty<MilestoneRow>(), false, true);

            var crossed = CrossedBetween(ladder, before, after);
            return new RaisePlan(newStored, crossed, enabled && crossed.Count > 0, false);
        }

        /// <summary>
        /// At character deletion: the new stored value for each SURVIVING character whose stored mark is below the account's mark
        /// (the max over all characters including the deleted one, and never below <paramref name="floor"/>, the account's live
        /// distinct-stamp count), so the mark outlives the deleted character's purge.
        ///
        /// Known non-goal: deleting the account's LAST character has no survivor to carry onto, and its stamps go with it. A mark that
        /// outlives every character would need account-level storage, which this does not add.
        /// </summary>
        public static List<(uint Guid, long Mark)> CarryOver(IReadOnlyList<(uint Guid, long Stored)> characters, uint deletedGuid, long floor)
        {
            var mark = Math.Max(floor, characters.Count == 0 ? 0 : characters.Max(c => c.Stored));

            return characters.Where(c => c.Guid != deletedGuid && c.Stored < mark).Select(c => (c.Guid, mark)).ToList();
        }

        public const string UnavailableLine = "Quest stamp milestones are not available right now.";

        /// <summary>The whole /quests output for the given argument ("ladder" or none). Pure.</summary>
        public static List<string> CommandLines(IReadOnlyList<MilestoneRow> ladder, bool enabled, string arg, long own, long account, long highWater, Func<string, bool> hasClaimed, Func<string, bool> accountClaimed = null, bool claimsOpen = true)
        {
            if (enabled && ladder.Count > 0 && string.Equals(arg, "ladder", StringComparison.OrdinalIgnoreCase))
                return LadderLines(ladder, highWater);

            if (enabled && ladder.Count == 0 && string.Equals(arg, "ladder", StringComparison.OrdinalIgnoreCase))
                return new List<string> { UnavailableLine };

            return SummaryLines(ladder, enabled, own, account, highWater, hasClaimed, accountClaimed, claimsOpen);
        }

        // ---- player text --------------------------------------------------------------------------------------------------

        private static string N0(long n) => n.ToString("N0", CultureInfo.InvariantCulture);

        /// <summary>
        /// The Advancement line sent when a rung is crossed during play. "Claim it at ..." is added when the rung has something to claim: a gem always,
        /// a crate or pack only while <paramref name="claimsOpen"/> (the claim and ledger switches are on), so the line never sends a player to a
        /// Deed-Counter that would refuse.
        /// </summary>
        public static string CrossingLine(MilestoneRow row, bool claimsOpen = true)
        {
            var line = $"Quest stamp milestone {N0(row.Threshold)} reached: {DisplayLabel(row)}.";

            if (row.Gem != null || (claimsOpen && (row.Crate != null || row.Pack != null)))
                line += $" Claim it at {GemNpcName}.";

            return line;
        }

        /// <summary>The row's label plus generated crate and pack parts, comma-joined with no leading separator when the label is empty.</summary>
        public static string DisplayLabel(MilestoneRow row)
        {
            var parts = new List<string>();

            if (!string.IsNullOrWhiteSpace(row.Label))
                parts.Add(row.Label);

            if (row.Crate != null)
                parts.Add(CrateName(row.Crate.Tier));

            if (row.Pack != null)
                parts.Add("Drift Pack");

            return string.Join(", ", parts);
        }

        private static string CrateName(string tier) => tier switch
        {
            TierLow => "Low reward crate",
            TierMedium => "Medium reward crate",
            TierHigh => "High reward crate",
            _ => "Reward crate",
        };

        public const string OffLine = "Quest stamp milestones are turned off on this server.";

        /// <summary>The most characters one chat line carries (the client cuts at 255); a packed ladder line stays under it.</summary>
        public const int MaxChatLineLength = 250;

        /// <summary>
        /// The /quests chat lines. <paramref name="hasClaimed"/> says whether this character holds a gem's claim quest. Pure.
        /// Line 1 is the counts (with the high-water mark named when it differs from the account total), then, with the kill switch on, what the
        /// account has received, the next rung (or "All milestones reached.") and a pointer to the full list. With the kill switch off the
        /// Received, Next and pointer lines give way to <see cref="OffLine"/>. <paramref name="claimsOpen"/> false (the crate claim or the reward
        /// ledger is switched off) drops the "waiting" part of the crate and pack counts; the claimed counts stay.
        /// </summary>
        public static List<string> SummaryLines(IReadOnlyList<MilestoneRow> ladder, bool enabled, long own, long account, long highWater, Func<string, bool> hasClaimed, Func<string, bool> accountClaimed = null, bool claimsOpen = true)
        {
            accountClaimed ??= _ => false;

            var counts = $"Quest stamps: {N0(own)} on this character, {N0(account)} on your account";

            if (highWater != account)
                counts += $" (milestones count your best: {N0(highWater)})";

            var lines = new List<string> { counts + "." };

            if (!enabled)
            {
                lines.Add(OffLine);
                return lines;
            }

            if (ladder.Count == 0)
            {
                lines.Add(UnavailableLine);
                return lines;
            }

            var reached = ladder.Where(r => r.Threshold <= highWater).ToList();
            var gemsReached = reached.Where(r => r.Gem != null).ToList();
            var claimed = gemsReached.Count(r => hasClaimed(r.Gem.ClaimQuest));
            // "waiting" uses the gate the Deed-Counter NPC tests: the LIVE account total, not the high-water mark
            var waiting = gemsReached.Count(r => r.Threshold <= account && !hasClaimed(r.Gem.ClaimQuest));
            var totals = TotalsAt(ladder, highWater);

            var parts = new List<string>();

            if (claimed > 0 || waiting > 0)
            {
                var gems = $"{claimed} portal {(claimed == 1 ? "gem" : "gems")}";

                if (waiting > 0)
                    gems += $" ({waiting} waiting at {GemNpcName})";

                parts.Add(gems);
            }

            var cratesReached = reached.Where(r => r.Crate != null).ToList();
            var cratesClaimed = cratesReached.Count(r => accountClaimed(QuestStampRewardKeys.Crate(r.Threshold)));
            // With the claim closed (QuestStampRewardClaims.ClaimsOpen false) nothing can be collected, so nothing is advertised as waiting
            var cratesWaiting = claimsOpen ? cratesReached.Count - cratesClaimed : 0;

            if (cratesClaimed > 0 || cratesWaiting > 0)
            {
                var crates = $"{cratesClaimed} reward {(cratesClaimed == 1 ? "crate" : "crates")}";

                if (cratesWaiting > 0)
                    crates += $" ({cratesWaiting} waiting at {GemNpcName})";

                parts.Add(crates);
            }

            var packsReached = reached.Where(r => r.Pack != null).ToList();
            var packsClaimed = packsReached.Count(r => accountClaimed(QuestStampRewardKeys.Pack(r.Threshold)));
            var packsWaiting = claimsOpen ? packsReached.Count - packsClaimed : 0;

            if (packsClaimed > 0 || packsWaiting > 0)
            {
                var packs = $"{packsClaimed} Drift {(packsClaimed == 1 ? "Pack" : "Packs")}";

                if (packsWaiting > 0)
                    packs += $" ({packsWaiting} waiting)";

                parts.Add(packs);
            }

            if (totals.Mule != 0)
                parts.Add($"Mule +{N0(totals.Mule)}");

            if (totals.Market != 0)
                parts.Add($"Market listings +{N0(totals.Market)}");

            if (totals.BuffDuration != 0)
                parts.Add($"Buff duration +{(totals.BuffDuration * 100).ToString("0.##", CultureInfo.InvariantCulture)}%");

            if (totals.PickupCap != 0)
                parts.Add($"Pickup speed cap +{totals.PickupCap.ToString("0.00", CultureInfo.InvariantCulture)}");

            if (parts.Count > 0)
                lines.Add($"Received: {string.Join(", ", parts)}.");

            var next = NextAfter(ladder, highWater);

            if (next != null)
                lines.Add($"Next at {N0(next.Threshold)} ({N0(next.Threshold - highWater)} to go): {DisplayLabel(next)}.");
            else
                lines.Add("All milestones reached.");

            lines.Add("Full list: /quests ladder");

            return lines;
        }

        /// <summary>
        /// Every rung as "[x] 400 Mule capacity +100" ([ ] when not reached by the high-water mark), packed greedily into as few chat lines
        /// as fit under <see cref="MaxChatLineLength"/>, rungs separated by "; ". A single rung that alone exceeds the limit is cut to it.
        /// </summary>
        public static List<string> LadderLines(IReadOnlyList<MilestoneRow> ladder, long highWater)
        {
            var lines = new List<string>();
            var current = new System.Text.StringBuilder();

            foreach (var r in ladder)
            {
                var entry = $"[{(r.Threshold <= highWater ? "x" : " ")}] {N0(r.Threshold)} {DisplayLabel(r)}";

                if (entry.Length > MaxChatLineLength)
                    entry = entry.Substring(0, MaxChatLineLength);

                if (current.Length > 0 && current.Length + 2 + entry.Length > MaxChatLineLength)
                {
                    lines.Add(current.ToString());
                    current.Clear();
                }

                if (current.Length > 0)
                    current.Append("; ");

                current.Append(entry);
            }

            if (current.Length > 0)
                lines.Add(current.ToString());

            return lines;
        }

        // ---- web feed (kind 4) ----------------------------------------------------------------------------------------------

        private sealed record ClaimCache(IReadOnlyList<MilestoneRow> Ladder, HashSet<string> Claims);

        // Held by reference: a reference write is atomic, so a reader never pairs one ladder with another ladder's claim set.
        private static ClaimCache claimCache = new ClaimCache(null, new HashSet<string>());

        /// <summary>True when <paramref name="questName"/> is the claim quest of a gem rung of the live ladder. Any thread; one reference compare and a set lookup.</summary>
        public static bool IsGemClaimQuest(string questName)
        {
            if (string.IsNullOrEmpty(questName))
                return false;

            var ladder = Rows;
            var cache = claimCache;

            if (!ReferenceEquals(cache.Ladder, ladder))
            {
                cache = new ClaimCache(ladder, new HashSet<string>(ladder.Where(r => r.Gem != null).Select(r => r.Gem.ClaimQuest), StringComparer.OrdinalIgnoreCase));
                claimCache = cache;
            }

            return cache.Claims.Contains(questName);
        }

        /// <summary>
        /// The kind 4 Stamps view: the counts, the on/off flag and one row per rung (the first <see cref="QuestTrackerWire.MaxStampRows"/>).
        /// Reached comes from the account high-water mark; GemClaimed from <paramref name="hasClaimed"/> (this character's claim quest, the same
        /// test /quests uses); CrateClaimed and PackClaimed from <paramref name="accountClaimed"/> (the account's reward_claim ledger keys, see
        /// <see cref="QuestStampRewardKeys"/>). The row label is the JSON label only: the wire flags carry the crate tier and pack. With
        /// <paramref name="claimsOpen"/> false (the crate claim or the reward ledger is switched off) a reached, unclaimed crate or pack sends no
        /// bits, so the web ladder advertises nothing claimable; a crate/pack-only rung left with nothing to show is omitted. Pure.
        /// </summary>
        public static QuestStampsView BuildView(IReadOnlyList<MilestoneRow> ladder, bool enabled, long own, long account, long highWater, Func<string, bool> hasClaimed, Func<string, bool> accountClaimed = null, bool claimsOpen = true)
        {
            accountClaimed ??= _ => false;

            static uint U(long v) => (uint)Math.Clamp(v, 0, uint.MaxValue);

            var rows = new List<QuestStampRowView>();

            foreach (var r in ladder.Take(QuestTrackerWire.MaxStampRows))
            {
                var reached = r.Threshold <= highWater;
                var flags = reached ? QuestStampRowFlags.Reached : 0;

                if (r.Gem != null)
                {
                    flags |= QuestStampRowFlags.Gem;

                    if (hasClaimed(r.Gem.ClaimQuest))
                        flags |= QuestStampRowFlags.GemClaimed;
                }

                // A reached reward the claim cannot pay out right now (claimsOpen false) is not sent at all: the wire has no "closed" bit, and
                // a crate or pack bit on a reached, unclaimed row reads as claimable. A CLAIMED crate or pack keeps its bits (the Claimed bit
                // is never sent without its base), and a rung not yet reached is future information, not a claimable state.
                if (r.Crate != null)
                {
                    var claimed = accountClaimed(QuestStampRewardKeys.Crate(r.Threshold));

                    if (claimsOpen || !reached || claimed)
                    {
                        flags |= r.Crate.Tier switch
                        {
                            TierMedium => QuestStampRowFlags.CrateTierMedium,
                            TierHigh => QuestStampRowFlags.CrateTierHigh,
                            _ => QuestStampRowFlags.CrateTierLow,
                        };

                        if (claimed)
                            flags |= QuestStampRowFlags.CrateClaimed;
                    }
                }

                if (r.Pack != null)
                {
                    var claimed = accountClaimed(QuestStampRewardKeys.Pack(r.Threshold));

                    if (claimsOpen || !reached || claimed)
                    {
                        flags |= QuestStampRowFlags.Pack;

                        if (claimed)
                            flags |= QuestStampRowFlags.PackClaimed;
                    }
                }

                // a crate/pack-only rung has an empty label (the client builds its text from the flags): with its flags withheld nothing is left to show
                if (string.IsNullOrWhiteSpace(r.Label) && (flags & (QuestStampRowFlags.Gem | QuestStampRowFlags.CrateTierMask | QuestStampRowFlags.Pack)) == 0)
                    continue;

                rows.Add(new QuestStampRowView(r.Threshold, flags, r.Label ?? ""));
            }

            return new QuestStampsView(U(own), U(account), U(highWater), enabled, rows);
        }

        // ---- load ---------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Parses and validates one file's text. Returns null rows plus every error when any rule is broken. Rules: a JSON array
        /// of rows; threshold a positive integer, strictly ascending; label a string (non-empty when the row has effects or a gem); effects (may be empty) with a known kind
        /// and a positive amount, mule and market amounts whole numbers; gem (optional) with a non-empty claimQuest and a
        /// positive wcid; crate (optional) with a tier of low, medium or high, a non-empty profile and a positive wcid; pack (optional) with a positive wcid; every
        /// row must grant at least one effect, gem, crate or pack. Comments and trailing commas are accepted.
        /// </summary>
        public static IReadOnlyList<MilestoneRow> Parse(string json, out List<string> errors)
        {
            errors = new List<string>();
            var result = new List<MilestoneRow>();

            JsonDocument doc;

            try
            {
                doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            }
            catch (JsonException ex)
            {
                errors.Add($"milestones: not valid JSON ({ex.Message})");
                return null;
            }

            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    errors.Add("milestones: the root must be an array of rows");
                    return null;
                }

                long previous = 0;
                var index = 0;

                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    var where = $"row {index}";
                    index++;

                    if (el.ValueKind != JsonValueKind.Object)
                    {
                        errors.Add($"{where}: must be an object");
                        continue;
                    }

                    long threshold = 0;

                    if (!el.TryGetProperty("threshold", out var t) || t.ValueKind != JsonValueKind.Number || !t.TryGetInt64(out threshold) || threshold <= 0 || threshold > uint.MaxValue)
                        errors.Add($"{where}: threshold must be a positive whole number");
                    else
                    {
                        where = $"row {index - 1} (threshold {threshold})";

                        if (threshold <= previous)
                            errors.Add($"{where}: thresholds must be strictly ascending (previous was {previous})");

                        previous = threshold;
                    }

                    string label = null;
                    var labelPresent = el.TryGetProperty("label", out var l);
                    var labelBad = labelPresent && l.ValueKind != JsonValueKind.String;

                    if (labelPresent && !labelBad)
                        label = l.GetString();

                    if (labelBad)
                        errors.Add($"{where}: label must be a string");

                    var effects = new List<MilestoneEffect>();

                    if (el.TryGetProperty("effects", out var es))
                    {
                        if (es.ValueKind != JsonValueKind.Array)
                            errors.Add($"{where}: effects must be an array");
                        else
                        {
                            foreach (var e in es.EnumerateArray())
                            {
                                string kind = null;
                                double amount = 0;

                                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("kind", out var k) || k.ValueKind != JsonValueKind.String || !KnownKinds.Contains(kind = k.GetString()))
                                {
                                    errors.Add($"{where}: effect kind must be one of {string.Join(", ", KnownKinds)}");
                                    continue;
                                }

                                if (!e.TryGetProperty("amount", out var a) || a.ValueKind != JsonValueKind.Number || !a.TryGetDouble(out amount) || !(amount > 0))
                                {
                                    errors.Add($"{where}: effect {kind} amount must be a positive number");
                                    continue;
                                }

                                if ((kind == KindMule || kind == KindMarket) && amount != Math.Floor(amount))
                                {
                                    errors.Add($"{where}: effect {kind} amount must be a whole number");
                                    continue;
                                }

                                effects.Add(new MilestoneEffect(kind, amount));
                            }
                        }
                    }

                    MilestoneGem gem = null;

                    if (el.TryGetProperty("gem", out var g) && g.ValueKind != JsonValueKind.Null)
                    {
                        string claim = null;
                        long wcid = 0;

                        if (g.ValueKind != JsonValueKind.Object
                            || !g.TryGetProperty("claimQuest", out var cq) || cq.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(claim = cq.GetString())
                            || !g.TryGetProperty("wcid", out var w) || w.ValueKind != JsonValueKind.Number || !w.TryGetInt64(out wcid) || wcid <= 0 || wcid > uint.MaxValue)
                            errors.Add($"{where}: gem needs a claimQuest string and a positive wcid");
                        else
                            gem = new MilestoneGem(claim, (uint)wcid);
                    }

                    MilestoneCrate crate = null;

                    if (el.TryGetProperty("crate", out var c) && c.ValueKind != JsonValueKind.Null)
                    {
                        string tier = null, profile = null;
                        long cwcid = 0;

                        if (c.ValueKind != JsonValueKind.Object
                            || !c.TryGetProperty("tier", out var ct) || ct.ValueKind != JsonValueKind.String || !CrateTiers.Contains(tier = ct.GetString())
                            || !c.TryGetProperty("profile", out var cp) || cp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(profile = cp.GetString())
                            || !c.TryGetProperty("wcid", out var cw) || cw.ValueKind != JsonValueKind.Number || !cw.TryGetInt64(out cwcid) || cwcid <= 0 || cwcid > uint.MaxValue)
                            errors.Add($"{where}: crate needs a tier ({string.Join(", ", CrateTiers)}), a non-empty profile and a positive wcid");
                        else
                            crate = new MilestoneCrate(tier, profile, (uint)cwcid);
                    }

                    MilestonePack pack = null;

                    if (el.TryGetProperty("pack", out var pk) && pk.ValueKind != JsonValueKind.Null)
                    {
                        long pwcid = 0;

                        if (pk.ValueKind != JsonValueKind.Object
                            || !pk.TryGetProperty("wcid", out var pw) || pw.ValueKind != JsonValueKind.Number || !pw.TryGetInt64(out pwcid) || pwcid <= 0 || pwcid > uint.MaxValue)
                            errors.Add($"{where}: pack needs a positive wcid");
                        else
                            pack = new MilestonePack((uint)pwcid);
                    }

                    if (effects.Count == 0 && gem == null && crate == null && pack == null)
                        errors.Add($"{where}: a row must grant at least one effect, a gem, a crate or a pack");

                    if (!labelBad && (effects.Count > 0 || gem != null) && string.IsNullOrWhiteSpace(label))
                        errors.Add($"{where}: label must be a non-empty string");

                    if (errors.Count == 0)
                        result.Add(new MilestoneRow((uint)threshold, effects, gem, label ?? "", crate, pack));
                }
            }

            if (errors.Count == 0 && result.Count == 0)
                errors.Add("milestones: the ladder has no rows");

            return errors.Count == 0 ? result : null;
        }

        /// <summary>Reads one folder's milestones.json. Null rows with errors when the file is missing or invalid.</summary>
        public static IReadOnlyList<MilestoneRow> Load(string folder, out List<string> errors)
        {
            var path = Path.Combine(folder, FileName);

            if (!File.Exists(path))
            {
                errors = new List<string> { $"milestones: {path} not found" };
                return null;
            }

            return Parse(File.ReadAllText(path), out errors);
        }

        /// <summary>Resolves Content/quest-stamps (content_folder, then the exe folder). Null rows when nothing valid was found.</summary>
        public static IReadOnlyList<MilestoneRow> LoadFromServerConfig(out string folder, out List<string> errors)
        {
            folder = null;

            try
            {
                var contentFolder = PropertyManager.GetString("content_folder").Item;
                var exeFolder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                folder = WorldEventAxisStore.ResolveFolder(null, contentFolder, exeFolder, new[] { FolderName }, Directory.Exists, out _);

                if (folder == null)
                {
                    errors = new List<string> { "milestones: no quest-stamps folder found" };
                    return null;
                }

                return Load(folder, out errors);
            }
            catch (Exception ex)
            {
                errors = new List<string> { $"milestones: load threw ({ex.Message})" };
                return null;
            }
        }

        /// <summary>Startup, next to QuestGuideCatalog.Initialize. Never throws.</summary>
        public static void Initialize() => Reload(out _);

        /// <summary>
        /// Re-reads the ladder. A valid file replaces the live ladder atomically; an invalid or missing one is logged and the
        /// previous ladder stays live. Returns the live row count. Never throws.
        /// </summary>
        public static int Reload(out List<string> errors)
        {
            int count;

            lock (reloadLock)
            {
                var fresh = LoadFromServerConfig(out var folder, out errors);

                if (fresh == null)
                {
                    foreach (var e in errors)
                        log.Warn($"[QUESTSTAMPS] {e}");

                    return Rows.Count;
                }

                SetRows(fresh);
                log.Info($"[QUESTSTAMPS] loaded {fresh.Count} milestone row(s) from {folder}");
                count = fresh.Count;
            }

            // Outside reloadLock: re-derive every loaded vault's cached mule bonus from the new ladder, so the /mule upgrade quote (read live)
            // and the enforced cap (read from the store's cache) never disagree. Market, duration and pick-up read live or by ladder instance.
            AccountVaultManager.RefreshAllCapacityBonuses();

            return count;
        }
    }
}
