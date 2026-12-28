using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Database;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;

namespace ACE.Server.AutoTest
{
    /// <summary>
    /// Production source of <see cref="AutoTestSpot"/>s for <c>/test goto set</c>: the placed instances of a landblock as the world database
    /// serves them to the landblock itself (<c>GetCachedInstancesByLandblock</c>, which resolves a realm's override rows and strip rules), each ranked by
    /// <see cref="AutoTestSetPlan.TierOf"/> from its weenie. Both reads are cached by the database layer, so a repeat ask is free.
    /// <para />
    /// A landblock with no usable placed instance (only portals, or nothing at all: a hub portal's far side) falls back to the landing positions of the
    /// portal weenies whose Destination lies in it, ranked <see cref="AutoTestSetPlan.PortalLandingTier"/>. Those are template rows, so unlike the instances
    /// they are the same in every realm: the guide's realm only decides which instances were looked at first, and the teleport itself carries the realm.
    /// </summary>
    internal static class AutoTestSpotSource
    {
        /// <summary>The process-wide cache goto set reads: a cold landblock loads on a worker and answers PEND until it is in.</summary>
        public static readonly AutoTestSpotCache Cache = new AutoTestSpotCache(Load);

        public static IReadOnlyList<AutoTestSpot> Load(ushort landblock, int realm)
            => Compose(landblock, LoadInstanceSpots(landblock, realm), () => DatabaseManager.World.GetPortalLandingsByLandblock(landblock)
                .Select(l => (l.Cell, l.X, l.Y, l.Z)).ToList());

        /// <summary>
        /// The placed-instance spots, plus the portal landings only when none of those is usable in <paramref name="landblock"/> (so a landblock that resolves
        /// from its instances keeps exactly the spots it had, and the portal read never runs for it). <paramref name="portalLandings"/> is read lazily.
        /// </summary>
        internal static IReadOnlyList<AutoTestSpot> Compose(ushort landblock, IReadOnlyList<AutoTestSpot> instanceSpots,
            Func<IReadOnlyList<(uint Cell, float X, float Y, float Z)>> portalLandings)
        {
            instanceSpots ??= Array.Empty<AutoTestSpot>();

            if (instanceSpots.Any(s => s.Tier >= 0 && (ushort)(s.Cell >> 16) == landblock))
                return instanceSpots;

            var landings = portalLandings() ?? Array.Empty<(uint Cell, float X, float Y, float Z)>();

            return instanceSpots
                .Concat(landings.Where(l => (ushort)(l.Cell >> 16) == landblock)
                    .Select(l => new AutoTestSpot(l.Cell, l.X, l.Y, l.Z, AutoTestSetPlan.PortalLandingTier)))
                .Distinct()
                .ToList();
        }

        private static IReadOnlyList<AutoTestSpot> LoadInstanceSpots(ushort landblock, int realm)
        {
            var rows = DatabaseManager.World.GetCachedInstancesByLandblock(landblock, (ushort)realm);

            if (rows == null || rows.Count == 0)
                return new List<AutoTestSpot>();

            var tierByWcid = new Dictionary<uint, int>();
            var spots = new List<AutoTestSpot>(rows.Count);

            foreach (var row in rows)
            {
                if (!tierByWcid.TryGetValue(row.WeenieClassId, out var tier))
                {
                    var weenie = DatabaseManager.World.GetCachedWeenie(row.WeenieClassId);
                    tier = weenie == null ? -1 : AutoTestSetPlan.TierOf(weenie.WeenieType, weenie.GetProperty(PropertyBool.Attackable) ?? true);
                    tierByWcid[row.WeenieClassId] = tier;
                }

                if (tier >= 0)
                    spots.Add(new AutoTestSpot(row.ObjCellId, row.OriginX, row.OriginY, row.OriginZ, tier));
            }

            return spots;
        }
    }
}

namespace ACE.Server.AutoTest
{
    /// <summary>
    /// Non-blocking cache of landblock standing places, so the player's action queue never waits on the world database (the same rule goto npc follows
    /// with <c>WorldWcidPlacements</c>): the first ask for a landblock and realm starts the load on a worker and answers "not yet"; the caller replies PEND
    /// and the runner retries. See <see cref="AutoTestLoadCache{TKey, TValue}"/> for the expiry and failure rules.
    /// </summary>
    internal sealed class AutoTestSpotCache : AutoTestLoadCache<(ushort Landblock, int Realm), IReadOnlyList<AutoTestSpot>>
    {
        public AutoTestSpotCache(Func<ushort, int, IReadOnlyList<AutoTestSpot>> load, Func<long> nowMs = null)
            : base(key => load(key.Landblock, key.Realm), Array.Empty<AutoTestSpot>(),
                  key => $"the standing places of landblock {key.Landblock:X4} (realm {key.Realm})", nowMs)
        {
        }

        /// <summary>True with the spots when they are loaded; false (a load is under way) otherwise.</summary>
        public bool TryGet(ushort landblock, int realm, out IReadOnlyList<AutoTestSpot> spots) => TryGet((landblock, realm), out spots);
    }
}
