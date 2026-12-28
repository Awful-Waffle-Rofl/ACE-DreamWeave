using System;
using System.Threading;

namespace ACE.Server.WorldEvents.Battle
{
    /// <summary>Why a Battle boss duel is, or is no longer, running.</summary>
    public enum BattleDuelStatus
    {
        /// <summary>The boss still targets only its rival.</summary>
        Active,

        /// <summary>The duel window ran out.</summary>
        Expired,

        /// <summary>The rival died (or left the world) before the window ran out.</summary>
        RivalDead,

        /// <summary>End() was called.</summary>
        Ended
    }

    /// <summary>
    /// The pure clock-and-flag half of one boss's duel: when it ends, and whether it was ended early. No creature, physics or
    /// landblock access, so every transition is unit-testable. The clock is injected (the server passes Timers.RunningTime, the
    /// same clock Creature.NextFindTarget and the taunt hold use), so a test steps time by hand.
    ///
    /// THREADING: <see cref="EndsAt"/> is fixed at construction and the ended flag is a volatile int, so any thread may read
    /// it. The duel tag is written once by Begin and read on the boss's landblock thread.
    /// </summary>
    public sealed class WorldEventBattleDuelState
    {
        private readonly Func<double> clock;
        private int ended;

        /// <summary>Starts a duel of <paramref name="durationSeconds"/> on <paramref name="clock"/>'s timeline, beginning now.</summary>
        public WorldEventBattleDuelState(Func<double> clock, double durationSeconds)
        {
            this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
            EndsAt = clock() + ClampDuration(durationSeconds);
        }

        /// <summary>The clock reading at which the window runs out.</summary>
        public double EndsAt { get; }

        /// <summary>True once <see cref="End"/> was called.</summary>
        public bool Ended => Volatile.Read(ref ended) != 0;

        /// <summary>A non-finite or negative duration is no window at all (0).</summary>
        public static double ClampDuration(double seconds) => double.IsFinite(seconds) && seconds > 0.0 ? seconds : 0.0;

        /// <summary>True while the window is open and nobody ended it. Ignores the rival; see <see cref="Evaluate"/>.</summary>
        public bool IsActive() => !Ended && clock() < EndsAt;

        /// <summary>
        /// The duel's status right now. <paramref name="rivalAlive"/> is the caller's reading of the rival (alive, in the world).
        /// An explicit End wins over expiry, and expiry over the rival's death, so the reason a log line gives is the first one
        /// that applied.
        /// </summary>
        public BattleDuelStatus Evaluate(bool rivalAlive)
        {
            if (Ended)
                return BattleDuelStatus.Ended;

            if (clock() >= EndsAt)
                return BattleDuelStatus.Expired;

            return rivalAlive ? BattleDuelStatus.Active : BattleDuelStatus.RivalDead;
        }

        /// <summary>Ends the duel now. True for the one call that ended it, false for every later one.</summary>
        public bool End() => Interlocked.Exchange(ref ended, 1) == 0;
    }
}
