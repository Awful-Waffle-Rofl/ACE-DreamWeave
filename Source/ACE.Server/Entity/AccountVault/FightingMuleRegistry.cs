using System;
using System.Collections.Generic;

using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// Every live <see cref="FightingMule"/> in the world, so a mule can find the mules of OTHER players to duel (Fighting Mules, design
    /// rules 18-20). Mules are never in a mule's visible-target set (ObjectMaint's combat-pet filter keeps monsters only), so this list
    /// is the only way one mule learns of another.
    ///
    /// THREADING. Mules live on different landblock threads. Add and Remove run on the mule's own thread (Spawn, Destroy) and take a lock; a
    /// reader takes an immutable snapshot (one volatile read, no lock), so a mule scanning for a duel never blocks one being spawned or
    /// destroyed. A snapshot may name a mule that has just left; every reader re-checks <see cref="AreHostile"/>, which reads nothing
    /// mutable of the other mule until the two are proven to tick on the same landblock group (the CombatPet.CanTauntReach rule).
    /// </summary>
    public static class FightingMuleRegistry
    {
        private static readonly object gate = new object();

        private static FightingMule[] snapshot = Array.Empty<FightingMule>();

        /// <summary>Puts a mule on the list (its own thread, after it entered the world). A mule already listed is not listed twice.</summary>
        public static void Add(FightingMule mule)
        {
            if (mule == null)
                return;

            lock (gate)
            {
                if (Array.IndexOf(snapshot, mule) >= 0)
                    return;

                var next = new FightingMule[snapshot.Length + 1];
                Array.Copy(snapshot, next, snapshot.Length);
                next[snapshot.Length] = mule;

                System.Threading.Volatile.Write(ref snapshot, next);
            }
        }

        /// <summary>Takes a mule off the list. Idempotent: every Destroy path calls it, a mule that was never listed is a no-op.</summary>
        public static void Remove(FightingMule mule)
        {
            if (mule == null)
                return;

            lock (gate)
            {
                var at = Array.IndexOf(snapshot, mule);

                if (at < 0)
                    return;

                var next = new FightingMule[snapshot.Length - 1];
                Array.Copy(snapshot, 0, next, 0, at);
                Array.Copy(snapshot, at + 1, next, at, snapshot.Length - at - 1);

                System.Threading.Volatile.Write(ref snapshot, next);
            }
        }

        /// <summary>How many mules are listed.</summary>
        public static int Count => System.Threading.Volatile.Read(ref snapshot).Length;

        /// <summary>An immutable copy of the list at this instant.</summary>
        internal static FightingMule[] Snapshot() => System.Threading.Volatile.Read(ref snapshot);

        /// <summary>Test seam: forgets every mule.</summary>
        internal static void ResetForTests()
        {
            lock (gate)
                System.Threading.Volatile.Write(ref snapshot, Array.Empty<FightingMule>());

            ResetSeams();
        }

        // ---- seams -----------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Whether two mules tick on the same landblock group (so reading the other's state is safe). Production: both are in a landblock
        /// and those landblocks are the same, or in the same group (PetFollowRules.SharesTickThread, the CombatPet.CanTauntReach guard).
        /// </summary>
        internal static Func<FightingMule, FightingMule, bool> SharesTickGroup = DefaultSharesTickGroup;

        /// <summary>Test seam: the cylinder distance between two mules in metres. Production: the pet distance every other pet rule measures.</summary>
        internal static Func<FightingMule, FightingMule, double> DistanceBetween = (a, b) => a.GetCylinderDistance(b);

        internal static void ResetSeams()
        {
            SharesTickGroup = DefaultSharesTickGroup;
            DistanceBetween = (a, b) => a.GetCylinderDistance(b);
        }

        private static bool DefaultSharesTickGroup(FightingMule a, FightingMule b)
        {
            var mine = a.CurrentLandblock;
            var theirs = b.CurrentLandblock;

            if (mine == null || theirs == null)
                return false;

            return PetFollowRules.SharesTickThread(mine == theirs, mine.CurrentLandblockGroup, theirs.CurrentLandblockGroup);
        }

        // ---- the rule --------------------------------------------------------------------------------------------------------

        /// <summary>
        /// True only when the two mules are enemies: both can fight, both are alive (and in the world), their owners are on different
        /// accounts AND at different addresses (a null address never fights), and they share an instance and a landblock tick group. The
        /// second half reads the OTHER mule's mutable state (alive, position), so it runs only after the tick-group test passes.
        /// Symmetric.
        /// </summary>
        internal static bool AreHostile(FightingMule a, FightingMule b)
        {
            if (a == null || b == null || ReferenceEquals(a, b))
                return false;

            // fixed at spawn, safe to read from any thread
            if (!a.CanFight || !b.CanFight)
                return false;

            if (a.OwnerAccountId == 0 || b.OwnerAccountId == 0 || a.OwnerAccountId == b.OwnerAccountId)
                return false;

            if (a.OwnerIpKey == null || b.OwnerIpKey == null || string.Equals(a.OwnerIpKey, b.OwnerIpKey, StringComparison.Ordinal))
                return false;

            // an account inside its mule kill window (/mk, MuleKillProtection) fights no other player's mule, and none fights it: the
            // check reads only the static by the spawn-fixed account ids, so it is safe from any thread
            if (MuleKillProtection.IsProtected(a.OwnerAccountId) || MuleKillProtection.IsProtected(b.OwnerAccountId))
                return false;

            // nothing mutable of the other mule is read before this passes
            if (!SharesTickGroup(a, b))
                return false;

            if (a.IsDestroyed || b.IsDestroyed || a.IsDead || b.IsDead)
                return false;

            var here = a.Location;
            var there = b.Location;

            return here != null && there != null && here.Instance == there.Instance;
        }

        /// <summary>
        /// The nearest mule that <paramref name="seeker"/> is hostile to and that stands within <paramref name="range"/> metres of it, or null.
        /// <paramref name="skip"/> (may be null, cheap, never capped) refuses a candidate the seeker has set aside (an unreachable one).
        /// <paramref name="sightSkip"/> (may be null) is the line-of-sight refusal, a physics test: it is asked nearest first, only for a
        /// candidate <paramref name="skip"/> let through, stops at the first candidate it accepts, and at most <paramref name="maxSightCalls"/>
        /// times, so it never runs on every hostile mule in range.
        /// </summary>
        internal static FightingMule NearestHostile(FightingMule seeker, double range, Func<FightingMule, bool> skip = null, Func<FightingMule, bool> sightSkip = null, int maxSightCalls = int.MaxValue)
        {
            var mules = Snapshot();

            if (seeker == null || mules.Length < 2)
                return null;

            List<KeyValuePair<FightingMule, double>> inRange = null;

            foreach (var other in mules)
            {
                if (!AreHostile(seeker, other))
                    continue;

                var distance = DistanceBetween(seeker, other);

                if (distance > range)
                    continue;

                (inRange ??= new List<KeyValuePair<FightingMule, double>>()).Add(new KeyValuePair<FightingMule, double>(other, distance));
            }

            if (inRange == null)
                return null;

            inRange.Sort((a, b) => a.Value.CompareTo(b.Value));

            var sightCalls = 0;

            foreach (var entry in inRange)
            {
                var other = entry.Key;

                // the caller's skips run last, nearest first: the cheap one on every candidate, the sight test (a physics test) only up to its cap
                if (skip != null && skip(other))
                    continue;

                if (sightSkip != null)
                {
                    if (sightCalls >= maxSightCalls)
                        return null;

                    sightCalls++;

                    if (sightSkip(other))
                        continue;
                }

                return other;
            }

            return null;
        }

        /// <summary>The configured duel range in metres (mule_duel_range). Never negative.</summary>
        internal static double DuelRange() => Math.Max(0.0, PropertyManager.GetDouble("mule_duel_range").Item);
    }
}
