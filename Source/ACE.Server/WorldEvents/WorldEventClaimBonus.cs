using System;
using System.Collections.Generic;
using System.Globalization;

using ACE.Server.Entity;
using ACE.Server.WorldObjects;

namespace ACE.Server.WorldEvents
{
    /// <summary>
    /// The Weave Cache claim bonus of any crate-paid claim (success or consolation, never coal): experience on the Drift claim curve (plus luminance of a small fraction of the XP credited, as the Drift claims pay) and legendary key uses,
    /// both prorated by the claimant's presence fraction (max 100%). They replace the corpses trash no longer leaves
    /// (world_events_trash_corpses_enabled). Pure rules here; WorldEventCacheHandler wires them into the claim and is the
    /// only caller. Nothing in this class reads a setting or touches a player, so every rule is unit-testable.
    /// </summary>
    public static class WorldEventClaimBonus
    {
        // Its own logger on purpose: touching a static of Player would run Player's static constructor, which reads the world database.
        private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>The Drift Summoning/Curator claim rows' anchor level.</summary>
        public const long DefaultAnchorLevel = 300;

        /// <summary>The Drift Summoning/Curator claim rows' per-level growth above the anchor.</summary>
        public const double DefaultGrowth = 1.008307;

        /// <summary>The Drift Summoning/Curator claim rows' luminance companion: 0.02 percent of the XP actually credited.</summary>
        public const double DefaultLuminanceFraction = 0.0002;

        /// <summary><paramref name="configured"/> as the luminance fraction passed to the grant: NaN, infinity and values at or below 0 read as 0 (no luminance); above 1 reads as 1.</summary>
        public static double ClampLuminanceFraction(double configured)
        {
            if (!double.IsFinite(configured) || configured <= 0)
                return 0;

            return configured >= 1 ? 1 : configured;
        }

        /// <summary>The most key uses a claim pays (2 durable keys) at 100% presence.</summary>
        public const long DefaultKeyUses = 20;

        /// <summary>
        /// Hard ceiling on world_events_claim_key_uses, applied where the handler reads it: keys are not stackable, so an unbounded
        /// setting (a typo of 1000) would create hundreds of items under the claim lock.
        /// </summary>
        public const long MaxKeyUsesCeiling = 200;

        /// <summary><paramref name="configured"/> limited to <see cref="MaxKeyUsesCeiling"/>; 0 and negative values pass through (they disable).</summary>
        public static long ClampKeyMax(long configured) => Math.Min(configured, MaxKeyUsesCeiling);

        /// <summary>Presence fraction clamped to [0, 1]; NaN reads as 0.</summary>
        public static double ClampParticipation(double fraction)
        {
            if (double.IsNaN(fraction) || fraction <= 0)
                return 0;

            return fraction >= 1 ? 1 : fraction;
        }

        /// <summary>
        /// The claim XP before xp_modifier and quest_xp_modifier: the Drift curve for <paramref name="level"/> (uncapped, so max 0),
        /// times the clamped participation. The same formula Player.GrantDecayingLevelXp pays with, so the two cannot drift.
        /// </summary>
        public static long XpAmount(IReadOnlyList<ulong> totals, int level, long anchorLevel, double growth, double participation)
        {
            if (anchorLevel < 1 || anchorLevel > int.MaxValue)
                return 0;

            return EnlightenmentXpCurve.ProratedDecayingLevelXp(totals, level, (int)anchorLevel, growth, 0, ClampParticipation(participation));
        }

        /// <summary>
        /// Key uses for a claim: <paramref name="maxUses"/> x participation rounded half up, at least 1 for any participation
        /// above 0, never more than <paramref name="maxUses"/>; 0 when the participation is 0 or the setting is 0 or less.
        /// Decimal arithmetic, so an exact half (0.025 x 20 = 0.5) rounds up instead of depending on a binary double.
        /// </summary>
        public static long KeyUses(double participation, long maxUses)
        {
            var p = ClampParticipation(participation);

            if (maxUses <= 0 || p <= 0)
                return 0;

            var scaled = (long)Math.Floor((decimal)p * maxUses + 0.5m);

            return Math.Min(maxUses, Math.Max(1, scaled));
        }

        /// <summary>The number of key items <paramref name="uses"/> creates (durable + aged), i.e. the pack slots it needs.</summary>
        public static int KeyItemCount(long uses)
        {
            var (durable, aged) = Player.PlanLegendaryKeyWithdrawal(uses);

            return (int)Math.Min(int.MaxValue, durable + aged);
        }

        /// <summary>
        /// Whether a claim pays the XP: any outcome crate pays it (success or the consolation crate of a failed event, owner ruling
        /// 2026-12-09), but a claimant DECIDED coal (zero presence, or a policy threshold) never does, and neither does one whose
        /// coal fell back to the crate (the decision, not the payment, is what is passed, so the fallback is covered).
        /// </summary>
        public static bool Pays(bool coalDecided) => !coalDecided;

        /// <summary>
        /// Whether a claim pays the key uses: <see cref="Pays"/>, and only when the run latched trash corpses OFF. The keys stand in
        /// for the corpses trash no longer leaves, so a run whose trash kept its corpses (world_events_trash_corpses_enabled true)
        /// pays none. The XP is independent of the corpse latch.
        /// </summary>
        public static bool PaysKeys(bool coalDecided, bool trashCorpseless) => Pays(coalDecided) && trashCorpseless;

        /// <summary>"a", "a and b", or "a, b and c": the claim message's list of what was paid.</summary>
        private static string JoinParts(List<string> parts)
            => parts.Count > 2 ? string.Join(", ", parts.GetRange(0, parts.Count - 1)) + " and " + parts[parts.Count - 1] : string.Join(" and ", parts);

        /// <summary>
        /// The one-line claim message, or null when nothing was paid. <paramref name="keysBanked"/> of the <paramref name="keyUses"/>
        /// reached the bank because the pack could not take them.
        /// </summary>
        public static string Message(double participation, long xp, long keyUses, long keysBanked, long luminance = 0)
        {
            if (xp <= 0 && keyUses <= 0 && luminance <= 0)
                return null;

            var parts = new List<string>();

            if (xp > 0)
                parts.Add($"{xp.ToString("N0", CultureInfo.InvariantCulture)} experience");

            if (luminance > 0)
                parts.Add($"{luminance.ToString("N0", CultureInfo.InvariantCulture)} luminance");

            if (keyUses > 0)
                parts.Add($"{keyUses.ToString("N0", CultureInfo.InvariantCulture)} legendary key use{(keyUses == 1 ? "" : "s")}");

            var text = $"You participated for {WorldEventClaimRules.PresencePercent(participation)}% of the event: {JoinParts(parts)}.";

            if (keysBanked > 0)
                text += $" {keysBanked.ToString("N0", CultureInfo.InvariantCulture)} of those key uses went to your legendary key bank because your pack was full.";

            return text;
        }

        /// <summary>
        /// The delivery behind Player.GiveLegendaryKeyUses, with the creator and the bank credit injected so the accounting is
        /// testable. Durables first (see Player.CreateLegendaryKeys). What was created is counted AS IT IS CREATED, so a
        /// creator that throws part way leaves the keys already made counted as delivered and only the remainder is banked; the
        /// throw is logged, not rethrown, because the claim is already marked and the remainder must still be banked.
        /// Returns the uses delivered as keys, the uses banked, and the created key counts.
        /// </summary>
        public static (long Given, long Banked, long Durable, long Aged) DeliverKeys(long uses, Func<uint, bool> tryCreate, Action<long> bank)
        {
            if (uses <= 0)
                return (0, 0, 0, 0);

            long durable = 0, aged = 0;

            try
            {
                Player.CreateLegendaryKeys(uses, wcid =>
                {
                    var made = tryCreate(wcid);

                    if (made)
                    {
                        if (wcid == BankLegendaryKeyTable.DurableWcid)
                            durable++;
                        else
                            aged++;
                    }

                    return made;
                });
            }
            catch (Exception ex)
            {
                Log.Error($"[WORLDEVENT] legendary key delivery threw after {durable} durable and {aged} aged key(s) of {uses} use(s); the rest is banked", ex);
            }

            var given = durable * BankLegendaryKeyTable.DurableUses + aged;
            var shortfall = Math.Max(0, uses - given);

            if (shortfall > 0)
                bank(shortfall);

            return (given, shortfall, durable, aged);
        }

        /// <summary>The claim log suffix, appended AFTER every existing suffix so the result= and payout= grammar is untouched.</summary>
        public static string LogSuffix(long xp, long keyUses) => $" xp={xp.ToString(CultureInfo.InvariantCulture)} keys={keyUses.ToString(CultureInfo.InvariantCulture)}";
    }
}
