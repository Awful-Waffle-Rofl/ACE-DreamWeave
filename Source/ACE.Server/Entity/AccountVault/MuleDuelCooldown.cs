using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

using ACE.Server.Managers;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// Fighting Mules: the per-opponent duel cooldown (owner ruling 2026-12-17, against two cooperating accounts farming duel XP and
    /// /top mulepvp kills). After a duel kill between two accounts pays out, that UNORDERED pair of account ids is on cooldown for
    /// mule_duel_pair_cooldown_minutes: another duel kill between the same two accounts pays no duel XP and counts no duel kill.
    ///
    /// In memory only, so a restart clears it. Duel kills arrive from different landblock threads, so every entry is a single
    /// ConcurrentDictionary slot and <see cref="TryClaim"/> is one atomic check-and-start. Expired entries are removed lazily, when
    /// they are looked at or when a new cooldown starts.
    /// </summary>
    internal static class MuleDuelCooldown
    {
        /// <summary>Test seam: the clock.</summary>
        internal static Func<DateTime> UtcNow = () => DateTime.UtcNow;

        private static readonly ConcurrentDictionary<ulong, DateTime> endsAt = new ConcurrentDictionary<ulong, DateTime>();

        private static readonly object claimLock = new object();

        /// <summary>The longest cooldown honoured: a year. A larger setting is clamped, so a mistyped value cannot overflow DateTime on a landblock thread.</summary>
        internal const long MaxMinutes = 60L * 24 * 365;

        /// <summary>The configured cooldown (mule_duel_pair_cooldown_minutes), clamped to <see cref="MaxMinutes"/>. Zero or negative means off.</summary>
        internal static TimeSpan Length()
        {
            var minutes = PropertyManager.GetLong("mule_duel_pair_cooldown_minutes").Item;

            return minutes > 0 ? TimeSpan.FromMinutes(Math.Min(minutes, MaxMinutes)) : TimeSpan.Zero;
        }

        /// <summary>The key of the UNORDERED pair: the lower id in the high half, so (a, b) and (b, a) are one key.</summary>
        internal static ulong KeyOf(uint accountA, uint accountB) =>
            accountA <= accountB ? ((ulong)accountA << 32) | accountB : ((ulong)accountB << 32) | accountA;

        /// <summary>True when the cooldown applies to this pair at all: it is on, both accounts are known, and they are two accounts.</summary>
        private static bool Applies(uint accountA, uint accountB) => accountA != 0 && accountB != 0 && accountA != accountB && Length() > TimeSpan.Zero;

        /// <summary>
        /// One atomic check-and-start for a duel kill that is about to pay. Returns <see cref="TimeSpan.Zero"/> when the pair was free
        /// (the cooldown now runs, and the kill pays), or the time left when the pair was already on cooldown (nothing changes, and the
        /// kill pays nothing). With the cooldown off or an unknown account, nothing is stored and the kill always pays.
        /// </summary>
        internal static TimeSpan TryClaim(uint accountA, uint accountB)
        {
            if (!Applies(accountA, accountB))
                return TimeSpan.Zero;

            var key = KeyOf(accountA, accountB);

            lock (claimLock)
            {
                var now = UtcNow();

                if (endsAt.TryGetValue(key, out var end) && end > now)
                    return end - now;

                // sweep the expired entries while the lock is held, so the map cannot grow without bound
                foreach (var pair in endsAt)
                {
                    if (pair.Value <= now)
                        endsAt.TryRemove(pair.Key, out _);
                }

                endsAt[key] = now + Length();

                return TimeSpan.Zero;
            }
        }

        /// <summary>Test seam: forgets every cooldown and puts the real clock back.</summary>
        internal static void ResetForTests()
        {
            endsAt.Clear();
            UtcNow = () => DateTime.UtcNow;
        }
    }
}
