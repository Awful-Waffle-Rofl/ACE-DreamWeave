using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Server.QuestTracker;

namespace ACE.Server.AutoTest
{
    /// <summary>One known standing place inside a landblock: a placed instance's cell and origin, ranked by how safe it is to stand on (lower is better).</summary>
    internal readonly record struct AutoTestSpot(uint Cell, float X, float Y, float Z, int Tier);

    internal enum AutoTestSetStatus
    {
        Ok,
        UnknownSet,
        BadIndex,
        NoPlacement,

        /// <summary>The landblock's standing places are still loading; the caller replies PEND and the runner retries.</summary>
        Pending,
    }

    /// <summary>The standing places of one landblock in one realm; false while they are still loading.</summary>
    internal delegate bool AutoTestSpotLookup(ushort landblock, int realm, out IReadOnlyList<AutoTestSpot> spots);

    /// <summary>The outcome of <see cref="AutoTestSetPlan.Resolve"/>. <see cref="Count"/> is the number of landblocks in the set; <see cref="Spot"/> is valid only for <see cref="AutoTestSetStatus.Ok"/>.</summary>
    internal readonly record struct AutoTestSetResult(AutoTestSetStatus Status, int Count, ushort Landblock, AutoTestSpot Spot);

    /// <summary>
    /// The decision behind <c>/test goto set</c>: which landblock of a guide's <c>landblockSets</c> key, and which known standing place in it.
    /// Pure over the guide and a spot source, so the choice is tested without a world database. The caller teleports to the spot in the
    /// guide's realm, which is exactly what the <c>enter</c> detector compares (the landblock, high half of the cell, and <c>Position.RealmID</c>).
    /// </summary>
    internal static class AutoTestSetPlan
    {
        /// <summary>
        /// The rank of a portal's landing position, worse than every <see cref="TierOf"/> tier: it is read only for a landblock with no usable placed instance
        /// (<see cref="AutoTestSpotSource.Compose"/>), where a hub portal's far side is the one place a player is known to arrive.
        /// </summary>
        public const int PortalLandingTier = 4;

        /// <summary>
        /// How safe a placed weenie's position is to stand on, or -1 when it is never used. A lifestone or a vendor is a spot players stand
        /// beside all the time; a non-attackable creature is a placed NPC; an attackable creature is a spawn point on walkable ground; a
        /// chest sits on the floor. Everything else (placed portals, hotspots, pressure plates, switches, doors, fixtures that sit in walls) is skipped:
        /// a portal would carry the character off at once and a wall fixture can be inside geometry. A portal's LANDING position is a different thing, see <see cref="PortalLandingTier"/>.
        /// </summary>
        public static int TierOf(WeenieType type, bool attackable)
        {
            switch (type)
            {
                case WeenieType.LifeStone:
                case WeenieType.Vendor:
                    return 0;

                case WeenieType.Creature:
                case WeenieType.Cow:
                    return attackable ? 2 : 1;

                case WeenieType.Chest:
                    return 3;

                default:
                    return -1;
            }
        }

        /// <summary>The key as typed, matched exactly first and then ignoring case (the guide's own dictionary decides which exist).</summary>
        public static bool TryGetSet(QuestGuide guide, string setKey, out IReadOnlyList<ushort> landblocks)
        {
            landblocks = null;

            if (guide?.LandblockSets == null || string.IsNullOrEmpty(setKey))
                return false;

            if (guide.LandblockSets.TryGetValue(setKey, out landblocks))
                return true;

            foreach (var pair in guide.LandblockSets)
            {
                if (string.Equals(pair.Key, setKey, StringComparison.OrdinalIgnoreCase))
                {
                    landblocks = pair.Value;
                    return true;
                }
            }

            return false;
        }

        /// <summary>A lookup that always answers at once, from a plain function (a test, or the Player's immediate hook).</summary>
        public static AutoTestSpotLookup Immediate(Func<ushort, int, IReadOnlyList<AutoTestSpot>> spotsFor)
            => (ushort landblock, int realm, out IReadOnlyList<AutoTestSpot> spots) => { spots = spotsFor(landblock, realm); return true; };

        /// <param name="lookup">The standing places of one landblock in one realm (<c>landblock, realm</c>); the guide's realm is passed through.</param>
        public static AutoTestSetResult Resolve(QuestGuide guide, string setKey, int index, AutoTestSpotLookup lookup)
        {
            if (!TryGetSet(guide, setKey, out var landblocks) || landblocks.Count == 0)
                return new AutoTestSetResult(AutoTestSetStatus.UnknownSet, 0, 0, default);

            if (index < 0 || index >= landblocks.Count)
                return new AutoTestSetResult(AutoTestSetStatus.BadIndex, landblocks.Count, 0, default);

            var landblock = landblocks[index];

            // Only spots that really lie in that landblock count (a link child can carry a cell of a neighbour), best tier first, then a stable order.
            if (!lookup(landblock, guide.Realm, out var found))
                return new AutoTestSetResult(AutoTestSetStatus.Pending, landblocks.Count, landblock, default);

            var spots = (found ?? Array.Empty<AutoTestSpot>())
                .Where(s => s.Tier >= 0 && (ushort)(s.Cell >> 16) == landblock)
                .OrderBy(s => s.Tier).ThenBy(s => s.Cell).ThenBy(s => s.X).ThenBy(s => s.Y).ThenBy(s => s.Z)
                .ToList();

            if (spots.Count == 0)
                return new AutoTestSetResult(AutoTestSetStatus.NoPlacement, landblocks.Count, landblock, default);

            return new AutoTestSetResult(AutoTestSetStatus.Ok, landblocks.Count, landblock, spots[0]);
        }
    }
}
