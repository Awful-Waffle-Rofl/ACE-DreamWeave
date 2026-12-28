using System;

namespace ACE.Server.Entity
{
    /// <summary>
    /// The yearly repeat of a seasonal window: the start and end of a RealTime generator (PropertyInt 142 = 1; PropertyInts 143 and 144, UTC unix
    /// seconds). THE one rule, read by the generator itself (<c>CheckRealTimeStatus</c>), the quest guide dates (<c>QuestSeasonWindows</c>) and the
    /// developer readout. The stored values are never rewritten.
    ///
    /// A window repeats when 0 &lt; start &lt; end and it is shorter than one year. The window in force at <c>now</c> is the stored window moved
    /// forward by the smallest whole number of years k &gt;= 0 for which <c>now &lt;= end + k years</c>: never backwards, so a window stored in the
    /// future waits for its stored date. Both ends move by the same k with <see cref="DateTime.AddYears"/> in UTC, so month, day and time of day
    /// stay, a window may cross New Year, and 29 February becomes 28 February in a common year.
    /// </summary>
    public static class YearlyWindow
    {
        /// <summary>
        /// The window in force at <paramref name="now"/>. Anything that does not repeat (no start, no end, empty or reversed, a year or longer) comes
        /// back as stored, and so does a stored window that is not over, without any date arithmetic.
        /// </summary>
        public static (long Start, long End) InForce(long start, long end, long now)
        {
            if (now <= end || start <= 0 || start >= end)
                return (start, end);

            var startUtc = DateTime.UnixEpoch.AddSeconds(start);
            var endUtc = DateTime.UnixEpoch.AddSeconds(end);

            if (endUtc >= startUtc.AddYears(1))
                return (start, end);

            var nowUtc = DateTime.UnixEpoch.AddSeconds(now);
            var years = Math.Max(1, nowUtc.Year - endUtc.Year);

            if (endUtc.AddYears(years) < nowUtc)
                years++;

            return (ToUnix(startUtc.AddYears(years)), ToUnix(endUtc.AddYears(years)));
        }

        private static long ToUnix(DateTime utc) => (long)(utc - DateTime.UnixEpoch).TotalSeconds;

        /// <summary>
        /// <see cref="InForce"/> with the last repeated window kept, for a caller that asks on every tick: no date arithmetic while the stored window,
        /// or the repeated one already worked out, is not over. A changed stored start or end is worked out afresh.
        /// </summary>
        public sealed class Cache
        {
            private long storedStart, storedEnd, start, end;

            public (long Start, long End) InForce(long start, long end, long now)
            {
                if (now <= end)
                    return (start, end);

                if (start != storedStart || end != storedEnd || now > this.end)
                {
                    (this.start, this.end) = YearlyWindow.InForce(start, end, now);
                    storedStart = start;
                    storedEnd = end;
                }

                return (this.start, this.end);
            }
        }
    }
}
