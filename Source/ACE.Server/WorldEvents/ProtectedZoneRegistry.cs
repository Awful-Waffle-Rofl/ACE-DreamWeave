using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using ACE.Entity;
using ACE.Server.Managers;

namespace ACE.Server.WorldEvents
{
    /// <summary>One registered death-protection zone. Immutable (it copies the centre it is given); the registry hands it back as the removal handle.</summary>
    public sealed class ProtectedZone
    {
        internal ProtectedZone(uint id, Position centre, float radius, long expiresTicks, float above = 0f, float below = 0f)
        {
            Above = above;
            Below = below;
            Id = id;
            // A private copy: Position is mutable, and a caller moving or re-instancing its own object later must not
            // drift the zone or let a landblock thread read a torn value.
            Centre = centre == null ? null : new Position(centre);
            Radius = radius;
            ExpiresTicks = expiresTicks;
        }

        public uint Id { get; }
        public Position Centre { get; }
        public float Radius { get; }

        /// <summary>
        /// Zero (the default) makes the zone a sphere of <see cref="Radius"/>. Above zero it is a cylinder: <see cref="Radius"/> on the ground
        /// plane, from <see cref="Below"/> metres under the centre to Above metres over it (a tall Jump course without a huge sphere).
        /// </summary>
        public float Above { get; }

        /// <summary>The depth under the centre a cylinder zone still covers. Ignored for a sphere.</summary>
        public float Below { get; }

        /// <summary>UTC ticks after which the zone no longer protects (the backstop if a removal is missed).</summary>
        public long ExpiresTicks { get; }
    }

    /// <summary>
    /// Death-protection zones outside the world event's own anchor (Test Your Might: the post-event contest runs
    /// after the event has resolved, so <see cref="WorldEventManager.ProtectsDeathAtCore"/> no longer covers it).
    /// <see cref="WorldEventManager.ProtectsDeathAt"/> ORs this registry in, so a death inside a live zone waives
    /// vitae, item loss and the enchantment purge exactly as an event death does.
    ///
    /// Modelled on ThreadDungeons.JumpFallGuard: the zone list is an IMMUTABLE array swapped under a lock on the
    /// rare writes and read lock-free, so a server with no zone pays one volatile read per death. Expired zones are
    /// pruned on write, and <see cref="Protects"/> ignores an expired zone even if no write has pruned it yet.
    ///
    /// Zones are gated on world_event_death_protection ALONE, not on world_events_enabled: the contest is its own
    /// feature and must keep working when the event system is switched off.
    /// </summary>
    public static class ProtectedZoneRegistry
    {
        private static readonly object Gate = new object();
        private static volatile ProtectedZone[] zones = Array.Empty<ProtectedZone>();
        private static int nextId;

        /// <summary>Opens a zone and returns its handle. Prunes expired zones.</summary>
        public static ProtectedZone Register(Position centre, float radius, DateTime expiresUtc)
            => Register(centre, radius, 0f, 0f, expiresUtc);

        /// <summary>Opens a cylinder zone (see <see cref="ProtectedZone.Above"/>) when <paramref name="above"/> is above zero; a sphere otherwise.</summary>
        public static ProtectedZone Register(Position centre, float radius, float above, float below, DateTime expiresUtc)
        {
            var zone = new ProtectedZone((uint)Interlocked.Increment(ref nextId), centre, radius, expiresUtc.Ticks, above, below);

            lock (Gate)
            {
                var now = DateTime.UtcNow.Ticks;

                zones = zones.Where(z => z.ExpiresTicks >= now).Append(zone).ToArray();
            }

            return zone;
        }

        /// <summary>Closes a zone. Idempotent; null and already-removed handles are ignored.</summary>
        public static void Remove(ProtectedZone zone)
        {
            if (zone == null)
                return;

            lock (Gate)
            {
                var now = DateTime.UtcNow.Ticks;

                zones = zones.Where(z => !ReferenceEquals(z, zone) && z.ExpiresTicks >= now).ToArray();
            }
        }

        /// <summary>
        /// Is <paramref name="loc"/> inside a live zone? Lock-free; one volatile read when no zone is registered.
        /// Reads world_event_death_protection, so a switched-off setting ends protection at once.
        /// </summary>
        public static bool Protects(Position loc, DateTime utcNow)
        {
            var current = zones;

            if (current.Length == 0)
                return false;

            var deathProtectionEnabled = PropertyManager.GetBool("world_event_death_protection").Item;
            var now = utcNow.Ticks;

            foreach (var z in current)
            {
                if (ProtectsCore(deathProtectionEnabled, loc, z.Centre, z.Radius, z.ExpiresTicks, now, z.Above, z.Below))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Pure core of <see cref="Protects"/>: same containment rule as
        /// <see cref="WorldEventManager.ProtectsDeathAtCore"/> (same instance, within the radius, radius above zero,
        /// nulls refused) plus the expiry.
        /// </summary>
        internal static bool ProtectsCore(bool deathProtectionEnabled, Position loc, Position centre, float radius,
            long expiresTicks, long nowTicks)
            => ProtectsCore(deathProtectionEnabled, loc, centre, radius, expiresTicks, nowTicks, 0f, 0f);

        /// <summary>
        /// The same rule with the cylinder form: when <paramref name="above"/> is above zero the zone covers the ground-plane distance
        /// within the radius and a height from <paramref name="below"/> under the centre to <paramref name="above"/> over it, instead of the 3D sphere.
        /// </summary>
        internal static bool ProtectsCore(bool deathProtectionEnabled, Position loc, Position centre, float radius,
            long expiresTicks, long nowTicks, float above, float below)
        {
            if (!deathProtectionEnabled)
                return false;

            if (loc == null || centre == null || radius <= 0)
                return false;

            if (nowTicks > expiresTicks)
                return false;

            if (loc.Instance != centre.Instance)
                return false;

            if (above > 0f)
            {
                var dz = loc.PositionZ - centre.PositionZ;

                return loc.Distance2D(centre) <= radius && dz >= -below && dz <= above;
            }

            return loc.DistanceTo(centre) <= radius;
        }

        internal static IReadOnlyList<ProtectedZone> Zones => zones;

        internal static void ClearForTest()
        {
            lock (Gate)
                zones = Array.Empty<ProtectedZone>();
        }
    }
}
