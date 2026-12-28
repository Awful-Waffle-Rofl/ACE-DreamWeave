using System.Threading;

namespace ACE.Server.WorldObjects
{
    /// <summary>What a Player.Die() call is, relative to the death sequence the player may already be in.</summary>
    public enum PlayerDeathEntry
    {
        /// <summary>No death sequence is running: a normal death.</summary>
        Fresh,

        /// <summary>A death sequence is running: this call is ignored.</summary>
        InProgress,

        /// <summary>
        /// IsInDeathProcess is still set, but the sequence started longer ago than <see cref="PlayerDeathGuard.StaleAfterMs"/>:
        /// treated as stuck, and this call runs as a fresh death.
        /// </summary>
        Stale,
    }

    /// <summary>
    /// The Player.Die() re-entry guard. A dead player can be healed back above zero health while their death sequence runs
    /// (Second Wind on a kill their damage-over-time lands is one route), and every damage sink calls Die() again on the next
    /// lethal hit. Without the guard each call queued its own dieChain: a second corpse, a second vitae penalty, a second
    /// death teleport, and a second arrival chain clearing IsInDeathProcess under a later death. Discord bug-reports post
    /// 1574892157284651028 was the Thread-shaped symptom (the second teleport found the exit stamp spent and went to the
    /// lifestone).
    ///
    /// The risk of a guard is a flag that never clears, which would make the player unkillable. IsInDeathProcess is cleared
    /// only at the end of the arrival chain (or by the admin command), and any action in that chain that throws drops the
    /// rest of it (ActionQueue.RunActions logs and continues), so a sequence older than <see cref="StaleAfterMs"/> is treated
    /// as stuck and never blocks a new death. A normal sequence (death animation + 1 s, the teleport, the 3 s arrival delay)
    /// ends well inside it.
    /// </summary>
    public static class PlayerDeathGuard
    {
        /// <summary>The guard's own logger, so the re-entry path touches no Player static.</summary>
        public static readonly log4net.ILog Log = log4net.LogManager.GetLogger(typeof(PlayerDeathGuard));

        /// <summary>How long a death sequence may run before IsInDeathProcess is treated as stuck, in milliseconds.</summary>
        public const long StaleAfterMs = 60_000;

        /// <summary>
        /// The claim stamp for a moment on the monotonic clock: the time itself, floored at 1 so it is never the idle value 0.
        /// </summary>
        public static long ClaimStamp(long nowMs) => nowMs < 1 ? 1 : nowMs;

        /// <summary>
        /// Classifies one Die() call and, unless a sequence is in progress, claims the death sequence. <paramref name="claim"/>
        /// is the player's whole death state in ONE word: 0 when no sequence runs, otherwise the <see cref="ClaimStamp"/> at
        /// which the current one started. Flag and start time are therefore claimed together by a single CompareExchange on
        /// the value observed, so a reader can never see the flag with an old start time, two concurrent Die() calls can never
        /// both win, and a stale claim can still be taken over (by exactly one caller). A caller that loses the race is told
        /// InProgress, the same as a re-entry.
        /// </summary>
        public static PlayerDeathEntry TryClaim(ref long claim, long nowMs)
        {
            var stamp = ClaimStamp(nowMs);
            var observed = Volatile.Read(ref claim);
            var entry = Classify(observed != 0, observed, stamp);

            if (entry == PlayerDeathEntry.InProgress)
                return entry;

            return Interlocked.CompareExchange(ref claim, stamp, observed) == observed ? entry : PlayerDeathEntry.InProgress;
        }

        /// <summary>
        /// Classifies one Die() call. <paramref name="startedAtMs"/> and <paramref name="nowMs"/> are on a monotonic clock
        /// (Environment.TickCount64). A start time slightly in the future is a concurrent claim made by a caller that read
        /// the clock later (InProgress); one further ahead than the stale limit fails open (Stale), so the guard can never
        /// leave a player unkillable.
        /// </summary>
        public static PlayerDeathEntry Classify(bool deathInProgress, long startedAtMs, long nowMs)
        {
            if (!deathInProgress)
                return PlayerDeathEntry.Fresh;

            var elapsed = nowMs - startedAtMs;

            // A slightly negative age is a concurrent claim: another thread read the clock after this caller and claimed
            // first, so the sequence is in progress. Only an absurd one (further ahead than the stale limit) fails open.
            if (elapsed >= StaleAfterMs || elapsed <= -StaleAfterMs)
                return PlayerDeathEntry.Stale;

            return PlayerDeathEntry.InProgress;
        }
    }
}
