using System;

using ACE.Server.Entity;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldEvents.Hold;
using ACE.Server.WorldEvents.Objectives;

using log4net;

namespace ACE.Server.WorldEvents.Battle
{
    /// <summary>
    /// World Events Battle P3: where a Battle may really start. The Hold start-spot search over the client dat only
    /// (<see cref="WorldEventDatLandscape"/>, no physics landblock, same threading rules as <see cref="WorldEventHoldStartSpotRule"/>),
    /// asking <see cref="WorldEventBattleLayout"/> instead of the knights' ring: the asked anchor, else the nearest open spot
    /// within clearArea.searchRadius, needs both large portals to pass. The passing plan is left on
    /// <see cref="WorldEventComposition.AreaPlan"/> and the anchor is moved in place.
    ///
    /// Unlike Hold this rule REFUSES the start when no anchor passes: a Battle's geometry is symmetric by definition, so
    /// "stand as asked" would place portals nobody checked. Wired in by WorldEventObjectiveFactory.StartSpotRuleFor for a Battle goal, which
    /// supplies <paramref name="radius"/> and <paramref name="clearArea"/> from its battle block.
    /// </summary>
    public sealed class WorldEventBattleStartSpotRule : IWorldEventStartSpotRule
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(WorldEventBattleStartSpotRule));

        private readonly Func<IWorldEventLandscape> landscape;
        private readonly double radius;
        private readonly ClearAreaDef clearArea;
        private readonly Func<uint, bool> isBarrierCell;

        /// <param name="landscape">The ground reader (a fresh one per resolve); null = the dat landscape.</param>
        /// <param name="radius">The portal radius R in metres, validated by <see cref="WorldEventBattleLayout.Validate"/> on every resolve.</param>
        /// <param name="clearArea">Clearances and the search radius; null = the ClearAreaDef defaults.</param>
        /// <param name="isBarrierCell">The house cell lookup; null = <see cref="WorldEventHouseBarrier.IsBarrierCell"/>.</param>
        public WorldEventBattleStartSpotRule(Func<IWorldEventLandscape> landscape = null, double radius = WorldEventBattleLayout.DefaultRadius, ClearAreaDef clearArea = null,
            Func<uint, bool> isBarrierCell = null)
        {
            this.isBarrierCell = isBarrierCell;
            this.landscape = landscape ?? (() => new WorldEventDatLandscape());
            this.radius = radius;
            this.clearArea = clearArea ?? new ClearAreaDef();
        }

        public bool TryResolve(WorldEventComposition composition, WorldEventRequest request, out string error)
        {
            error = WorldEventBattleLayout.Validate(radius);

            if (error != null)
                return false;

            var anchor = composition?.AnchorPosition;

            // Nothing that can be checked: an indoor anchor has no terrain to search.
            if (anchor == null || anchor.Indoors)
                return true;

            var land = landscape();
            var g = anchor.ToGlobal();

            // The search may not move the start onto ground a house barrier would refuse.
            var arena = WorldEventHouseBarrier.ArenaRadius(composition.Source, composition.Goal, anchor);

            if (!WorldEventBattleLayout.TrySearch(land, g.X, g.Y, radius, clearArea, out var plan, out var ax, out var ay, out var why,
                    (x, y) => WorldEventHouseBarrier.SpotAllowed(anchor, x, y, arena, isBarrierCell)))
            {
                // Barriers are the reason when the same search without them would have found a spot.
                error = WorldEventBattleLayout.TrySearch(land, g.X, g.Y, radius, clearArea, out _, out _, out _, out _)
                    ? "the only clear ground for a battle's mirrored portals is behind house barriers; pick a spot further from the houses"
                    : $"no clear ground for a battle's mirrored portals: {why}";
                log.Warn($"[WORLDEVENT] battle start: the asked spot {anchor.ToLOCString()} failed ({why}); refused: {error}");
                return false;
            }

            var before = anchor.ToLOCString();
            var z = land.TerrainZ(ax, ay) ?? anchor.PositionZ;

            if (!WorldEventHoldStartSpotRule.AnchorAt(anchor, ax, ay, z))
            {
                error = "no clear ground for a battle's mirrored portals: the spot found lies outside the world grid";
                log.Warn($"[WORLDEVENT] battle start: the spot found for {before} could not hold an anchor; refused");
                return false;
            }

            composition.AreaPlan = plan;

            var moved = Math.Sqrt((ax - g.X) * (ax - g.X) + (ay - g.Y) * (ay - g.Y));

            if (moved > WorldEventHoldStartSpotRule.RenameDistance)
                composition.Anchor = WorldEventHoldStartSpotRule.Renamed(composition.Anchor, WorldEventTownIndex.Describe(anchor, WorldEventTownIndex.Towns ?? Array.Empty<WorldEventTown>()));

            log.Info($"[WORLDEVENT] battle start spot: {before} -> {anchor.ToLOCString()} moved={moved:0} m portals={plan.Portals.Count} skipped={plan.Skipped}" +
                     (plan.Notes.Count > 0 ? " notes=" + string.Join("; ", plan.Notes) : ""));

            return true;
        }
    }
}
