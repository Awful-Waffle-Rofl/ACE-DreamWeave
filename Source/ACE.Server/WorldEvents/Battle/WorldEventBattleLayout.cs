using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.WorldEvents.Hold;

namespace ACE.Server.WorldEvents.Battle
{
    /// <summary>
    /// World Events Battle P3: the mirrored portal geometry. A Battle has six portals, one large and two medium per side,
    /// mirrored across the anchor: the large portals stand at bearings 270 and 90 at radius R from the anchor, and each
    /// side's two mediums stand +/-30 degrees around that side's large one, at the same R. R is validated to
    /// <see cref="MinRadius"/> to <see cref="MaxRadius"/> metres so the two sides (about 2R apart) stay inside the 96 m
    /// monster chase limit.
    ///
    /// This is a producer of explicit portal spots for <see cref="WorldEventSpawnArea.Plan(System.Collections.Generic.IReadOnlyList{WorldEventHoldRules.RingOffset}, System.Collections.Generic.IReadOnlyList{PortalRequest}, double, Defs.ClearAreaDef, System.Collections.Generic.IReadOnlyList{AreaObstacle}, System.Func{double, double, bool})"/>
    /// (Hold's even ring is the other producer). The rules, all in the request flags:
    ///   * both large portals are Required: an anchor passes only if both pass the ground checks;
    ///   * no portal is shifted (the geometry is the point), so a blocked one is skipped, not moved;
    ///   * the two mediums that mirror each other across the north-south axis (bearing b and 360 - b: 300 and 60, 240 and 120)
    ///     share a pair id: when one is skipped the other is dropped too, so the result is 6, 4 or 2 portals and the two
    ///     sides always keep the same relative shape;
    ///   * path checks run from each portal to the anchor (a Battle has no knights, so the path target is the centre);
    ///   * the Required larges are the only minimum: ClearAreaDef.MinPortals does not apply to a Battle (the caller's def is not touched).
    /// Pure over an <see cref="IWorldEventLandscape"/>; nothing here reads a physics landblock.
    /// </summary>
    public static class WorldEventBattleLayout
    {
        /// <summary>The default distance of every portal from the anchor, in metres.</summary>
        public const double DefaultRadius = 27;

        /// <summary>The smallest allowed radius, in metres.</summary>
        public const double MinRadius = 20;

        /// <summary>The largest allowed radius, in metres: 2 x 30 m = 60 m between the sides, well under <see cref="MaxChaseMetres"/>.</summary>
        public const double MaxRadius = 30;

        /// <summary>The monster chase limit the sides must stay inside, in metres (Creature.MaxChaseRange, 96).</summary>
        public const double MaxChaseMetres = ACE.Server.WorldObjects.Creature.MaxChaseRange;

        /// <summary>How far each medium portal stands either side of its large one, in degrees (at least <see cref="WorldEventSpawnArea.MinPortalSeparationDegrees"/>).</summary>
        public const double MediumOffsetDegrees = 30;

        /// <summary>Bearing of the western (first) side's large portal.</summary>
        public const double WestBearing = 270;

        /// <summary>Bearing of the eastern side's large portal.</summary>
        public const double EastBearing = 90;

        /// <summary>How far inside each portal monsters appear, in metres (the same as the Hold default).</summary>
        public const double Inset = 2;

        /// <summary>Null when <paramref name="radius"/> is a usable radius; otherwise why not.</summary>
        public static string Validate(double radius)
        {
            if (!double.IsFinite(radius) || radius < MinRadius || radius > MaxRadius)
                return $"battle portal radius {radius:0.##} m is outside {MinRadius:0} to {MaxRadius:0} m";

            return null;
        }

        /// <summary>
        /// The six portal spots at <paramref name="radius"/>, in order: west large, east large, then each medium with its
        /// mirror across the north-south axis next to it (pair ids 0 = larges, 1 = 300 and 60, 2 = 240 and 120).
        /// </summary>
        public static List<PortalRequest> Requests(double radius)
        {
            var error = Validate(radius);

            if (error != null)
                throw new ArgumentOutOfRangeException(nameof(radius), error);

            return new List<PortalRequest>
            {
                Large(WestBearing, radius, 0),
                Large(EastBearing, radius, 0),
                Medium(WestBearing + MediumOffsetDegrees, radius, 1),
                Medium(EastBearing - MediumOffsetDegrees, radius, 1),
                Medium(WestBearing - MediumOffsetDegrees, radius, 2),
                Medium(EastBearing + MediumOffsetDegrees, radius, 2)
            };
        }

        private static PortalRequest Large(double bearing, double radius, int pair) =>
            new PortalRequest { Bearing = Wrap(bearing), Radius = radius, Role = PortalRole.Large, PairId = pair, Required = true, Shiftable = false };

        private static PortalRequest Medium(double bearing, double radius, int pair) =>
            new PortalRequest { Bearing = Wrap(bearing), Radius = radius, Role = PortalRole.Medium, PairId = pair, Required = false, Shiftable = false };

        private static double Wrap(double bearing) => (bearing % 360 + 360) % 360;

        /// <summary>The distance between the two sides' large portals, in metres.</summary>
        public static double SideSeparation(double radius) => 2 * radius;

        /// <summary>
        /// The check at one anchor (anchor-relative obstacles and ground). An invalid <paramref name="radius"/> fails the plan
        /// with the reason rather than throwing.
        /// </summary>
        public static WorldEventAreaPlan Plan(double radius, Defs.ClearAreaDef def, IReadOnlyList<AreaObstacle> obstacles, Func<double, double, bool> groundOk)
        {
            var error = Validate(radius);

            if (error != null)
                return new WorldEventAreaPlan { Why = error };

            return WorldEventSpawnArea.Plan(Array.Empty<WorldEventHoldRules.RingOffset>(), Requests(radius), Inset, def, obstacles, groundOk);
        }

        /// <summary>How far around an anchor the obstacles matter: the portal radius plus its clearance, plus 10 m (no shifting, so no shift allowance).</summary>
        public static double Reach(double radius, Defs.ClearAreaDef def) => radius + (def?.PortalClearance ?? new Defs.ClearAreaDef().PortalClearance) + 10;

        /// <summary>The check at the global point (<paramref name="gx"/>, <paramref name="gy"/>) over <paramref name="landscape"/>.</summary>
        public static WorldEventAreaPlan CheckAt(IWorldEventLandscape landscape, double gx, double gy, double radius, Defs.ClearAreaDef def)
        {
            var error = Validate(radius);

            if (error != null)
                return new WorldEventAreaPlan { Why = error };

            return WorldEventSpawnArea.CheckAt(landscape, gx, gy, Array.Empty<WorldEventHoldRules.RingOffset>(), Requests(radius), Inset, def, Reach(radius, def));
        }

        /// <summary>
        /// The clear-area search from the global point: the point itself first, then the nearest open spot within
        /// <paramref name="def"/>.SearchRadius (the same search Hold uses, <see cref="WorldEventSpawnArea.Search"/>). False with
        /// <paramref name="why"/> when no anchor passes.
        /// </summary>
        public static bool TrySearch(IWorldEventLandscape landscape, double gx, double gy, double radius, Defs.ClearAreaDef def,
            out WorldEventAreaPlan plan, out double atX, out double atY, out string why, Func<double, double, bool> accept = null)
        {
            def ??= new Defs.ClearAreaDef();

            return WorldEventSpawnArea.Search(landscape, gx, gy, def, (x, y) => CheckAt(landscape, x, y, radius, def), out plan, out atX, out atY, out why, accept);
        }
    }
}
