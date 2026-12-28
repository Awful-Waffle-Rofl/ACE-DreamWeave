namespace ACE.Server.ThreadDungeons
{
    /// <summary>
    /// A locked snapshot of the run's Lure (ThreadDungeonRun.LureRecord). <see cref="Outcome"/> is one of
    /// "pending", "placed", "converted", "fellback", "lost" or "returned". <see cref="Row"/> is the id of the row the
    /// Lure slot planned or placed (null before planning, for a returned Lure, and for a Lost plan).
    /// </summary>
    public sealed class ThreadLureRecord
    {
        public const string Pending = "pending";
        public const string PlacedOutcome = "placed";
        public const string Converted = "converted";
        public const string FellBack = "fellback";
        public const string Lost = "lost";
        public const string Returned = "returned";

        public ThreadLureRecord(string outcome, string row, string why, int prizeRollsPaid, bool placed, int? refundedNotes = null)
        {
            RefundedNotes = refundedNotes;
            Outcome = outcome;
            Row = row;
            Why = why;
            PrizeRollsPaid = prizeRollsPaid;
            Placed = placed;
        }

        public string Outcome { get; }

        public string Row { get; }

        public string Why { get; }

        /// <summary>
        /// Prize rolls paid by the Lure slot's instance and by the encounters its Taut upgrade made Taut, base rolls
        /// included (ThreadDungeonRun.AddLurePrizes).
        /// </summary>
        public int PrizeRollsPaid { get; }

        /// <summary>Did the Lure slot's instance place? A converted or fellback Lure keeps its Outcome once placed.</summary>
        public bool Placed { get; }

        /// <summary>
        /// Promissory Notes refunded to the owner's bank for this Lure (ThreadLureRefund), or null when none was: a placed
        /// Lure, a returned Lure whose item reached the pack, or a refund that found no character to credit.
        /// </summary>
        public int? RefundedNotes { get; }
    }

    /// <summary>
    /// Encounter Lures on the run (Docs/Threads/ENCOUNTER-LURES-DESIGN.md section 5.3). TryStart stamps either
    /// <see cref="Lure"/> (honoured) or <see cref="LureReturned"/> (refused by a kill switch; the item goes back to the
    /// creator through the start's success tail, or its price to their bank) in its object initializer. The record's
    /// mutable half lives under stateLock; every transition into "lost" is first-transition-only, so a Lure is reported
    /// lost, and refunded, at most once.
    /// </summary>
    public sealed partial class ThreadDungeonRun
    {
        /// <summary>The honoured Lure (the creator's, for a group run). Null when unlured or refused.</summary>
        public LureTag Lure { get; internal set; }

        /// <summary>The refused Lure whose ITEM (or its price, in banked notes) goes back to the creator. Null when unlured or honoured.</summary>
        public LureTag LureReturned { get; internal set; }

        /// <summary>The line the creator hears when <see cref="LureReturned"/> comes back.</summary>
        public string LureReturnLine { get; internal set; }

        /// <summary>Why TryStart refused <see cref="LureReturned"/> (ThreadEncounterLure.Admit's admin reason).</summary>
        public string LureReturnReason { get; internal set; }

        private string lureOutcome;
        private string lureRow;
        private string lurePlannedKind;
        private string lureUpgradedKind;
        private string lureWhy;
        private int lurePrizeRolls;
        private bool lurePlaced;
        private int lureSlot = -1;
        private int? lureRefundedNotes;
        private bool lureRefundClaimed;

        /// <summary>
        /// Claims the run's one Lure refund (ThreadLureRefund.Refund) and records <paramref name="notes"/> on the record.
        /// True exactly once per run, whichever path asks first (a loss after start, or a kill-switch return the pack or
        /// the item factory refused): a second path, or a race between two, gets false and credits nothing.
        /// <paramref name="why"/> is appended to the record's Why for a returned Lure (a lost Lure already carries its
        /// loss reason).
        /// </summary>
        internal bool TryClaimLureRefund(int notes, string why)
        {
            lock (stateLock)
            {
                if (lureRefundClaimed || (Lure == null && LureReturned == null))
                    return false;

                lureRefundClaimed = true;
                lureRefundedNotes = notes;

                if (Lure == null && !string.IsNullOrEmpty(why))
                    lureWhy = (LureReturnReason ?? "refused at start") + "; " + why;

                return true;
            }
        }

        /// <summary>
        /// Is <paramref name="slot"/> the Lure slot of a Lure already lost or refunded? PlaceOne then places nothing there:
        /// the player already has the notes back, so the encounter would be paid twice. Never true for an admin pick
        /// (slot -1) or a random slot.
        /// </summary>
        internal bool IsRefundedLureSlot(int slot)
        {
            lock (stateLock)
                return Lure != null && lureSlot >= 0 && slot == lureSlot && (lureOutcome == ThreadLureRecord.Lost || lureRefundClaimed);
        }

        /// <summary>The claimed refund found no character to credit (logged as an Error for a reissue): the record shows none.</summary>
        internal void MarkLureRefundFailed()
        {
            lock (stateLock)
            {
                lureRefundedNotes = null;
                lureWhy = (lureWhy == null ? "" : lureWhy + "; ") + "refund failed";
            }
        }

        /// <summary>The forced Lure slot's index once planned (ThreadEncounterPicker.LureSlotIndex), else -1.</summary>
        internal int LureSlot
        {
            get { lock (stateLock) return lureSlot; }
            set { lock (stateLock) lureSlot = value; }
        }

        /// <summary>A locked snapshot of the Lure's state, or null for an unlured run.</summary>
        public ThreadLureRecord LureRecord
        {
            get
            {
                lock (stateLock)
                {
                    if (Lure == null && LureReturned == null)
                        return null;

                    var outcome = lureOutcome ?? (Lure == null ? ThreadLureRecord.Returned : ThreadLureRecord.Pending);
                    var why = lureWhy ?? (Lure == null ? LureReturnReason ?? "refused at start" : null);
                    return new ThreadLureRecord(outcome, lureRow, why, lurePrizeRolls, lurePlaced, lureRefundedNotes);
                }
            }
        }

        private bool LureTerminalLocked()
            => Lure == null || lureOutcome == ThreadLureRecord.Lost || lureOutcome == ThreadLureRecord.Returned;

        /// <summary>
        /// Records the plan's resolution of the Lure slot. True only when it wrote (the Lure was still open): the caller
        /// tells the owner only then. A Lost plan goes through <see cref="MarkLureLost"/> and answers its result.
        /// </summary>
        internal bool MarkLurePlanned(ThreadEncounterLureOutcome o)
        {
            if (o == null)
                return false;

            if (o.Result == LureResult.Lost)
                return MarkLureLost(o.Why);

            lock (stateLock)
            {
                if (LureTerminalLocked() || lurePlaced)
                    return false;

                lureSlot = o.Slot;
                lureRow = o.Row?.Id;
                lurePlannedKind = o.Row?.Kind;
                lureUpgradedKind = UpgradedKindOf(Lure, o);
                lureWhy = o.Why;
                lureOutcome = o.Result == LureResult.Converted ? ThreadLureRecord.Converted
                    : o.Result == LureResult.FellBack ? ThreadLureRecord.FellBack
                    : ThreadLureRecord.Pending;
                return true;
            }
        }

        /// <summary>
        /// The kind a Taut Lure's whole-kind upgrade made Taut (ThreadEncounterPicker's upgradeTo rule): the planned forced
        /// row's kind when the Lure is typed and Taut, the row is Taut, and the slot Picked, Converted or FellBack. Null
        /// otherwise, including a Taut Lure whose forced slot landed on a plain row (nothing is upgraded then).
        /// </summary>
        private static string UpgradedKindOf(LureTag lure, ThreadEncounterLureOutcome o)
        {
            if (lure == null || lure.Kind == null || !lure.Taut || o?.Row == null || !o.Row.Taut)
                return null;

            return o.Result == LureResult.Picked || o.Result == LureResult.Converted || o.Result == LureResult.FellBack ? o.Row.Kind : null;
        }

        /// <summary>
        /// The Lure slot's instance placed. Anything but the Lure slot is ignored. A pending Lure becomes "placed"; a
        /// converted or fellback one keeps its outcome. An alternate of a different kind than the planned row counts as
        /// "fellback" for a typed Lure (a Wayward Lure names no kind, so any kind answers it).
        ///
        /// The arbiter between placement and refund (both under stateLock, against <see cref="MarkLureLost"/> and
        /// <see cref="TryClaimLureRefund"/>): FALSE only for the Lure slot's instance when the Lure is already lost or its
        /// refund claimed. The caller then ends that instance, so a Lure is never both refunded and placed. True otherwise,
        /// including any non-Lure-slot instance and a Lure already marked placed.
        /// </summary>
        internal bool MarkLurePlaced(ThreadEncounterInstance instance)
        {
            if (instance == null)
                return true;

            lock (stateLock)
            {
                if (Lure == null || lureSlot < 0 || instance.Pick.Slot != lureSlot)
                    return true;

                if (lureOutcome == ThreadLureRecord.Lost || lureOutcome == ThreadLureRecord.Returned || lureRefundClaimed)
                    return false;

                if (lurePlaced)
                    return true;

                var def = instance.Pick.Def;
                var plannedKind = lurePlannedKind;
                var otherKind = Lure.Kind != null && plannedKind != null && def != null && !string.Equals(def.Kind, plannedKind, System.StringComparison.Ordinal);

                lurePlaced = true;

                if (otherKind)
                {
                    lureWhy = (lureWhy == null ? "" : lureWhy + "; ") + $"alternate {def.Id} placed instead of {lureRow}";
                    lureOutcome = ThreadLureRecord.FellBack;
                }
                else if (lureOutcome == null || lureOutcome == ThreadLureRecord.Pending)
                    lureOutcome = ThreadLureRecord.PlacedOutcome;

                lureRow = def?.Id ?? lureRow;
                return true;
            }
        }

        /// <summary>
        /// Marks the Lure lost. True only for the first transition: an unlured, returned, placed or already lost Lure
        /// answers false, so the caller tells the owner at most once.
        /// </summary>
        internal bool MarkLureLost(string why)
        {
            lock (stateLock)
            {
                if (LureTerminalLocked() || lurePlaced)
                    return false;

                lureOutcome = ThreadLureRecord.Lost;
                lureWhy = why;
                return true;
            }
        }

        /// <summary>
        /// Counts prize rolls paid by an encounter instance the Lure caused: the Lure slot's own instance, and (for a Taut
        /// Lure whose upgrade ran) any planned slot's instance of the upgraded kind at Taut strength. Taut rows carry
        /// weight 0, so a planned slot holds one only through the upgrade. An admin-placed pick (Slot -1) never counts.
        /// </summary>
        internal void AddLurePrizes(ThreadEncounterInstance instance, int granted)
        {
            if (instance == null || granted <= 0)
                return;

            lock (stateLock)
            {
                if (Lure == null || lureSlot < 0 || instance.Pick.Slot < 0)
                    return;

                var def = instance.Pick.Def;
                var upgraded = lureUpgradedKind != null && def != null && def.Taut && string.Equals(def.Kind, lureUpgradedKind, System.StringComparison.Ordinal);

                if (instance.Pick.Slot != lureSlot && !upgraded)
                    return;

                lurePrizeRolls += granted;
            }
        }
    }
}
