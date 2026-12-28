using System;
using System.Collections.Concurrent;

using ACE.Server.Managers;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// Fighting Mules: the "non mule-kill" window (owner ruling 2026-12-18). When a player's mule is killed by ANOTHER player's mule,
    /// that account is protected for mule_kill_protection_minutes: its mule neither attacks nor is attacked by other players' mules
    /// (<see cref="FightingMuleRegistry.AreHostile"/>). /mk on|off toggles it, but /mk off only works INSIDE the window, so a player
    /// cannot protect a mule permanently. A new death by mule restarts the window (and un-does a /mk on).
    ///
    /// In memory only, keyed by ACCOUNT id, so a restart clears it. AreHostile runs on landblock threads, so each account is one
    /// ConcurrentDictionary slot holding an immutable entry that is replaced whole; expired entries are removed lazily.
    /// </summary>
    internal static class MuleKillProtection
    {
        /// <summary>Test seam: the clock.</summary>
        internal static Func<DateTime> UtcNow = () => DateTime.UtcNow;

        private sealed class Entry
        {
            internal readonly DateTime WindowEndsUtc;
            internal readonly bool OptedIn;

            internal Entry(DateTime windowEndsUtc, bool optedIn)
            {
                WindowEndsUtc = windowEndsUtc;
                OptedIn = optedIn;
            }
        }

        private static readonly ConcurrentDictionary<uint, Entry> entries = new ConcurrentDictionary<uint, Entry>();

        /// <summary>The longest window honoured: a year, so a mistyped setting cannot overflow DateTime.</summary>
        internal const long MaxMinutes = 60L * 24 * 365;

        /// <summary>The configured window (mule_kill_protection_minutes), clamped. Zero or negative means the feature is off.</summary>
        internal static TimeSpan Length()
        {
            var minutes = PropertyManager.GetLong("mule_kill_protection_minutes").Item;

            return minutes > 0 ? TimeSpan.FromMinutes(Math.Min(minutes, MaxMinutes)) : TimeSpan.Zero;
        }

        /// <summary>The account's mule was killed by another player's mule: the window starts (or restarts) and mule kill is off.</summary>
        internal static void ArmAfterMuleDeath(uint accountId)
        {
            var length = Length();

            if (accountId == 0 || length <= TimeSpan.Zero)
                return;

            var now = UtcNow();

            foreach (var pair in entries)
            {
                // only the stale value is removed: a fresh entry written meanwhile under the same key survives
                if (pair.Value.WindowEndsUtc <= now)
                    entries.TryRemove(pair);
            }

            entries[accountId] = new Entry(now + length, false);
        }

        /// <summary>True when this account's mules take no part in mule-vs-mule fights right now.</summary>
        internal static bool IsProtected(uint accountId)
        {
            if (accountId == 0 || !entries.TryGetValue(accountId, out var entry))
                return false;

            if (entry.WindowEndsUtc <= UtcNow())
            {
                entries.TryRemove(new System.Collections.Generic.KeyValuePair<uint, Entry>(accountId, entry));
                return false;
            }

            return !entry.OptedIn;
        }

        /// <summary>The time left in the account's window (zero when there is none), whether or not the account opted back in.</summary>
        internal static TimeSpan WindowLeft(uint accountId)
        {
            if (accountId == 0 || !entries.TryGetValue(accountId, out var entry))
                return TimeSpan.Zero;

            var left = entry.WindowEndsUtc - UtcNow();

            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        /// <summary>
        /// /mk off. Allowed only inside the window: mule kill goes off until the window ends and true is returned with the time left.
        /// The window end is kept exactly as it was. Outside the window nothing changes and false is returned. Compare-and-swap, so a
        /// concurrent <see cref="ArmAfterMuleDeath"/> is never overwritten with a stale end time.
        /// </summary>
        internal static bool TrySetOff(uint accountId, out TimeSpan left) => Toggle(accountId, false, out left);

        /// <summary>
        /// /mk on. Inside the window it ends the protection early and true is returned; outside it mule kill is already on, nothing
        /// changes and false is returned.
        /// </summary>
        internal static bool SetOn(uint accountId) => Toggle(accountId, true, out _);

        private static bool Toggle(uint accountId, bool optedIn, out TimeSpan left)
        {
            left = TimeSpan.Zero;

            if (accountId == 0)
                return false;

            while (true)
            {
                if (!entries.TryGetValue(accountId, out var entry))
                    return false;

                left = entry.WindowEndsUtc - UtcNow();

                if (left <= TimeSpan.Zero)
                {
                    left = TimeSpan.Zero;
                    return false;
                }

                // the same window end, only the opt-in flag changes; a lost race re-reads and retries
                if (entries.TryUpdate(accountId, new Entry(entry.WindowEndsUtc, optedIn), entry))
                    return true;
            }
        }

        /// <summary>Test seam: forgets every window and puts the real clock back.</summary>
        internal static void ResetForTests()
        {
            entries.Clear();
            UtcNow = () => DateTime.UtcNow;
        }
    }
}
