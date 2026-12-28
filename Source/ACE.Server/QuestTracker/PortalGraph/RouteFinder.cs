using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.Pins;

namespace ACE.Server.QuestTracker.Portals
{
    /// <summary>
    /// Backwards search from the target's space along inbound edges, depth cap <see cref="MaxDepth"/>. Pure: no
    /// database, no dat; the dungeon rule is injected.
    ///
    /// A node is a dungeon landblock or the single Outdoor node: every outdoor landblock is one node, because a portal
    /// that drops a player anywhere outdoors lets them walk to any other outdoor spot. That holds on the target side too,
    /// and mid-route: dungeon A to outdoors to dungeon B counts as 2 hops however far apart the two outdoor points are
    /// (the walk between them costs nothing in this model). So every exit that reaches the outdoors is an equally good
    /// first hop here, and the resolver ranks them by where they land relative to the target. An edge between two outdoor
    /// landblocks, or from a dungeon to itself, changes no space and is ignored.
    ///
    /// Ordering: a route with no gated portal beats a gated one even if longer (a gate would stop the player outright),
    /// then fewer hops wins. Among equal routes every first hop is returned.
    /// </summary>
    public static class RouteFinder
    {
        public const int MaxDepth = 4;

        private const int OutdoorNode = 0x10000;

        private const int Clean = 0;
        private const int Gated = 1;

        public static RouteSearchResult Find(PortalGraph graph, ushort targetLandblock, ushort realm, SpaceKey from,
            Func<ushort, bool> isDungeon, int maxDepth = MaxDepth)
        {
            if (graph == null) throw new ArgumentNullException(nameof(graph));
            if (isDungeon == null) throw new ArgumentNullException(nameof(isDungeon));

            var memo = new Dictionary<ushort, bool>();
            bool Shape(ushort lb)
            {
                if (!memo.TryGetValue(lb, out var dungeon))
                    memo[lb] = dungeon = isDungeon(lb);
                return dungeon;
            }

            int NodeOf(uint cell) => PinPlaceRule.IsDungeonCell(cell, Shape) ? (ushort)(cell >> 16) : OutdoorNode;

            // The target is named by its landblock, so there is no cell to ask about: it means the dungeon of that landblock when
            // it has the dungeon shape, which is also right for a north-west corner landblock that has outdoor ground too.
            var target = Shape(targetLandblock) ? targetLandblock : OutdoorNode;
            var player = from.Outdoor ? OutdoorNode : from.Landblock;

            // An edge that lands in another realm (PortalRealm) or in a private copy (PortalInstancing) never reaches a
            // target in this realm's shared world, so it is no route to it.
            var edges = graph.EdgesForRealm(realm)
                .Where(e => e.UsableIn(realm))
                .Select(e => (Edge: e, Src: NodeOf(e.CellId), Dst: NodeOf(e.DestCell)))
                .Where(x => x.Src != x.Dst)
                .ToList();

            // layers[d][node] = best (cleanest) route from node to the target in at most d hops; absent = none.
            var layers = new List<Dictionary<int, int>> { new Dictionary<int, int> { [target] = Clean } };
            for (var d = 1; d <= maxDepth; d++)
            {
                var prev = layers[d - 1];
                var cur = new Dictionary<int, int>(prev);
                foreach (var x in edges)
                {
                    if (!prev.TryGetValue(x.Dst, out var downstream))
                        continue;
                    var v = Math.Max(downstream, x.Edge.Gated ? Gated : Clean);
                    if (!cur.TryGetValue(x.Src, out var existing) || v < existing)
                        cur[x.Src] = v;
                }
                layers.Add(cur);
            }

            if (player == target)
                return RouteSearchResult.Ok(graph, new PortalRoute(Array.Empty<PortalEdge>(), 0, false));

            var shortest = -1;
            for (var d = 1; d <= maxDepth; d++)
                if (layers[d].ContainsKey(player))
                {
                    shortest = d;
                    break;
                }

            // Cleanest route first (even if longer), then the fewest hops.
            foreach (var quality in new[] { Clean, Gated })
            {
                for (var d = 1; d <= maxDepth; d++)
                {
                    if (!layers[d].TryGetValue(player, out var best) || best != quality)
                        continue;

                    var prev = layers[d - 1];
                    var firstHops = edges
                        .Where(x => x.Src == player && prev.TryGetValue(x.Dst, out var down)
                            && Math.Max(down, x.Edge.Gated ? Gated : Clean) == quality)
                        .Select(x => x.Edge)
                        .ToList();

                    return RouteSearchResult.Ok(graph, new PortalRoute(firstHops, d, quality == Gated, shortest));
                }
            }

            var gem = graph.UnplacedTo(targetLandblock).Count > 0;
            return RouteSearchResult.None(graph, gem ? UnreachableReason.GemOrRecall : UnreachableReason.NoRoute);
        }
    }
}
