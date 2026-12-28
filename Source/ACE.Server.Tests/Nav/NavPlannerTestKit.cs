using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;

namespace ACE.Server.Tests.Nav
{
    /// <summary>
    /// Builders for planner tests. World coordinates are metres on the 192 m landblock grid, so a test can say "a point
    /// 1499 m east of the player" and get exact arithmetic. Outdoor points sit well away from landblocks 0x0007 and 0x01C9;
    /// dungeons are landblocks 0xF000-0xFFFF and the two hubs below.
    /// </summary>
    internal static class NavPlannerTestKit
    {
        public const ushort Hub = 0x0007;
        public const ushort Mines = 0x01C9;

        public static bool IsDungeon(ushort lb) => (lb >> 8) >= 0xF0 || lb == Hub || lb == Mines;

        public static Position Outdoor(double wx, double wy, uint instance = 0)
        {
            var lbx = (int)(wx / 192.0);
            var lby = (int)(wy / 192.0);
            var cell = ((uint)lbx << 24) | ((uint)lby << 16) | 0x0001u;
            return new Position(cell, (float)(wx - lbx * 192.0), (float)(wy - lby * 192.0), 10f, 0, 0, 0, 1, instance);
        }

        public static Position Indoor(ushort landblock, float x, float y, float z = 0f, uint instance = 0) =>
            new Position(((uint)landblock << 16) | 0x0100u, x, y, z, 0, 0, 0, 1, instance);

        /// <summary>A point in one specific cell of a dungeon (<paramref name="cellIndex"/> is the low 16 bits, 0x100 and up).</summary>
        public static Position IndoorCell(ushort landblock, ushort cellIndex, float x, float y, float z = 0f, uint instance = 0) =>
            new Position(((uint)landblock << 16) | cellIndex, x, y, z, 0, 0, 0, 1, instance);

        /// <summary>
        /// A fake cell -> component provider: each (cell, component) pair names one cell, grouped by landblock. A landblock that no pair names is
        /// unavailable (null), like one with no dat.
        /// </summary>
        public static Func<ushort, IReadOnlyDictionary<uint, int>> FakeComponents(params (uint Cell, int Component)[] cells)
        {
            var byLandblock = cells.GroupBy(c => (ushort)(c.Cell >> 16))
                .ToDictionary(g => g.Key, g => (IReadOnlyDictionary<uint, int>)g.ToDictionary(c => c.Cell, c => c.Component));

            return lb => byLandblock.TryGetValue(lb, out var map) ? map : null;
        }

        public static NavGraph Graph(Func<ushort, IReadOnlyDictionary<uint, int>> components, params PortalEdge[] edges) =>
            NavGraph.For(PortalGraph.Build(edges, Array.Empty<UnplacedPortal>()), IsDungeon, components);

        public static uint InstanceOf(ushort realm) => Position.InstanceIDFromVars(realm, 0, false);

        public static PortalEdge Edge(Position from, Position to, string name = "Portal", int minLevel = 0, int maxLevel = 0,
            bool questGated = false, ushort realm = 0, int? destRealm = null, bool ephemeral = false,
            PortalEdgeSource source = PortalEdgeSource.Placed, uint wcid = 1, string questName = null)
        {
            return new PortalEdge(from.Cell, from.PositionX, from.PositionY, from.PositionZ, (ushort)(to.Cell >> 16), to.Cell, wcid, name,
                minLevel, maxLevel, questGated, realm, source, destRealm, ephemeral, to.PositionX, to.PositionY, to.PositionZ, null, questName);
        }

        public static NavGraph Graph(params PortalEdge[] edges) => NavGraph.For(PortalGraph.Build(edges, Array.Empty<UnplacedPortal>()), IsDungeon);

        public static NavPlayerSnapshot Player(Position at, int level = 50, ushort realm = 0, ushort home = 0, params NavRecallOption[] recalls) =>
            new NavPlayerSnapshot(at, realm, level, home, recalls);

        /// <summary>A player who passes the named portal quest gates (and all of them when <paramref name="all"/>).</summary>
        public static NavPlayerSnapshot PlayerPassing(Position at, IEnumerable<string> gates, bool all = false, int level = 50) =>
            new NavPlayerSnapshot(at, 0, level, 0, Array.Empty<NavRecallOption>(), gates == null ? null : new HashSet<string>(gates, StringComparer.Ordinal), all);

        public static NavRecallOption Recall(string name, Position drop, ushort dropRealm = 0, float cast = 14f) =>
            new NavRecallOption(NavStepKind.Recall, name, drop, dropRealm, cast, 0);

        public static NavRecallOption Gem(string name, Position drop, ushort dropRealm = 0, uint wcid = 1000314) =>
            new NavRecallOption(NavStepKind.Gem, name, drop, dropRealm, 0f, wcid);

        public static NavPlan Plan(NavGraph graph, NavPlayerSnapshot player, Position target, ushort targetRealm = 0, bool strict = false,
            NavPlannerStats stats = null) =>
            NavPlanner.Plan(graph, player, target, targetRealm, "Target", NavCostModel.Default, stats, strict);

        public static string Kinds(NavPlan plan) => string.Join(",", plan.Steps.Select(s => s.Kind));

        /// <summary>A deterministic world of the production's rough size, from a fixed seed.</summary>
        public static PortalGraph SyntheticGraph(int seed, int departures, int arrivals, int dungeons, int edges, out List<Position> outdoorPoints,
            out List<Position> dungeonPoints)
        {
            var rng = new Random(seed);
            outdoorPoints = new List<Position>();
            dungeonPoints = new List<Position>();

            Position RandomOutdoor() => Outdoor(rng.Next(50, 240) * 192 + rng.Next(0, 192), rng.Next(50, 240) * 192 + rng.Next(0, 192));

            var dep = Enumerable.Range(0, departures).Select(_ => RandomOutdoor()).ToList();
            var arr = Enumerable.Range(0, arrivals).Select(_ => RandomOutdoor()).ToList();
            var dun = Enumerable.Range(0, dungeons).Select(i => (ushort)(0xF000 + i)).ToList();
            Position InDungeon(ushort lb) => Indoor(lb, rng.Next(10, 150), rng.Next(10, 150), rng.Next(0, 20));

            outdoorPoints.AddRange(dep);
            outdoorPoints.AddRange(arr);
            foreach (var lb in dun)
                dungeonPoints.Add(InDungeon(lb));

            // Mix: outdoor-to-dungeon, dungeon-to-outdoor, plus some outdoor-to-outdoor and dungeon-to-dungeon. Every
            // departure and every arrival is used once.
            var list = new List<PortalEdge>();
            var outToOut = edges / 10;
            var dunToDun = edges / 10;
            var outToDun = departures - outToOut;
            var dunToOut = arrivals - outToOut;
            if (outToDun + outToOut + dunToOut + dunToDun != edges)
                dunToDun = edges - outToDun - outToOut - dunToOut;

            var d = 0;
            var a = 0;
            for (var i = 0; i < outToOut; i++)
                list.Add(Edge(dep[d++], arr[a++], "O2O " + i, destRealm: rng.Next(0, 40) == 0 ? 1 : (int?)null, minLevel: rng.Next(0, 10) == 0 ? rng.Next(1, 60) : 0));
            for (var i = 0; i < outToDun; i++)
                list.Add(Edge(dep[d++], InDungeon(dun[rng.Next(dun.Count)]), "O2D " + i, questGated: rng.Next(0, 25) == 0));
            for (var i = 0; i < dunToOut; i++)
            {
                var lb = dun[rng.Next(dun.Count)];
                list.Add(Edge(InDungeon(lb), arr[a++], "D2O " + i));
            }

            for (var i = 0; i < dunToDun; i++)
                list.Add(Edge(InDungeon(dun[rng.Next(dun.Count)]), InDungeon(dun[rng.Next(dun.Count)]), "D2D " + i));

            return PortalGraph.Build(list, Array.Empty<UnplacedPortal>());
        }
    }
}
