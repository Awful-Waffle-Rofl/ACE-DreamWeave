using System;
using System.Collections.Generic;

using ACE.Entity;

namespace ACE.Server.QuestTracker.Portals.Nav
{
    /// <summary>
    /// Weighted route planner over a <see cref="NavGraph"/>. Pure: no database, no dat (the dungeon rule is injected through
    /// <see cref="NavGraph.For"/>), no clock.
    ///
    /// STATES are (node, realm). Nodes: the landing of each edge (outdoors or inside a dungeon), the start, one drop node per
    /// recall, and the target. Walk legs exist from an outdoor arrival (the start, a recall drop or an edge landing) to an outdoor
    /// departure or to the target, in 2D world metres. A DUNGEON arrival (an edge landing or a recall drop inside a dungeon) walks to each
    /// departure of its dungeon, or to the target when the target is in it, on the 3D straight line: the landing is part of the state, so
    /// the walk is charged from where the player actually stands (a dungeon is not one free node). The first leg from a dungeon START to its
    /// exit is the same 3D line. Recalls and gems are seeded as the first step only.
    ///
    /// REALMS follow the server: a recall lands in its own <see cref="NavRecallOption.DropRealm"/>; an edge with a
    /// PortalRealm lands in that realm; an edge with none lands in the player's HOME realm (Portal.ResolvePortalDestination),
    /// which is not the current realm. A route must end in the target's realm, and may cross realms to get there (a portal with a
    /// PortalRealm, a recall that drops in the target's realm); a target in another realm than the player's gets a route when the graph has one,
    /// else the plan is OtherRealm. Departures are read from the realm the player is in at that point of the route.
    /// With <c>strict</c> every state outside the player's current realm is pruned (the model that ignores home realms), so a target
    /// in another realm is OtherRealm at once.
    ///
    /// COST: walked metres (inside a dungeon too, as the 3D straight line from the landing), plus <see cref="NavCostModel.PortalHopMetres"/> per portal or NPC teleport, plus
    /// <see cref="NavCostModel.LockedPenaltyMetres"/> per quest-gated portal, plus <see cref="NavCostModel.RecallCost"/> for the
    /// first-step recall. Ties go to the route with fewer steps. Costs are held as whole millimetres so a tie is exact.
    /// Dijkstra with an early exit when the target is popped; outdoor departures are bucketed by landblock and a bucket is
    /// skipped when cost so far plus the distance to its box plus one hop already exceeds the best known target cost.
    /// </summary>
    public static class NavPlanner
    {
        private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        private const double Mm = 1000.0;

        // 192 m per landblock, as QuestPinResolver ranks portals by distance.
        public static double WorldX(uint cell, float x) => ((cell >> 24) & 0xFF) * 192.0 + x;
        public static double WorldY(uint cell, float y) => ((cell >> 16) & 0xFF) * 192.0 + y;

        private static long ToMm(double metres) => (long)(metres * Mm + 0.5);

        /// <summary>
        /// Most states one query may settle, as a multiple of the states in its search space plus a constant. Dijkstra over non-negative costs
        /// settles each state at most once, so a query that goes past this has a cost bug (the model clamps its inputs; this is the belt over
        /// those braces) and ends as NoRoute rather than spinning a thread.
        /// </summary>
        public const int PopLimitPerState = 2;

        public const int PopLimitConstant = 1000;

        private static int capLogged;

        /// <param name="popLimit">Test seam: the most states to settle; 0 (the default) means <see cref="PopLimitPerState"/> times the state count plus <see cref="PopLimitConstant"/>.</param>
        public static NavPlan Plan(NavGraph graph, NavPlayerSnapshot player, Position target, ushort targetRealm, string targetLabel,
            NavCostModel model, NavPlannerStats stats = null, bool strict = false, long popLimit = 0)
        {
            if (graph == null) throw new ArgumentNullException(nameof(graph));
            if (player == null) throw new ArgumentNullException(nameof(player));
            if (target == null) throw new ArgumentNullException(nameof(target));
            model ??= NavCostModel.Default;
            stats?.Reset();

            if (strict && player.Realm != targetRealm)
                return new NavPlan(NavClearReason.OtherRealm, Array.Empty<NavStep>(), 0);

            var search = new Search(graph, player, target, targetRealm, targetLabel, model, stats, strict);
            var plan = search.Run(popLimit);

            // The search ran to the end and never reached the target's realm: say so, rather than "no route". A search that was cut off by the
            // settle cap proved nothing about the realm, so it stays NoRoute.
            if (plan.Outcome == NavClearReason.NoRoute && !search.Aborted && player.Realm != targetRealm)
                return new NavPlan(NavClearReason.OtherRealm, Array.Empty<NavStep>(), 0);

            return plan;
        }

        private sealed class Search
        {
            private readonly NavGraph g;
            private readonly NavPlayerSnapshot player;
            private readonly Position target;
            private readonly string targetLabel;
            private readonly NavPlannerStats stats;
            private readonly bool strict;
            private readonly int level;
            private readonly long hopMm, lockedMm;
            private readonly NavCostModel model;

            // realms
            private readonly List<ushort> realmIds;
            private readonly int realmCount, playerRealmIdx, homeRealmIdx, targetRealmIdx;
            private readonly NavGraph.RealmView[] views;

            // nodes: [0,E) edge landings (outdoors or inside a dungeon), then target, start, recall drops. A dungeon is an id (the index of
            // its landblock and component in the graph, or past the graph's own for one the graph has no edge for), not a node: the landing is.
            private readonly int edgeCount;
            private readonly int dungeonTotal;
            private readonly int targetNode, startNode, dropBase;
            private readonly List<ushort> extraDungeons = new();
            private readonly Dictionary<long, int> dungeonIdOf = new();
            private readonly bool startDungeon;
            private readonly bool targetDungeon;
            private readonly int targetDungeonId;
            private readonly double targetX, targetY;
            private readonly double[] extraX, extraY; // start, then each recall drop

            private readonly long[] dist;
            private readonly int[] steps;
            private readonly int[] parent;
            private readonly int[] via;
            private readonly PriorityQueue<int, (long, int)> queue = new();
            private int goal = -1;

            public Search(NavGraph graph, NavPlayerSnapshot player, Position target, ushort targetRealm, string targetLabel,
                NavCostModel model, NavPlannerStats stats, bool strict)
            {
                g = graph;
                this.player = player;
                this.target = target;
                this.targetLabel = targetLabel;
                this.model = model;
                this.stats = stats;
                this.strict = strict;
                level = player.Level;
                hopMm = ToMm(model.PortalHopMetres);
                lockedMm = ToMm(NavCostModel.LockedPenaltyMetres);

                var recalls = player.Recalls ?? Array.Empty<NavRecallOption>();

                realmIds = new List<ushort>(g.RealmIds);
                int RealmIdx(ushort r)
                {
                    if (g.RealmIndex.TryGetValue(r, out var gi))
                        return gi;
                    var at = realmIds.IndexOf(r);
                    if (at >= 0)
                        return at;
                    realmIds.Add(r);
                    return realmIds.Count - 1;
                }

                playerRealmIdx = RealmIdx(player.Realm);
                homeRealmIdx = RealmIdx(player.HomeRealm);
                targetRealmIdx = RealmIdx(targetRealm);
                var dropRealmIdx = new int[recalls.Count];
                for (var i = 0; i < recalls.Count; i++)
                    dropRealmIdx[i] = RealmIdx(recalls[i].DropRealm);
                realmCount = realmIds.Count;
                this.dropRealmIdx = dropRealmIdx;
                views = new NavGraph.RealmView[realmCount];
                departureStates = new DepartureState[realmCount];

                edgeCount = g.EdgeCount;
                foreach (var kv in g.DungeonIndex)
                    dungeonIdOf[kv.Key] = kv.Value;
                dungeonTotal = g.DungeonCount;

                // A dungeon is an id per (landblock, component); a landblock the graph does not split has only component 0.
                int DungeonId(uint cell)
                {
                    var key = NavGraph.DungeonKey((ushort)(cell >> 16), g.NodeComponentOf(cell));
                    if (dungeonIdOf.TryGetValue(key, out var n))
                        return n;
                    extraDungeons.Add((ushort)(cell >> 16));
                    n = dungeonTotal + extraDungeons.Count - 1;
                    dungeonIdOf[key] = n;
                    return n;
                }

                targetDungeon = g.IsDungeonCell(target.Cell);
                targetDungeonId = targetDungeon ? DungeonId(target.Cell) : -1;
                targetX = WorldX(target.Cell, target.PositionX);
                targetY = WorldY(target.Cell, target.PositionY);

                startDungeon = g.IsDungeonCell(player.Location.Cell);
                startDungeonId = startDungeon ? DungeonId(player.Location.Cell) : -1;

                dropDungeonId = new int[recalls.Count];
                for (var i = 0; i < recalls.Count; i++)
                {
                    dropDungeonId[i] = g.IsDungeonCell(recalls[i].Drop.Cell) ? DungeonId(recalls[i].Drop.Cell) : -1;
                }

                targetNode = edgeCount;
                startNode = edgeCount + 1;
                dropBase = edgeCount + 2;
                var nodes = dropBase + recalls.Count;

                extraX = new double[1 + recalls.Count];
                extraY = new double[1 + recalls.Count];
                extraX[0] = WorldX(player.Location.Cell, player.Location.PositionX);
                extraY[0] = WorldY(player.Location.Cell, player.Location.PositionY);
                for (var i = 0; i < recalls.Count; i++)
                {
                    extraX[1 + i] = WorldX(recalls[i].Drop.Cell, recalls[i].Drop.PositionX);
                    extraY[1 + i] = WorldY(recalls[i].Drop.Cell, recalls[i].Drop.PositionY);
                }

                var states = nodes * realmCount;
                if (stats != null)
                    stats.StateCount = states;
                dist = new long[states];
                steps = new int[states];
                parent = new int[states];
                via = new int[states];
                Array.Fill(dist, long.MaxValue);
            }

            private readonly int[] dropRealmIdx;
            private readonly int[] dropDungeonId;
            private readonly int startDungeonId;

            private int State(int node, int realm) => node * realmCount + realm;

            private NavGraph.RealmView View(int realm) => views[realm] ??= g.ViewFor(realmIds[realm]);

            private bool Relax(int state, long cost, int stepCount, int from, int how)
            {
                if (cost > dist[state] || (cost == dist[state] && stepCount >= steps[state]))
                    return false;

                dist[state] = cost;
                steps[state] = stepCount;
                parent[state] = from;
                via[state] = how;
                queue.Enqueue(state, (cost, stepCount));
                return true;
            }

            /// <summary>The state an edge lands in when taken from a state in the player's route; false when it is pruned.</summary>
            private bool Landing(int edge, int fromRealm, out int node, out int realm)
            {
                node = edge;
                var dr = g.DestRealm[edge];
                realm = dr >= 0 ? dr : homeRealmIdx;

                // The server refuses a portal that leads from one realm copy of a landblock to another realm copy of the SAME landblock
                // (Portal.cs, InstanceRouting.IsPersistentSameLandblockRealmHop: the client would draw a blend of both). Ephemeral edges never
                // reach the graph, so every state here is persistent and a realm difference is an instance difference.
                if (realm != fromRealm && g.Edges[edge].SourceLandblock == g.Edges[edge].DestLandblock)
                    return false;

                return !strict || realm == playerRealmIdx;
            }

            /// <summary>True when <see cref="Run"/> stopped at the settle cap instead of exhausting the search space.</summary>
            public bool Aborted { get; private set; }

            public NavPlan Run(long popLimit)
            {
                var targetState = State(targetNode, targetRealmIdx);
                var recalls = player.Recalls ?? Array.Empty<NavRecallOption>();

                // seed: the start
                if (startDungeon)
                    SeedFromDungeonStart(targetState);
                else
                    Relax(State(startNode, playerRealmIdx), 0, 0, -1, -1);

                // seed: each recall or gem, the first step only
                for (var i = 0; i < recalls.Count; i++)
                {
                    var opt = recalls[i];
                    if (strict && dropRealmIdx[i] != playerRealmIdx)
                        continue;

                    var cost = ToMm(model.RecallCost(opt.CastSeconds));
                    Relax(State(dropBase + i, dropRealmIdx[i]), cost, 1, -1, -2 - i);
                }

                var limit = popLimit > 0 ? popLimit : (long)PopLimitPerState * dist.Length + PopLimitConstant;
                var settled = 0L;

                while (queue.TryDequeue(out var s, out var pr))
                {
                    if (pr.Item1 != dist[s] || pr.Item2 != steps[s])
                        continue; // stale entry

                    if (stats != null)
                        stats.StatesPopped++;

                    if (++settled > limit)
                    {
                        if (System.Threading.Interlocked.Exchange(ref capLogged, 1) == 0)
                            Log.Warn($"Nav planner stopped after settling {limit} states in a space of {dist.Length}: a cost it was given must be negative or non-finite. Answering NoRoute (logged once per process).");

                        Aborted = true;
                        return new NavPlan(NavClearReason.NoRoute, Array.Empty<NavStep>(), 0);
                    }

                    var node = s / realmCount;
                    var realm = s - node * realmCount;
                    if (node == targetNode)
                    {
                        goal = s;
                        break;
                    }

                    if (node < edgeCount)
                    {
                        var dd = g.DstDungeon[node];
                        if (dd >= 0)
                        {
                            var landed = g.Edges[node];
                            ExpandDungeon(s, dd, realm, landed.DestX, landed.DestY, landed.DestZ, targetState);
                        }
                        else
                            ExpandOutdoor(s, node, realm, targetState);
                    }
                    else if (node >= dropBase && dropDungeonId[node - dropBase] >= 0)
                    {
                        var drop = recalls[node - dropBase].Drop;
                        ExpandDungeon(s, dropDungeonId[node - dropBase], realm, drop.PositionX, drop.PositionY, drop.PositionZ, targetState);
                    }
                    else
                        ExpandOutdoor(s, node, realm, targetState);
                }

                if (goal < 0)
                    return new NavPlan(NavClearReason.NoRoute, Array.Empty<NavStep>(), 0);

                return Reconstruct();
            }

            /// <summary>The player starts in a dungeon: the first leg to an exit (or the target, when it is in this dungeon) is the 3D straight line.</summary>
            private void SeedFromDungeonStart(int targetState)
            {
                var loc = player.Location;
                var deps = View(playerRealmIdx).DungeonDeps;
                var di = startDungeonId < dungeonTotal ? startDungeonId : -1;

                // The straight walk needs the target in the same dungeon id: in a split landblock an id is one component, so a target in
                // another component is behind a portal; an unsplit landblock is one id and one connected space, exactly as before components.
                if (targetDungeon && targetDungeonId == startDungeonId && targetRealmIdx == playerRealmIdx)
                    Relax(targetState, ToMm(Dist3(loc.PositionX, loc.PositionY, loc.PositionZ, target.PositionX, target.PositionY, target.PositionZ)), 1, -1, -1);

                if (di < 0 || deps[di] == null)
                    return;

                foreach (var e in deps[di])
                {
                    if (!LevelOk(g.Edges[e].MinLevel, g.Edges[e].MaxLevel) || !Landing(e, playerRealmIdx, out var node, out var realm))
                        continue;

                    var edge = g.Edges[e];

                    // deps[di] holds only the departures of the player's own node, so in a split landblock a departure in another component is not here.
                    var walk = Dist3(loc.PositionX, loc.PositionY, loc.PositionZ, edge.X, edge.Y, edge.Z);
                    var cost = ToMm(walk) + hopMm + LockCost(e);
                    Relax(State(node, realm), cost, 1, -1, e);
                }
            }

            /// <summary>What taking edge <paramref name="e"/> adds for its quest gate, in mm.</summary>
            private long LockCost(int e) => g.Locked[e] && !GatePassed(e) ? lockedMm : 0;

            /// <summary>
            /// The player passes edge <paramref name="e"/>'s quest gate: they ignore portal restrictions, or hold the gate's quest (HasQuest and not
            /// CanSolve, answered on the player thread into the snapshot). An NPC emote gate is a flow gate, not a portal restriction, so it is
            /// never passed this way. An edge whose source rows carried no quest name stays gated.
            /// </summary>
            private bool GatePassed(int e)
            {
                if (g.Edges[e].Source == PortalEdgeSource.NpcEmote)
                    return false;

                if (player.PassesAllGates)
                    return true;

                var name = g.GateNames[e];
                return name != null && player.PassedGates != null && player.PassedGates.Contains(name);
            }

            private bool LevelOk(int min, int max) => !(min > level) && !(max > 0 && level > max);

            private static double Dist3(double ax, double ay, double az, double bx, double by, double bz)
            {
                var dx = ax - bx;
                var dy = ay - by;
                var dz = az - bz;
                return Math.Sqrt(dx * dx + dy * dy + dz * dz);
            }

            /// <summary>
            /// A player who landed inside dungeon <paramref name="di"/> at (lx, ly, lz), local metres: walks the 3D straight line to the target when it
            /// is in this dungeon, or to each departure, then takes it. The landing is part of the state, so the walk is charged from where they stand.
            /// </summary>
            private void ExpandDungeon(int s, int di, int realm, double lx, double ly, double lz, int targetState)
            {
                var c = dist[s];
                var st = steps[s];

                if (targetDungeon && di == targetDungeonId && realm == targetRealmIdx)
                    Relax(targetState, c + ToMm(Dist3(lx, ly, lz, target.PositionX, target.PositionY, target.PositionZ)), st + 1, s, -1);

                if (di >= dungeonTotal)
                    return; // a dungeon the graph has no edge for

                var deps = View(realm).DungeonDeps[di];
                if (deps == null)
                    return;

                if (stats != null)
                    stats.DungeonRelaxations += deps.Length;

                foreach (var e in deps)
                {
                    var edge = g.Edges[e];
                    if (!LevelOk(edge.MinLevel, edge.MaxLevel) || !Landing(e, realm, out var ln, out var lr))
                        continue;

                    var walk = Dist3(lx, ly, lz, edge.X, edge.Y, edge.Z);
                    Relax(State(ln, lr), c + ToMm(walk) + hopMm + LockCost(e), st + 1, s, e);
                }
            }

            private void ExpandOutdoor(int s, int node, int realm, int targetState)
            {
                var c = dist[s];
                var st = steps[s];

                double x, y;
                if (node < edgeCount)
                {
                    x = g.DstX[node];
                    y = g.DstY[node];
                }
                else if (node == startNode)
                {
                    x = extraX[0];
                    y = extraY[0];
                }
                else
                {
                    x = extraX[1 + node - dropBase];
                    y = extraY[1 + node - dropBase];
                }

                if (!targetDungeon && realm == targetRealmIdx)
                {
                    var dx = x - targetX;
                    var dy = y - targetY;
                    Relax(targetState, c + ToMm(Math.Sqrt(dx * dx + dy * dy)), st + 1, s, -1);
                }

                var view = View(realm);
                var ds = Departures(realm, view);
                if (view.NodeCount == 0)
                    return;

                // Descend the k-d tree, skipping a subtree when no departure in it can be improved by this arrival
                // (cost so far plus the distance to its box already exceeds the worst cost any of them holds), or when even
                // reaching it and taking one portal cannot beat the best known cost to the target.
                var stack = this.stack;
                var sp = 0;
                stack[sp++] = 0;
                while (sp > 0)
                {
                    var n = stack[--sp];

                    var bx = view.MinX[n] - x;
                    if (bx < 0) bx = x - view.MaxX[n];
                    if (bx < 0) bx = 0;
                    var by = view.MinY[n] - y;
                    if (by < 0) by = y - view.MaxY[n];
                    if (by < 0) by = 0;
                    var lb = c + (long)(Math.Sqrt(bx * bx + by * by) * Mm);

                    var best = dist[targetState];
                    if (lb > ds.MaxD[n] || (best != long.MaxValue && lb + hopMm > best))
                    {
                        if (stats != null)
                            stats.BucketsPruned++;
                        continue;
                    }

                    if (view.Left[n] >= 0)
                    {
                        stack[sp++] = view.Right[n];
                        stack[sp++] = view.Left[n];
                        continue;
                    }

                    if (stats != null)
                    {
                        stats.BucketsScanned++;
                        stats.WalkRelaxations += view.Count[n];
                    }

                    var end = view.Start[n] + view.Count[n];
                    var improved = false;
                    for (var i = view.Start[n]; i < end; i++)
                    {
                        var dx = x - view.DepX[i];
                        var dy = y - view.DepY[i];
                        var nd = c + ToMm(Math.Sqrt(dx * dx + dy * dy));
                        if (nd > ds.D[i] || (nd == ds.D[i] && st >= ds.DSteps[i]))
                            continue;

                        ds.D[i] = nd;
                        ds.DSteps[i] = st;
                        improved = true;

                        var e = view.DepEdge[i];
                        Landing(e, realm, out var ln, out var lr);
                        Relax(State(ln, lr), nd + hopMm + LockCost(e), st + 1, s, e);
                    }

                    if (improved)
                        ds.Refresh(view, n);
                }
            }

            private readonly int[] stack = new int[128];
            private readonly DepartureState[] departureStates;

            /// <summary>
            /// Per query and realm: the best cost found so far to stand at each outdoor departure (0 for one this player can never use: a level
            /// gate, or in strict mode a landing outside the player's realm), the steps taken to get there, and the largest cost in each subtree.
            /// </summary>
            private sealed class DepartureState
            {
                public readonly long[] D;
                public readonly int[] DSteps;
                public readonly long[] MaxD;

                public DepartureState(int deps, int nodes)
                {
                    D = new long[deps];
                    DSteps = new int[deps];
                    MaxD = new long[nodes];
                }

                /// <summary>Recomputes the largest cost of leaf <paramref name="leaf"/> and of every ancestor, stopping when one is unchanged.</summary>
                public void Refresh(NavGraph.RealmView view, int leaf)
                {
                    var n = leaf;
                    var first = true;
                    while (n >= 0)
                    {
                        long m = 0;
                        if (view.Left[n] < 0)
                        {
                            var end = view.Start[n] + view.Count[n];
                            for (var i = view.Start[n]; i < end; i++)
                                if (D[i] > m) m = D[i];
                        }
                        else
                        {
                            m = Math.Max(MaxD[view.Left[n]], MaxD[view.Right[n]]);
                        }

                        if (!first && MaxD[n] == m)
                            return;
                        first = false;
                        MaxD[n] = m;
                        n = view.Parent[n];
                    }
                }
            }

            private DepartureState Departures(int realm, NavGraph.RealmView view)
            {
                var ds = departureStates[realm];
                if (ds != null)
                    return ds;

                ds = departureStates[realm] = new DepartureState(view.DepEdge.Length, view.NodeCount);
                for (var i = 0; i < view.DepEdge.Length; i++)
                {
                    var usable = LevelOk(view.DepMinLevel[i], view.DepMaxLevel[i]) && Landing(view.DepEdge[i], realm, out _, out _);
                    ds.D[i] = usable ? long.MaxValue : 0;
                }

                for (var n = view.NodeCount - 1; n >= 0; n--)
                {
                    long m = 0;
                    if (view.Left[n] < 0)
                    {
                        var end = view.Start[n] + view.Count[n];
                        for (var i = view.Start[n]; i < end; i++)
                            if (ds.D[i] > m) m = ds.D[i];
                    }
                    else
                    {
                        m = Math.Max(ds.MaxD[view.Left[n]], ds.MaxD[view.Right[n]]);
                    }

                    ds.MaxD[n] = m;
                }

                return ds;
            }

            // ---- path reconstruction -------------------------------------------------------------------------------

            private uint Instance(int realmIdx) => Position.InstanceIDFromVars(realmIds[realmIdx], 0, false);

            private static float Dist2(double ax, double ay, double bx, double by)
            {
                var dx = ax - bx;
                var dy = ay - by;
                return (float)Math.Sqrt(dx * dx + dy * dy);
            }

            private NavPlan Reconstruct()
            {
                var chain = new List<int>();
                for (var s = goal; s >= 0; s = parent[s])
                    chain.Add(s);
                chain.Reverse();

                var result = new List<NavStep>();
                var recalls = player.Recalls ?? Array.Empty<NavRecallOption>();

                // where the player stands after the steps so far: cell, local x/y/z, in a dungeon or not, realm
                uint curCell = player.Location.Cell;
                float curX = player.Location.PositionX, curY = player.Location.PositionY, curZ = player.Location.PositionZ;
                var curDungeon = startDungeon;
                var curRealm = playerRealmIdx;

                foreach (var s in chain)
                {
                    var how = via[s];
                    var node = s / realmCount;
                    var realm = s - node * realmCount;

                    if (node == targetNode)
                    {
                        // the final walk; a root target (walk straight from the start) has how == -1 as well
                        var distance = curDungeon
                            ? (float)Dist3(curX, curY, curZ, target.PositionX, target.PositionY, target.PositionZ)
                            : Dist2(WorldX(curCell, curX), WorldY(curCell, curY), targetX, targetY);
                        var flags = targetDungeon ? NavStepFlags.Indoor : NavStepFlags.None;
                        result.Add(new NavStep(NavStepKind.Walk, flags, target, targetRealmIdx < 0 ? (ushort)0 : realmIds[targetRealmIdx], distance, null,
                            targetLabel ?? ""));
                        continue;
                    }

                    if (how <= -2)
                    {
                        var opt = recalls[-2 - how];
                        var dropInstance = Instance(realm);
                        var to = new Position(opt.Drop, dropInstance);
                        var toIndoor = g.IsDungeonCell(opt.Drop.Cell);
                        var flags = NavStepFlags.NoWaypoint | (toIndoor ? NavStepFlags.ToIndoor : NavStepFlags.None) | (startDungeon ? NavStepFlags.Indoor : NavStepFlags.None);
                        result.Add(new NavStep(opt.Kind, flags, player.Location, player.Realm, 0f, to, opt.Name ?? ""));
                        curCell = opt.Drop.Cell;
                        curX = opt.Drop.PositionX;
                        curY = opt.Drop.PositionY;
                        curZ = opt.Drop.PositionZ;
                        curDungeon = toIndoor;
                        curRealm = realm;
                    }
                    else if (how >= 0)
                    {
                        var edge = g.Edges[how];
                        var fromDungeon = g.SrcDungeon[how] >= 0;
                        var distance = fromDungeon
                            ? (float)Dist3(curX, curY, curZ, edge.X, edge.Y, edge.Z)
                            : Dist2(WorldX(curCell, curX), WorldY(curCell, curY), WorldX(edge.CellId, edge.X), WorldY(edge.CellId, edge.Y));
                        var toIndoor = g.DstDungeon[how] >= 0;
                        var flags = (edge.QuestGated && !GatePassed(how) ? NavStepFlags.Locked : NavStepFlags.None)
                            | (fromDungeon ? NavStepFlags.Indoor : NavStepFlags.None)
                            | (toIndoor ? NavStepFlags.ToIndoor : NavStepFlags.None);
                        var at = new Position(edge.CellId, edge.X, edge.Y, edge.Z, 0, 0, 0, 1, Instance(curRealm));
                        var land = new Position(edge.DestCell, edge.DestX, edge.DestY, edge.DestZ, 0, 0, 0, 1, Instance(realm));
                        var kind = edge.Source == PortalEdgeSource.NpcEmote ? NavStepKind.Talk : NavStepKind.Portal;
                        result.Add(new NavStep(kind, flags, at, realmIds[curRealm], distance, land, edge.Name,
                            (flags & NavStepFlags.Locked) != 0 ? g.GateNames[how] : null));
                        curCell = edge.DestCell;
                        curX = edge.DestX;
                        curY = edge.DestY;
                        curZ = edge.DestZ;
                        curDungeon = toIndoor;
                        curRealm = realm;
                    }
                    // how == -1 on the start state: no step
                }

                return new NavPlan(NavClearReason.None, result, dist[goal] / Mm);
            }
        }
    }
}
