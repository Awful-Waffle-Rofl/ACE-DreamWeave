using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using ACE.Server.Pins;

namespace ACE.Server.QuestTracker.Portals.Nav
{
    /// <summary>
    /// The planner's view of one immutable <see cref="PortalGraph"/>: flat arrays per edge (landing node, landing realm,
    /// world coordinates) and, per realm, the usable departures bucketed by landblock for pruning. Built once per graph
    /// instance and cached; <see cref="PortalGraphCaches.Invalidated"/> drops the cache. Immutable after construction
    /// except for the lazily added per-realm views, which are themselves immutable.
    ///
    /// Node model (see <see cref="NavPlanner"/>): an edge's landing, outdoors or inside a dungeon, is the node with the edge's own index (a
    /// dungeon landing is a node because the walk from it is charged from where the player stands); a dungeon is an id, one per landblock
    /// and component, that names the departures a landing there can walk to.
    ///
    /// COMPONENTS. A dungeon landblock is split into one dungeon id per walkable component (<see cref="NavCellComponents"/>) only when the graph has
    /// an edge that both departs from and lands inside it: that is the only evidence the landblock has rooms joined by a portal alone. Every other
    /// dungeon stays one id (component 0), so a graph with none of those, or with components off, builds exactly the ids it always did.
    /// </summary>
    public sealed class NavGraph
    {
        /// <summary>
        /// The variants built for one PortalGraph (production has two: components on, and off for a request that cannot trust the partition), newest last.
        /// An immutable array swapped under <see cref="buildGate"/>; capped so a test that passes a new provider each time cannot grow it.
        /// </summary>
        private static readonly ConditionalWeakTable<PortalGraph, NavGraph[]> cache = new();

        private const int MaxVariantsPerGraph = 4;
        private static readonly object buildGate = new();

        /// <summary>How many graphs <see cref="For"/> has built (test hook for the single-flight rule).</summary>
        internal static int BuildCount;

        static NavGraph()
        {
            PortalGraphCaches.Invalidated += cache.Clear;
        }

        private readonly ConcurrentDictionary<ushort, RealmView> views = new();

        internal readonly PortalGraph Source;
        internal readonly Func<ushort, bool> IsDungeon;

        /// <summary>The cell -> component provider this graph was built over (null = components off). Part of the cache key, with <see cref="IsDungeon"/>.</summary>
        internal readonly Func<ushort, IReadOnlyDictionary<uint, int>> ComponentsProvider;

        /// <summary>The cells' components; <see cref="NavCellComponents.Off"/> when the provider is null.</summary>
        internal readonly NavCellComponents Cells;

        /// <summary>The landblocks that were split into several dungeon ids (one per walkable component).</summary>
        private readonly HashSet<ushort> splitLandblocks = new();

        /// <summary>The QuestRestriction text of each edge's portal weenie, or null (no gate, or an NPC emote gate that names none).</summary>
        internal readonly string[] GateNames;
        internal readonly PortalEdge[] Edges;

        /// <summary>Index into <see cref="DungeonLandblocks"/> of the dungeon an edge lands in, or -1 when it lands outdoors.</summary>
        internal readonly int[] DstDungeon;

        /// <summary>Index into <see cref="DungeonLandblocks"/> of the dungeon an edge departs from, or -1 when it departs outdoors.</summary>
        internal readonly int[] SrcDungeon;

        /// <summary>World metres of an outdoor landing (0 for a dungeon landing).</summary>
        internal readonly double[] DstX, DstY;

        /// <summary>Index into <see cref="RealmIds"/> of the edge's PortalRealm; -1 when it has none (the player's home realm).</summary>
        internal readonly int[] DestRealm;

        internal readonly bool[] Locked;
        internal readonly ushort[] RealmIds;
        internal readonly Dictionary<ushort, int> RealmIndex = new();
        internal readonly ushort[] DungeonLandblocks;

        /// <summary>The component of each dungeon id (0 for a landblock that is not split).</summary>
        internal readonly int[] DungeonComponents;

        /// <summary>Dungeon id (index into <see cref="DungeonLandblocks"/>) by <see cref="DungeonKey"/>.</summary>
        internal readonly Dictionary<long, int> DungeonIndex = new();

        internal static long DungeonKey(ushort landblock, int component) => ((long)landblock << 32) | (uint)component;

        private readonly Dictionary<PortalEdge, int> idOf = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// The nav graph for <paramref name="graph"/>, built on first use and cached per graph instance. A different
        /// <paramref name="isDungeon"/> delegate for the same graph rebuilds it (tests); production passes one stable rule.
        /// </summary>
        public static NavGraph For(PortalGraph graph, Func<ushort, bool> isDungeon) => For(graph, isDungeon, null);

        /// <param name="components">The cell -> component provider (<see cref="NavCellComponents.FromDat"/> in production); null turns components off. A graph is reused only for the same isDungeon AND the same provider.</param>
        public static NavGraph For(PortalGraph graph, Func<ushort, bool> isDungeon, Func<ushort, IReadOnlyDictionary<uint, int>> components)
        {
            if (graph == null) throw new ArgumentNullException(nameof(graph));
            if (isDungeon == null) throw new ArgumentNullException(nameof(isDungeon));

            if (cache.TryGetValue(graph, out var variants) && Find(variants, isDungeon, components) is { } existing)
                return existing;

            // Single flight: the first plans after startup or @clearcache run concurrently, and each would otherwise build (and
            // classify every dungeon landblock for) its own copy before the cache kept one.
            lock (buildGate)
            {
                if (cache.TryGetValue(graph, out variants) && Find(variants, isDungeon, components) is { } again)
                    return again;

                var built = new NavGraph(graph, isDungeon, components);
                System.Threading.Interlocked.Increment(ref BuildCount);

                var kept = variants == null ? Array.Empty<NavGraph>() : variants.Length >= MaxVariantsPerGraph ? variants[1..] : variants;
                var next = new NavGraph[kept.Length + 1];
                Array.Copy(kept, next, kept.Length);
                next[^1] = built;
                cache.AddOrUpdate(graph, next);
                return built;
            }
        }

        private static NavGraph Find(NavGraph[] variants, Func<ushort, bool> isDungeon, Func<ushort, IReadOnlyDictionary<uint, int>> components)
        {
            foreach (var v in variants)
            {
                if (v.IsDungeon.Equals(isDungeon) && Equals(v.ComponentsProvider, components))
                    return v;
            }

            return null;
        }

        /// <summary>Builds without touching the cache (the build-time probe).</summary>
        internal static NavGraph BuildUncached(PortalGraph graph, Func<ushort, bool> isDungeon, Func<ushort, IReadOnlyDictionary<uint, int>> components = null) => new NavGraph(graph, isDungeon, components);

        /// <summary>Test hook: forget every cached nav graph.</summary>
        internal static void ClearCache() => cache.Clear();

        private NavGraph(PortalGraph graph, Func<ushort, bool> isDungeon, Func<ushort, IReadOnlyDictionary<uint, int>> components)
        {
            Source = graph;
            IsDungeon = isDungeon;
            ComponentsProvider = components;
            Cells = components == null ? NavCellComponents.Off : new NavCellComponents(components);

            var all = graph.AllEdges;
            var n = all.Count;
            Edges = new PortalEdge[n];
            DstDungeon = new int[n];
            SrcDungeon = new int[n];
            DstX = new double[n];
            DstY = new double[n];
            DestRealm = new int[n];
            Locked = new bool[n];
            GateNames = new string[n];

            var realms = new List<ushort>();
            int RealmIdx(int r)
            {
                var id = (ushort)r;
                if (!RealmIndex.TryGetValue(id, out var i))
                {
                    i = realms.Count;
                    realms.Add(id);
                    RealmIndex[id] = i;
                }

                return i;
            }

            var dungeons = new List<ushort>();
            var memo = new Dictionary<ushort, bool>();
            bool Shape(ushort lb)
            {
                if (!memo.TryGetValue(lb, out var d))
                    memo[lb] = d = isDungeon(lb);
                return d;
            }

            bool Dungeon(uint cell) => PinPlaceRule.IsDungeonCell(cell, Shape);

            // A landblock is split only when an edge departs from AND lands inside it, and the cell dat says it really has several components.
            // The decision is permanent for this NavGraph: a provider that fails here reads as one component, so the landblock stays unsplit
            // (today's model) until the graph is rebuilt, even if the dat would answer on the next call. That is the safe direction.
            if (Cells.Enabled)
            {
                foreach (var e in all)
                {
                    if (e.SourceLandblock == e.DestLandblock && Dungeon(e.CellId) && Dungeon(e.DestCell) && !splitLandblocks.Contains(e.SourceLandblock)
                        && Cells.ComponentCount(e.SourceLandblock) > 1)
                        splitLandblocks.Add(e.SourceLandblock);
                }
            }

            var dungeonComponents = new List<int>();

            int DungeonIdx(ushort lb, uint cell)
            {
                var component = splitLandblocks.Contains(lb) ? Cells.ComponentOf(cell) : 0;
                var key = DungeonKey(lb, component);

                if (!DungeonIndex.TryGetValue(key, out var i))
                {
                    i = dungeons.Count;
                    dungeons.Add(lb);
                    dungeonComponents.Add(component);
                    DungeonIndex[key] = i;
                }

                return i;
            }

            RealmIdx(0);
            for (var i = 0; i < n; i++)
            {
                var e = all[i];
                Edges[i] = e;
                idOf[e] = i;
                Locked[i] = e.QuestGated;
                GateNames[i] = e.QuestGated ? e.QuestName : null;
                RealmIdx(e.Realm);

                // A PortalRealm outside the 15-bit realm id range cannot be a real realm: leave the edge out (marked -2).
                if (!e.DestRealm.HasValue)
                    DestRealm[i] = -1;
                else if (e.DestRealm.Value < 0 || e.DestRealm.Value > 0x7FFF)
                    DestRealm[i] = -2;
                else
                    DestRealm[i] = RealmIdx(e.DestRealm.Value);

                SrcDungeon[i] = Dungeon(e.CellId) ? DungeonIdx(e.SourceLandblock, e.CellId) : -1;
                if (Dungeon(e.DestCell))
                {
                    DstDungeon[i] = DungeonIdx(e.DestLandblock, e.DestCell);
                }
                else
                {
                    DstDungeon[i] = -1;
                    DstX[i] = NavPlanner.WorldX(e.DestCell, e.DestX);
                    DstY[i] = NavPlanner.WorldY(e.DestCell, e.DestY);
                }
            }

            RealmIds = realms.ToArray();
            DungeonLandblocks = dungeons.ToArray();
            DungeonComponents = dungeonComponents.ToArray();

            foreach (var id in RealmIds)
                ViewFor(id);
        }

        public int EdgeCount => Edges.Length;
        public int DungeonCount => DungeonLandblocks.Length;

        /// <summary>True when the graph keeps one dungeon id per walkable component of this dungeon landblock.</summary>
        internal bool Splits(ushort landblock) => splitLandblocks.Contains(landblock);

        /// <summary>
        /// True when the cell stands in a split landblock whose partition does not name it. The planner would seat such a player in component 0,
        /// an arbitrary guess; the caller plans that request with components off instead (<see cref="NavRequests.GraphFor"/>).
        /// </summary>
        internal bool StartIsUnmapped(uint cell) =>
            splitLandblocks.Contains((ushort)(cell >> 16)) && !PinPlaceRule.IsCornerOutdoorCell(cell) && !Cells.Knows(cell);

        /// <summary>Whether this cell is in a dungeon, by <see cref="PinPlaceRule.IsDungeonCell"/> over <see cref="IsDungeon"/>.</summary>
        internal bool IsDungeonCell(uint cell) => PinPlaceRule.IsDungeonCell(cell, IsDungeon);

        /// <summary>The component this cell's dungeon id is keyed by: 0 unless its landblock is split.</summary>
        internal int NodeComponentOf(uint cell) => splitLandblocks.Contains((ushort)(cell >> 16)) ? Cells.ComponentOf(cell) : 0;

        // The dat's partition steers the planner only through the dungeon IDS of a split landblock (one per component). Every other dungeon is one
        // id and one connected space exactly as before components existed: on the local dats 43 percent of dungeon landblocks read as several
        // components, many probably cells the walk graph left isolated, and an unreviewed partition must not decide a player's route.

        /// <summary>The distinct quest names that gate an edge of this graph.</summary>
        internal IReadOnlyCollection<string> DistinctGateNames
        {
            get
            {
                var set = new HashSet<string>(StringComparer.Ordinal);
                foreach (var name in GateNames)
                    if (name != null)
                        set.Add(name);
                return set;
            }
        }

        internal RealmView ViewFor(ushort realm) => views.GetOrAdd(realm, r => new RealmView(this, r));

        internal bool TryGetEdgeId(PortalEdge edge, out int id) => idOf.TryGetValue(edge, out id);

        /// <summary>
        /// The departures usable by a player in one realm, from <see cref="PortalGraph.EdgesForRealm"/>. Ephemeral edges are left
        /// out. Outdoor departures sit in a static k-d tree (nodes in preorder, so a child's index is above its parent's; leaves
        /// own a contiguous range of the flat arrays) so the planner can skip whole subtrees that an arrival cannot improve.
        /// </summary>
        internal sealed class RealmView
        {
            private const int LeafSize = 8;

            /// <summary>Outdoor departures in leaf order.</summary>
            public readonly int[] DepEdge;
            public readonly double[] DepX, DepY;
            public readonly int[] DepMinLevel, DepMaxLevel;

            /// <summary>Tree nodes: tight bounding box in world metres, children (-1 on a leaf), parent (-1 on the root), leaf range.</summary>
            public readonly int NodeCount;
            public readonly double[] MinX, MaxX, MinY, MaxY;
            public readonly int[] Left, Right, Parent, Start, Count;

            /// <summary>Departures from each dungeon (indexed like <see cref="DungeonLandblocks"/>); null when none.</summary>
            public readonly int[][] DungeonDeps;

            public RealmView(NavGraph g, ushort realm)
            {
                var list = g.Source.EdgesForRealm(realm);
                var outdoor = new List<int>();
                var dungeonLists = new List<int>[g.DungeonLandblocks.Length];

                foreach (var edge in list)
                {
                    if (edge.Ephemeral || !g.idOf.TryGetValue(edge, out var id) || g.DestRealm[id] == -2)
                        continue;

                    var sd = g.SrcDungeon[id];
                    if (sd >= 0)
                        (dungeonLists[sd] ??= new List<int>()).Add(id);
                    else
                        outdoor.Add(id);
                }

                DungeonDeps = new int[dungeonLists.Length][];
                for (var i = 0; i < dungeonLists.Length; i++)
                    DungeonDeps[i] = dungeonLists[i]?.ToArray();

                var n = outdoor.Count;
                var order = outdoor.ToArray();
                var xs = new double[g.Edges.Length];
                var ys = new double[g.Edges.Length];
                foreach (var id in order)
                {
                    xs[id] = NavPlanner.WorldX(g.Edges[id].CellId, g.Edges[id].X);
                    ys[id] = NavPlanner.WorldY(g.Edges[id].CellId, g.Edges[id].Y);
                }

                var maxNodes = n + 8; // a binary tree with leaves of at least LeafSize / 2 entries has well under n nodes
                MinX = new double[maxNodes];
                MaxX = new double[maxNodes];
                MinY = new double[maxNodes];
                MaxY = new double[maxNodes];
                Left = new int[maxNodes];
                Right = new int[maxNodes];
                Parent = new int[maxNodes];
                Start = new int[maxNodes];
                Count = new int[maxNodes];

                var count = 0;
                if (n > 0)
                    Build(order, xs, ys, 0, n, -1, ref count);
                NodeCount = count;

                DepEdge = order;
                DepX = new double[n];
                DepY = new double[n];
                DepMinLevel = new int[n];
                DepMaxLevel = new int[n];
                for (var i = 0; i < n; i++)
                {
                    var e = g.Edges[order[i]];
                    DepX[i] = xs[order[i]];
                    DepY[i] = ys[order[i]];
                    DepMinLevel[i] = e.MinLevel;
                    DepMaxLevel[i] = e.MaxLevel;
                }
            }

            private int Build(int[] order, double[] xs, double[] ys, int lo, int hi, int parent, ref int count)
            {
                var node = count++;
                double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
                for (var i = lo; i < hi; i++)
                {
                    var x = xs[order[i]];
                    var y = ys[order[i]];
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }

                MinX[node] = minX;
                MaxX[node] = maxX;
                MinY[node] = minY;
                MaxY[node] = maxY;
                Parent[node] = parent;
                Start[node] = lo;
                Count[node] = hi - lo;
                Left[node] = Right[node] = -1;

                if (hi - lo <= LeafSize)
                    return node;

                // split the longer axis at the median; ties on the key fall back to the edge id so the order is deterministic
                var byX = maxX - minX >= maxY - minY;
                var coords = byX ? xs : ys;
                Array.Sort(order, lo, hi - lo, Comparer<int>.Create((a, b) =>
                {
                    var c = coords[a].CompareTo(coords[b]);
                    return c != 0 ? c : a.CompareTo(b);
                }));

                var mid = lo + (hi - lo) / 2;
                Left[node] = Build(order, xs, ys, lo, mid, node, ref count);
                Right[node] = Build(order, xs, ys, mid, hi, node, ref count);
                return node;
            }
        }
    }
}
