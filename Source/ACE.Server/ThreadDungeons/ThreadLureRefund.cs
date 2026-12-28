using System;
using System.Collections.Generic;
using System.Reflection;

using log4net;

using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.ThreadDungeons
{
    /// <summary>
    /// The Lure refund guarantee (owner requirement 2026-11-28): a paid Lure either produces a placed encounter or its
    /// price is credited at once to the owner's BANKED Promissory Notes. A bank credit cannot fail on pack space or on
    /// item creation, which is why it replaces every item-return fallback.
    ///
    /// Two callers: ThreadEncounterPass.LureLost (every post-start loss, after the first-transition guard
    /// ThreadDungeonRun.MarkLureLost) and ThreadDungeonGemHandler.ApplyLureReturn (a kill-switch return whose item the pack
    /// refused or that could not be created). Each Lure is refunded at most once: <see cref="ThreadDungeonRun.TryClaimLureRefund"/>
    /// is a second, run-level latch over both.
    ///
    /// Threading: an online owner's bank property changes only on that owner's own action queue
    /// (ThreadLureReturn.EnqueueOnOwner). An offline owner is credited through the bank's existing offline path
    /// (Player.CreditBankedPromissoryNotesOffline, the same OfflinePlayer write, offline lock and save that /bank transfer
    /// uses for an offline recipient). Never throws.
    /// </summary>
    public static class ThreadLureRefund
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>
        /// Each Lure weenie's price in Promissory Notes: its Value (int 19), 2 for Wayward, 4 typed, 8 Taut. The one table
        /// keyed by wcid; LureRefundPriceTests pins it against Content/sql/weenies/10087* and the attunement.json lure rows.
        /// </summary>
        internal static readonly IReadOnlyDictionary<uint, int> Prices = new Dictionary<uint, int>
        {
            { 1008700, 2 }, // Lure of the Wayward Path
            { 1008701, 4 }, // Lure of the Wayfarer's Shrine
            { 1008702, 4 }, // Lure of the Elemental Pillar
            { 1008703, 4 }, // Lure of the Skyward Trial
            { 1008704, 4 }, // Lure of the Craftwork Golem
            { 1008705, 4 }, // Lure of the Gambler's Cache
            { 1008706, 8 }, // Taut Lure of the Wayfarer's Shrine
            { 1008707, 8 }, // Taut Lure of the Elemental Pillar
            { 1008708, 8 }, // Taut Lure of the Skyward Trial
            { 1008709, 8 }, // Taut Lure of the Craftwork Golem
            { 1008710, 8 }, // Taut Lure of the Gambler's Cache
        };

        /// <summary>The Lure's price in notes, or null for a wcid that is not a Lure.</summary>
        internal static int? PriceOf(uint wcid) => Prices.TryGetValue(wcid, out var notes) ? notes : (int?)null;

        /// <summary>
        /// Test seam: the online credit, run on the owner's own action queue. Production is
        /// Player.CreditBankedPromissoryNotes.
        /// </summary>
        internal static Action<Player, long> CreditOnline = (owner, notes) => owner.CreditBankedPromissoryNotes(notes);

        /// <summary>
        /// Test seam: the offline credit by character guid. False when no offline record exists (the character is online
        /// again, or unknown). Production resolves PlayerManager.GetOfflinePlayer and calls
        /// Player.CreditBankedPromissoryNotesOffline.
        /// </summary>
        internal static Func<uint, long, bool> CreditOffline = ProductionCreditOffline;

        private static bool ProductionCreditOffline(uint guid, long notes)
        {
            var offline = PlayerManager.GetOfflinePlayer(guid);

            if (offline == null)
                return false;

            Player.CreditBankedPromissoryNotesOffline(offline, notes);
            return true;
        }

        /// <summary>
        /// Refunds <paramref name="lure"/>'s price to the run owner's banked notes, once per run. Returns the notes
        /// credited (or queued onto the online owner's action queue), or null when nothing was refunded: no run or Lure,
        /// a wcid with no price, a refund already made, or a credit that found no character at all (logged as an Error
        /// naming the owner, wcid and notes for an admin reissue).
        /// </summary>
        public static int? Refund(ThreadDungeonRun run, LureTag lure, string why)
        {
            if (run == null || lure == null)
                return null;

            var who = $"{run.OwnerName} (0x{run.OwnerGuid:X8})";
            var price = PriceOf(lure.Wcid);

            if (price == null)
            {
                log.Error($"[DYNDUNGEON] {run} Lure wcid {lure.Wcid} for {who} has no refund price; nothing credited ({why})");
                return null;
            }

            var notes = price.Value;

            if (!run.TryClaimLureRefund(notes, why))
                return null;

            // Registered BEFORE the online lookup, so an owner who goes offline at any point after it is drained by
            // OnOwnerWentOffline: either the queued action or the offline drain claims it, never both, never neither.
            var pending = new PendingCredit(run, run.OwnerGuid, notes, lure.Wcid, $"{run} ({why})");
            Pending[pending.Id] = pending;

            try
            {
                // Online: on the owner's own queue. Offline: the bank's offline path. A character switching from offline to
                // online between the two lookups is in neither map for an instant, so the online lookup runs once more.
                if (ThreadLureReturn.EnqueueOnOwner(run, owner => CreditOnOwner(pending, owner, who)))
                {
                    log.Info($"[DYNDUNGEON] {run} Lure refund: {notes} Promissory Notes for wcid {lure.Wcid} queued to {who}'s bank on their action queue ({why})");
                    return notes;
                }

                if (pending.TryClaim())
                {
                    if (CreditOffline(run.OwnerGuid, notes))
                    {
                        log.Info($"[DYNDUNGEON] {run} Lure refund: {notes} Promissory Notes for wcid {lure.Wcid} credited to offline {who}'s bank ({why})");
                        return notes;
                    }

                    pending.Unclaim();
                }
                else
                    return notes; // an offline drain already credited it

                if (ThreadLureReturn.EnqueueOnOwner(run, owner => CreditOnOwner(pending, owner, who)))
                {
                    log.Info($"[DYNDUNGEON] {run} Lure refund: {notes} Promissory Notes for wcid {lure.Wcid} queued to {who}'s bank on their action queue ({why})");
                    return notes;
                }

                if (!pending.TryClaim())
                    return notes;

                log.Error($"[DYNDUNGEON] {run} Lure refund FAILED: no online or offline record for {who}; reissue {notes} Promissory Notes for wcid {lure.Wcid} by hand ({why})");
            }
            catch (Exception ex)
            {
                if (!pending.TryClaim())
                    return notes;

                log.Error($"[DYNDUNGEON] {run} Lure refund FAILED for {who}: the credit threw; reissue {notes} Promissory Notes for wcid {lure.Wcid} by hand ({why})", ex);
            }

            run.MarkLureRefundFailed();
            return null;
        }

        /// <summary>The queued half of <see cref="Refund"/>: runs on the owner's own action queue. Never throws.</summary>
        private static void CreditOnOwner(PendingCredit pending, Player owner, string who)
        {
            // An offline drain that ran first (the owner logged off before this action ran) has already credited it.
            if (!pending.TryClaim())
                return;

            // The online credit throws only BEFORE its balance write (Player.CreditBankedPromissoryNotes guards its save and
            // coin refresh), so a second attempt can never double-pay. Then the offline path (the owner may have just
            // logged off). Only when every route fails is the record marked refund-failed.
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    CreditOnline(owner, pending.Notes);
                    log.Info($"[DYNDUNGEON] Lure refund: {pending.Notes} Promissory Notes for wcid {pending.Wcid} credited to {who}'s bank {pending.Context}");
                    return;
                }
                catch (Exception ex)
                {
                    log.Warn($"[DYNDUNGEON] Lure refund: the online credit of {pending.Notes} Promissory Notes to {who} threw (attempt {attempt}) {pending.Context}", ex);
                }
            }

            try
            {
                if (CreditOffline(pending.Guid, pending.Notes))
                {
                    log.Info($"[DYNDUNGEON] Lure refund: {pending.Notes} Promissory Notes for wcid {pending.Wcid} credited to {who}'s bank through the offline path {pending.Context}");
                    return;
                }
            }
            catch (Exception ex)
            {
                log.Warn($"[DYNDUNGEON] Lure refund: the offline fallback for {who} threw {pending.Context}", ex);
            }

            pending.Run?.MarkLureRefundFailed();
            log.Error($"[DYNDUNGEON] Lure refund FAILED on {who}'s action queue: every credit route failed; reissue {pending.Notes} Promissory Notes for wcid {pending.Wcid} by hand {pending.Context}");
        }

        // ---- the pending-credit registry (owner requirement: a queued refund must never be droppable) ----------------

        /// <summary>
        /// A refund registered for an owner and not yet credited. Exactly one claimant wins <see cref="TryClaim"/>: the
        /// queued action on the online owner's queue, the offline path in <see cref="Refund"/>, or the logout drain
        /// <see cref="OnOwnerWentOffline"/>. A Player's action queue is discarded when it leaves the world, so without the
        /// drain a queued credit could be lost at logout.
        /// </summary>
        internal sealed class PendingCredit
        {
            private static long nextId;
            private int claimed;

            public PendingCredit(ThreadDungeonRun run, uint guid, int notes, uint wcid, string context)
            {
                Run = run;
                Id = System.Threading.Interlocked.Increment(ref nextId);
                Guid = guid;
                Notes = notes;
                Wcid = wcid;
                Context = context;
            }

            /// <summary>The run whose Lure record shows this refund (marked failed if no path can pay it).</summary>
            public ThreadDungeonRun Run { get; }

            public long Id { get; }
            public uint Guid { get; }
            public int Notes { get; }
            public uint Wcid { get; }
            public string Context { get; }

            /// <summary>True for exactly one caller; the winner owns the credit, and the entry leaves the registry.</summary>
            public bool TryClaim()
            {
                if (System.Threading.Interlocked.CompareExchange(ref claimed, 1, 0) != 0)
                    return false;

                Pending.TryRemove(Id, out _);
                return true;
            }

            /// <summary>Test seam: runs inside <see cref="Unclaim"/>, between the reset and the re-registration. Null in production.</summary>
            internal static Action<PendingCredit> UnclaimGap;

            /// <summary>Gives a claim back (the offline path found no offline record); the entry is registered again.</summary>
            public void Unclaim()
            {
                // Claimable first, then visible: a drain that sees the entry can always claim it. A claimer that won in
                // between removed nothing (the entry was not yet back), so take the entry out again: no stale entry stays.
                System.Threading.Volatile.Write(ref claimed, 0);
                UnclaimGap?.Invoke(this);
                Pending[Id] = this;

                if (System.Threading.Volatile.Read(ref claimed) != 0)
                    Pending.TryRemove(Id, out _);
            }
        }

        internal static readonly System.Collections.Concurrent.ConcurrentDictionary<long, PendingCredit> Pending = new System.Collections.Concurrent.ConcurrentDictionary<long, PendingCredit>();

        /// <summary>
        /// Called by PlayerManager.SwitchPlayerFromOnlineToOffline once a character is offline (every logout, including
        /// the forced-logoff replay): credits every refund still pending for it through the offline bank path, so a
        /// queued action discarded with the Player's queue loses nothing. Returns how many it credited. Never throws.
        /// </summary>
        public static int OnOwnerWentOffline(uint guid)
        {
            var credited = 0;

            foreach (var pending in Pending.Values)
            {
                if (pending.Guid != guid || !pending.TryClaim())
                    continue;

                try
                {
                    if (CreditOffline(guid, pending.Notes))
                    {
                        credited++;
                        log.Info($"[DYNDUNGEON] Lure refund: {pending.Notes} Promissory Notes for wcid {pending.Wcid} credited to 0x{guid:X8}'s bank at logout {pending.Context}");
                    }
                    else
                    {
                        // No offline record (a failed offline switch): leave it pending for the queued action or a later drain.
                        pending.Unclaim();
                        log.Error($"[DYNDUNGEON] Lure refund NOT PAID at logout: no offline record for {pending.Run?.OwnerName} (0x{guid:X8}); {pending.Notes} Promissory Notes for wcid {pending.Wcid} stay pending, reissue by hand if they never land {pending.Context}");
                    }
                }
                catch (Exception ex)
                {
                    pending.Unclaim();
                    log.Error($"[DYNDUNGEON] Lure refund NOT PAID at logout: the credit for {pending.Run?.OwnerName} (0x{guid:X8}) threw; {pending.Notes} Promissory Notes for wcid {pending.Wcid} stay pending, reissue by hand if they never land {pending.Context}", ex);
                }
            }

            return credited;
        }
    }
}
