using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;

using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Server.Entity;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldEvents.Hold;

using log4net;

using Position = ACE.Entity.Position;

namespace ACE.Server.WorldEvents
{
    /// <summary>
    /// Keeps World Events out of house barriers: nothing an event places for players to fight, hit or collect may stand in a
    /// cell a house can close to other players, and a run does not start where much of its arena is such cells.
    ///
    /// WHAT THE BARRIER IS. The client dat carries it, and the physics engine enforces exactly that: an outdoor land cell is
    /// restricted when its landblock's LandblockInfo.RestrictionTables lists it (Physics.Common.Landblock), an indoor cell
    /// when its EnvCell has a RestrictionObj, and ObjCell.check_entry_restrictions then asks that house whether the player
    /// may enter. So the yard (outdoor cells) is covered as well as the rooms. <see cref="HouseCell.HouseCells"/> holds the
    /// restriction tables' entries, so every yard cell, but not the EnvCell restriction of most interiors; it is only the
    /// fallback when no cell dat is loaded.
    ///
    /// OWNERSHIP IS DELIBERATELY IGNORED. An unowned or open house lets everyone in, but an owner can buy it or close it
    /// while a run is up, and the run's objects would then be stuck behind the barrier. Every house cell is avoided.
    ///
    /// THREADING: dat reads are thread safe (DatDatabase.ReadFromDat), and nothing else here is shared state, so this is
    /// called from the start path (under the manager's lock) and from landblock queues alike.
    /// </summary>
    public static class WorldEventHouseBarrier
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>
        /// A run is refused when more than this share of its arena is house cells. In the standard 60 m arena that is about
        /// three 24 m house cells: a mansion's four-cell yard (about 20%) refuses the spot, one or two cottages (about 5%
        /// each) do not, and placement keeps the monsters out of those anyway.
        /// </summary>
        public const double MaxStartShare = 0.15;

        /// <summary>Metres between the sample points <see cref="ArenaShare"/> reads the arena at.</summary>
        public const float ShareSampleStep = 4f;

        /// <summary>The arena radius used when neither the goal nor the theme has one.</summary>
        public const float FallbackArenaRadius = 60f;

        /// <summary>Ring spacing and reach of <see cref="FindOpenSpot"/>, in metres, and the points tried on each ring.</summary>
        public const float OpenSpotStep = 6f;
        public const float OpenSpotReach = 96f;
        public const int OpenSpotBearings = 16;

        /// <summary>Landblocks (high 16 bits) whose dat read has thrown: they are not read again, and each was logged once.</summary>
        private static readonly ConcurrentDictionary<uint, byte> failedLandblocks = new ConcurrentDictionary<uint, byte>();

        /// <summary>True when the cell <paramref name="cellId"/> (a full landblock and cell id) is a house cell.</summary>
        public static bool IsBarrierCell(uint cellId)
        {
            var dat = DatManager.CellDat;

            if (dat == null)
                return HouseCell.HouseCells.ContainsKey(cellId);

            return ReadBarrier(cellId,
                cell => (cell & 0xFFFF) >= 0x100
                    ? dat.ReadFromDat<EnvCell>(cell).RestrictionObj != 0
                    : dat.ReadFromDat<LandblockInfo>((cell & 0xFFFF0000) | 0xFFFE).RestrictionTables.ContainsKey(cell),
                failedLandblocks,
                (cell, ex) => log.Error($"[WORLDEVENT] could not read the house barrier data for cell 0x{cell:X8}; landblock 0x{cell >> 16:X4} uses the built-in house cell table from now on", ex));
        }

        /// <summary>
        /// <paramref name="read"/> the cell, unless its landblock is in <paramref name="failed"/>. A read that throws puts the
        /// landblock there and calls <paramref name="onFirstFailure"/> once; that cell and every later one in the landblock
        /// answer from <see cref="HouseCell.HouseCells"/>.
        /// </summary>
        internal static bool ReadBarrier(uint cellId, Func<uint, bool> read, ConcurrentDictionary<uint, byte> failed,
            Action<uint, Exception> onFirstFailure)
        {
            var landblock = cellId >> 16;

            if (!failed.ContainsKey(landblock))
            {
                try
                {
                    return read(cellId);
                }
                catch (Exception ex)
                {
                    if (failed.TryAdd(landblock, 0))
                        onFirstFailure(cellId, ex);
                }
            }

            return HouseCell.HouseCells.ContainsKey(cellId);
        }

        /// <summary>
        /// True when <paramref name="position"/> stands in a house cell. An outdoor position's cell is computed from its X and
        /// Y, so a caller that moved the point need not have re-addressed it. False for null.
        /// </summary>
        public static bool Blocks(Position position, Func<uint, bool> isBarrierCell = null)
        {
            if (position == null)
                return false;

            var cell = position.Indoors ? position.Cell : position.GetOutdoorCell();

            return (isBarrierCell ?? IsBarrierCell)(cell);
        }

        /// <summary>
        /// The share (0 to 1) of the disc of <paramref name="radius"/> metres around <paramref name="centre"/> that lies on
        /// house cells, sampled every <see cref="ShareSampleStep"/> metres over the world grid, across landblock edges. An
        /// indoor centre has no disc to sample: 1 when its own cell is a house cell, else 0.
        /// </summary>
        public static double ArenaShare(Position centre, float radius, Func<uint, bool> isBarrierCell = null)
        {
            if (centre == null || !(radius > 0f))
                return 0;

            var test = isBarrierCell ?? IsBarrierCell;

            if (centre.Indoors)
                return test(centre.Cell) ? 1 : 0;

            var g = centre.ToGlobal();
            var total = 0;
            var blocked = 0;
            var steps = (int)Math.Floor(radius / ShareSampleStep);

            for (var i = -steps; i <= steps; i++)
            {
                for (var j = -steps; j <= steps; j++)
                {
                    var dx = i * ShareSampleStep;
                    var dy = j * ShareSampleStep;

                    if (dx * dx + dy * dy > radius * radius)
                        continue;

                    var x = g.X + dx;
                    var y = g.Y + dy;
                    var bx = (int)Math.Floor(x / Position.BlockLength);
                    var by = (int)Math.Floor(y / Position.BlockLength);

                    if (bx < 0 || bx > 254 || by < 0 || by > 254)
                        continue;

                    var cellX = (uint)Math.Clamp((int)((x - bx * Position.BlockLength) / Position.CellLength), 0, 7);
                    var cellY = (uint)Math.Clamp((int)((y - by * Position.BlockLength) / Position.CellLength), 0, 7);

                    total++;

                    if (test(((uint)bx << 24) | ((uint)by << 16) | (cellX * 8 + cellY + 1)))
                        blocked++;
                }
            }

            return total == 0 ? 0 : (double)blocked / total;
        }

        /// <summary>
        /// The arena radius of a run, by WorldEvent.BuildArena's rule. The goals with their own radius are read here because
        /// the objective does not exist yet when the start spot is checked: a Battle's is its portal radius plus 20 m
        /// (BattleObjective.ArenaRadius), a Hold goal's is participant_radius when set (HoldObjective.ArenaRadius).
        /// </summary>
        public static float ArenaRadius(SourceThemeDef theme, GoalDef goal, Position anchor,
            Func<GoalDef, WorldEventHoldSettings> holdSettings = null)
        {
            float? goalRadius = null;

            if (goal?.TypeKind == GoalType.Battle && goal.Battle != null)
                goalRadius = (float)(goal.Battle.Radius + 20.0);
            else if (goal?.TypeKind == GoalType.Hold)
                goalRadius = HoldParticipantRadius(goal, holdSettings ?? WorldEventHoldSettingsResolver.Resolve);

            var arena = WorldEvent.BuildArena(theme, goalRadius, anchor);

            return arena?.Radius ?? FallbackArenaRadius;
        }

        private static float? HoldParticipantRadius(GoalDef goal, Func<GoalDef, WorldEventHoldSettings> holdSettings)
        {
            try
            {
                var radius = holdSettings(goal).Number(HoldKeys.ParticipantRadius);

                return radius is double r && double.IsFinite(r) && r > 0 ? (float)r : (float?)null;
            }
            catch (Exception ex)
            {
                log.Warn($"[WORLDEVENT] could not resolve participant_radius for goal '{goal?.Id}'; using the theme's arena", ex);
                return null;
            }
        }

        /// <summary>
        /// Whether a start-spot search may move <paramref name="anchor"/> to the global point (<paramref name="gx"/>,
        /// <paramref name="gy"/>): an arena there passes <see cref="StartRefusal"/>. A point no anchor can be moved to is left
        /// for the search's own rules to judge.
        /// </summary>
        public static bool SpotAllowed(Position anchor, double gx, double gy, float arenaRadius, Func<uint, bool> isBarrierCell = null)
        {
            if (anchor == null)
                return true;

            var spot = new Position(anchor);

            return !WorldEventHoldStartSpotRule.AnchorAt(spot, gx, gy, anchor.PositionZ)
                || StartRefusal(spot, arenaRadius, isBarrierCell) == null;
        }

        /// <summary>
        /// Why a run may not start at <paramref name="anchor"/> with an arena of <paramref name="arenaRadius"/> metres, as
        /// one line for the starter, or null when it may. Read AFTER the goal's start-spot rule, which may have moved the
        /// anchor.
        /// </summary>
        public static string StartRefusal(Position anchor, float arenaRadius, Func<uint, bool> isBarrierCell = null)
        {
            if (anchor == null)
                return null;

            var share = ArenaShare(anchor, arenaRadius, isBarrierCell);

            if (share <= MaxStartShare)
                return null;

            if (anchor.Indoors)
                return "that spot is inside a house barrier; pick a spot away from the houses";

            return string.Format(CultureInfo.InvariantCulture,
                "{0:0}% of the arena there is behind house barriers (limit {1:0}%); pick a spot further from the houses",
                share * 100, MaxStartShare * 100);
        }

        /// <summary>
        /// The nearest point to <paramref name="from"/>, outdoors, that <paramref name="isOpen"/> accepts: rings of
        /// <see cref="OpenSpotBearings"/> points every <see cref="OpenSpotStep"/> metres out to <see cref="OpenSpotReach"/>.
        /// <paramref name="pick"/> (Random.Next(count)) chooses among the accepted points of the first ring that has any, so
        /// several creatures moved off one yard do not stack on one point. The returned point keeps <paramref name="from"/>'s Z
        /// and instance, so the caller snaps it to the ground. Null when no ring has an accepted point.
        /// </summary>
        public static Position FindOpenSpot(Position from, Func<Position, bool> isOpen, Func<int, int> pick)
        {
            if (from == null || isOpen == null)
                return null;

            var origin = new Position(from);

            // A point the terrain snap put inside a building is searched from the land cell under it.
            if (origin.Indoors)
                origin.LandblockId = new ACE.Entity.LandblockId(origin.GetOutdoorCell());

            var open = new List<Position>(OpenSpotBearings);

            for (var distance = OpenSpotStep; distance <= OpenSpotReach; distance += OpenSpotStep)
            {
                for (var i = 0; i < OpenSpotBearings; i++)
                {
                    var bearing = 2.0 * Math.PI * i / OpenSpotBearings;
                    var point = new Position(origin);

                    point.SetPosition(origin.Pos + new System.Numerics.Vector3(
                        (float)(distance * Math.Cos(bearing)), (float)(distance * Math.Sin(bearing)), 0f));

                    if (!point.Indoors && isOpen(point))
                        open.Add(point);
                }

                if (open.Count > 0)
                    return open[pick == null ? 0 : Math.Clamp(pick(open.Count), 0, open.Count - 1)];
            }

            return null;
        }

        /// <summary>
        /// The placement step. <paramref name="candidate"/> (already snapped to the ground) stands as it is when it is not
        /// blocked. Otherwise it is replaced by the nearest open, <paramref name="held"/> point, snapped with
        /// <paramref name="snap"/> and checked again. False, with the candidate unchanged, when there is no such point; an
        /// indoor run (<paramref name="anchorIndoors"/>) has no rings to search, so a blocked candidate is simply refused.
        /// </summary>
        public static bool TryKeepOutside(ref Position candidate, bool anchorIndoors, Func<Position, bool> blocked,
            Func<Position, bool> held, Action<Position> snap, Func<int, int> pick)
        {
            if (!blocked(candidate))
                return true;

            if (anchorIndoors)
                return false;

            var open = FindOpenSpot(candidate, p => !blocked(p) && held(p), pick);

            if (open == null)
                return false;

            snap(open);

            if (blocked(open))
                return false;

            candidate = open;
            return true;
        }
    }
}
