using System;
using System.Collections.Concurrent;

using ACE.Server.Managers;
using ACE.Server.Pvp;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// Fighting Mules: the per-ACCOUNT daily cap on Marks of the Hopeslayer paid for mule duel kills (mule_kill_marks_daily_cap). The day
    /// is the PvP arena Blood day (pvp_arena_blood_reset_timezone / _hour), so both ledgers turn over together.
    ///
    /// In memory only, so a restart clears it. Duel kills pay on the winner owner's thread, and two characters of one account can be
    /// on different threads, so <see cref="Claim"/> is one atomic check-and-take under a lock: the cap is claimed BEFORE delivery.
    /// </summary>
    internal static class MuleKillMarksLedger
    {
        /// <summary>Test seam: the clock.</summary>
        internal static Func<DateTime> UtcNow = () => DateTime.UtcNow;

        private static readonly ConcurrentDictionary<uint, (int Day, long Count)> earned = new ConcurrentDictionary<uint, (int, long)>();

        private static readonly object claimLock = new object();

        /// <summary>The marks one duel kill pays (mule_kill_marks), never negative and never past a sane bound.</summary>
        internal static int MarksPerKill() => (int)Math.Clamp(PropertyManager.GetLong("mule_kill_marks").Item, 0L, 100000L);

        /// <summary>The daily cap (mule_kill_marks_daily_cap); zero or negative means no cap, returned as 0.</summary>
        internal static long DailyCap() => Math.Max(0L, PropertyManager.GetLong("mule_kill_marks_daily_cap").Item);

        /// <summary>The reset day now, at the arena Blood reset zone and hour.</summary>
        internal static int Today()
        {
            var zone = PvpArenaRewards.ResolveZone(PropertyManager.GetString("pvp_arena_blood_reset_timezone", "America/New_York").Item);
            var hour = (int)Math.Clamp(PropertyManager.GetLong("pvp_arena_blood_reset_hour", 0).Item, 0L, 23L);
            var unix = (uint)Math.Max(0, new DateTimeOffset(DateTime.SpecifyKind(UtcNow(), DateTimeKind.Utc)).ToUnixTimeSeconds());

            return PvpArenaRewards.DayIndex(unix, zone, hour);
        }

        /// <summary>
        /// One atomic claim for a duel kill: how many marks this account is paid now, min(marks per kill, cap - earned today), with the
        /// count already taken. <paramref name="capReached"/> is true when the kill pays less than it should because of the cap
        /// (including zero). A cap of 0 or less is no cap; zero marks per kill pays nothing and is never "capped".
        /// </summary>
        internal static int Claim(uint accountId, out bool capReached)
        {
            capReached = false;

            var perKill = MarksPerKill();

            if (perKill <= 0 || accountId == 0)
                return 0;

            var cap = DailyCap();

            if (cap <= 0)
                return perKill;

            var today = Today();

            lock (claimLock)
            {
                var (day, count) = earned.TryGetValue(accountId, out var entry) ? entry : (today, 0L);

                if (day != today)
                    count = 0;

                var grant = (int)Math.Max(0L, Math.Min(perKill, cap - count));

                capReached = grant < perKill;
                earned[accountId] = (today, count + grant);

                return grant;
            }
        }

        /// <summary>Test seam: forgets every count and puts the real clock back.</summary>
        internal static void ResetForTests()
        {
            earned.Clear();
            UtcNow = () => DateTime.UtcNow;
        }
    }
}
