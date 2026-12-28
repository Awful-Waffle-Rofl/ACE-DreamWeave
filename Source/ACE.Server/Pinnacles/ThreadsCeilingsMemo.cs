using System;

namespace ACE.Server.Pinnacles
{
    /// <summary>
    /// The four raw Threads dials the ceilings depend on (magic attack cap, missile defense cap, the strip switch, the defense
    /// cap offset), as configured, before any sanitizing. The memo key of <see cref="ThreadsCeilingsMemo"/>.
    /// </summary>
    internal readonly record struct ThreadsCeilingDials(double MagicAttackCap, double MissileDefenseCap, bool StripCombatTraits, double DefenseCapOffset);

    /// <summary>
    /// Holds the Threads ceilings across spawns, so a Drift wave does not run the whole of ThreadDungeonSpawner.ReadLimits (and
    /// its dial warnings) once per creature. Each Get reads only the four raw dials; the full read runs again only when one of
    /// them changed. A failed read is never cached: it returns <see cref="ThreadsCeilings.Defaults"/>, logs once until a read
    /// succeeds again, and the next Get retries. Thread-safe.
    /// </summary>
    internal sealed class ThreadsCeilingsMemo
    {
        private readonly object gate = new object();
        private ThreadsCeilingDials? key;
        private ThreadsCeilings value;
        private bool failureLogged;

        /// <summary>How many times the full read ran (successful or not). For tests.</summary>
        public int FullReads { get; private set; }

        internal ThreadsCeilings Get(Func<ThreadsCeilingDials> readDials, Func<ThreadsCeilings> readFull, Action<Exception> logFailure)
        {
            lock (gate)
            {
                try
                {
                    var dials = readDials();

                    if (key.HasValue && key.Value.Equals(dials))
                        return value;

                    FullReads++;
                    var read = readFull();

                    key = dials;
                    value = read;
                    failureLogged = false;

                    return read;
                }
                catch (Exception ex)
                {
                    key = null;

                    if (!failureLogged)
                    {
                        failureLogged = true;
                        logFailure?.Invoke(ex);
                    }

                    return ThreadsCeilings.Defaults;
                }
            }
        }
    }
}
