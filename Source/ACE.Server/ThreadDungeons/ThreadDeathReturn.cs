using ACE.Entity;

namespace ACE.Server.ThreadDungeons
{
    /// <summary>
    /// What one death sequence latched about the Thread it started in: whether it was a Thread death, and the exit
    /// (a copy of the EphemeralRealmExitTo stamp) it returns to. See <see cref="ThreadDeathReturn"/>.
    /// </summary>
    public readonly struct ThreadDeathLatch
    {
        public ThreadDeathLatch(bool inThread, Position exit)
        {
            InThread = inThread;
            Exit = exit;
        }

        public bool InThread { get; }

        public Position Exit { get; }
    }

    /// <summary>
    /// Discord bug-reports post 1574892157284651028 ("Thread death -> lifestone"). A dead player healed back above zero
    /// health while their death sequence ran (Second Wind on a kill their damage-over-time lands is one route) could be
    /// hit again and run Player.Die() a second time; the second teleport found the EphemeralRealmExitTo stamp spent (or
    /// the player already outside the run) and sent them to their lifestone.
    ///
    /// The root cause is closed by Player.Die()'s re-entry guard (PlayerDeathGuard): a Die() during a death sequence is
    /// ignored, so one sequence latches the Thread death once and teleports once. The latch here keeps a COPY of the exit
    /// stamp taken at the moment of death, and the teleport falls back to it if the live stamp has been spent by the time
    /// the delayed dieChain fires.
    /// </summary>
    public static class ThreadDeathReturn
    {
        /// <summary>
        /// The latch for one death sequence: a Thread death (in a live run at the moment of death) with a copy of the exit
        /// stamp, else no latch.
        /// </summary>
        public static ThreadDeathLatch Latch(bool inRunNow, Position stampNow)
        {
            if (inRunNow)
                return new ThreadDeathLatch(true, Copy(stampNow));

            return new ThreadDeathLatch(false, null);
        }

        /// <summary>
        /// The exit a death teleport uses: the live stamp when there is one (unchanged single-death behaviour, and a
        /// re-stamped exit always wins), else the latched exit for a Thread death, else null (the caller's lifestone).
        /// </summary>
        public static Position ExitFor(Position stampNow, ThreadDeathLatch latch)
            => stampNow ?? (latch.InThread ? latch.Exit : null);

        private static Position Copy(Position position) => position == null ? null : new Position(position);
    }
}
