using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Database.Models.World;
using ACE.Entity;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;

using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.Nav.NavPlannerTestKit;

namespace ACE.Server.Tests.Nav
{
    /// <summary>
    /// Planner cost on a production-sized graph. Budget (off the player tick): p50 &lt;= 10 ms, p95 &lt;= 25 ms, NavGraph build &lt;= 250 ms.
    /// The asserts are looser than the budget (p95 &lt;= 50 ms, build &lt;= 250 ms on a warm rebuild) because a shared CI box swings 2x;
    /// the logged p50/p95 are the numbers to read.
    /// </summary>
    [TestClass]
    public class NavPlannerPerfTests
    {
        public TestContext TestContext { get; set; }

        private static double Percentile(List<double> sortedMs, double p) => sortedMs[Math.Min(sortedMs.Count - 1, (int)Math.Ceiling(p * sortedMs.Count) - 1)];

        [TestMethod]
        public void Synthetic_prod_size()
        {
            // fixed seeds only: the graph and the queries are reproducible
            var portalGraph = SyntheticGraph(20261206, departures: 2500, arrivals: 2500, dungeons: 900, edges: 5000, out var outs, out var dungeonPoints);
            Assert.AreEqual(5000, portalGraph.EdgeCount);

            var cold = Stopwatch.StartNew();
            var graph = NavGraph.For(portalGraph, IsDungeon);
            cold.Stop();
            var warm = Stopwatch.StartNew();
            var rebuilt = NavGraph.BuildUncached(portalGraph, IsDungeon);
            warm.Stop();
            Assert.IsNotNull(rebuilt);

            var rng = new Random(424242);
            var model = NavCostModel.Default;
            var hubTn = Indoor(Hub, 70, -80, 0.005f);
            var hubDn = Indoor(Hub, 70, -85, 0.005f);
            var times = new List<double>();
            var maxRelaxations = 0L;
            var routed = 0;
            var recalled = 0;
            var noRoute = 0;

            NavPlayerSnapshot RandomPlayer()
            {
                var at = outs[rng.Next(outs.Count)];
                return Player(at, level: rng.Next(1, 120), recalls: new[]
                {
                    Recall("Town Network", hubTn),
                    Recall("Marketplace", outs[rng.Next(outs.Count)]),
                    Gem("Gem", outs[rng.Next(outs.Count)]),
                });
            }

            // warm-up: JIT and first-touch allocation are not what the budget is about
            for (var i = 0; i < 10; i++)
                NavPlanner.Plan(graph, RandomPlayer(), outs[rng.Next(outs.Count)], 0, "T", model);

            for (var i = 0; i < 200; i++)
            {
                var player = RandomPlayer();
                var target = i % 5 == 4 ? dungeonPoints[rng.Next(dungeonPoints.Count)] : outs[rng.Next(outs.Count)];
                var stats = new NavPlannerStats();

                var sw = Stopwatch.StartNew();
                var plan = NavPlanner.Plan(graph, player, target, 0, "T", model, stats);
                sw.Stop();

                times.Add(sw.Elapsed.TotalMilliseconds);
                maxRelaxations = Math.Max(maxRelaxations, stats.WalkRelaxations);
                if (plan.Outcome == NavClearReason.None)
                {
                    routed++;
                    if (plan.Steps[0].Kind is NavStepKind.Recall or NavStepKind.Gem)
                        recalled++;
                }
                else
                {
                    noRoute++;
                }
            }

            times.Sort();
            var p50 = Percentile(times, 0.50);
            var p95 = Percentile(times, 0.95);
            var msg = $"synthetic 2500 dep / 2500 arr / 900 dungeons / 5000 edges, 200 queries: p50 {p50:F2} ms, p95 {p95:F2} ms, max {times[^1]:F2} ms; "
                + $"max WalkRelaxations {maxRelaxations}; NavGraph build cold {cold.Elapsed.TotalMilliseconds:F1} ms, warm {warm.Elapsed.TotalMilliseconds:F1} ms; "
                + $"routed {routed} (recall-first {recalled}), no route {noRoute}";
            Console.WriteLine(msg);
            TestContext?.WriteLine(msg);

            Assert.IsTrue(routed > 150, "most queries find a route: " + msg);
            Assert.IsTrue(maxRelaxations <= 3_000_000, msg);
            Assert.IsTrue(p95 <= 50, msg);
            Assert.IsTrue(warm.Elapsed.TotalMilliseconds <= 250, msg);
        }

        /// <summary>
        /// One hub dungeon with A inbound and D outbound portals (the Town Network hub and the Facility Hub have this shape), inside a graph of plain
        /// outdoor portals. Each arrival into a dungeon walks to each of its departures, so the work there is arrivals x departures; the ordinary
        /// synthetic graph (about 5 edges per dungeon) cannot show that. The ceilings are the same loose ones as the synthetic tests above.
        /// </summary>
        [TestMethod]
        public void Hub_shaped_dungeon_150_in_150_out()
        {
            const int inbound = 150, outbound = 150, plain = 2000;
            var hub = (ushort)0xF1A0;
            var rng = new Random(20261221);

            Position Rand() => Outdoor(rng.Next(50, 240) * 192 + rng.Next(0, 192), rng.Next(50, 240) * 192 + rng.Next(0, 192));
            Position InHub() => Indoor(hub, rng.Next(0, 150), rng.Next(0, 150), rng.Next(0, 20));

            var points = new List<Position>();
            var edges = new List<PortalEdge>();
            for (var i = 0; i < inbound; i++)
            {
                var from = Rand();
                points.Add(from);
                edges.Add(Edge(from, InHub(), "In " + i));
            }

            for (var i = 0; i < outbound; i++)
            {
                var to = Rand();
                points.Add(to);
                edges.Add(Edge(InHub(), to, "Out " + i));
            }

            for (var i = 0; i < plain; i++)
            {
                var from = Rand();
                var to = Rand();
                points.Add(from);
                points.Add(to);
                edges.Add(Edge(from, to, "Plain " + i));
            }

            var portalGraph = PortalGraph.Build(edges, Array.Empty<UnplacedPortal>());
            var graph = NavGraph.For(portalGraph, IsDungeon);
            var model = NavCostModel.Default;
            var hubDrop = Indoor(hub, 75, 75, 0);
            var times = new List<double>();
            var maxRelax = 0L;
            long maxDungeon = 0, sumDungeon = 0, maxPopped = 0;
            var routed = 0;

            NavPlannerStats Run(bool record)
            {
                var player = Player(points[rng.Next(points.Count)], recalls: new[] { Recall("Hub Recall", hubDrop), Gem("Hub Gem", Indoor(hub, 20, 20, 0)) });
                var stats = new NavPlannerStats();
                var sw = Stopwatch.StartNew();
                var plan = NavPlanner.Plan(graph, player, points[rng.Next(points.Count)], 0, "T", model, stats);
                sw.Stop();

                if (record)
                {
                    times.Add(sw.Elapsed.TotalMilliseconds);
                    maxRelax = Math.Max(maxRelax, stats.WalkRelaxations + stats.DungeonRelaxations);
                    maxDungeon = Math.Max(maxDungeon, stats.DungeonRelaxations);
                    sumDungeon += stats.DungeonRelaxations;
                    maxPopped = Math.Max(maxPopped, stats.StatesPopped);
                    if (plan.Outcome == NavClearReason.None)
                        routed++;
                }

                return stats;
            }

            for (var i = 0; i < 10; i++)
                Run(false);

            for (var i = 0; i < 200; i++)
                Run(true);

            times.Sort();
            var p50 = Percentile(times, 0.50);
            var p95 = Percentile(times, 0.95);
            var msg = $"hub shape {inbound} in / {outbound} out + {plain} plain edges, 200 queries: p50 {p50:F2} ms, p95 {p95:F2} ms, max {times[^1]:F2} ms; "
                + $"max walk+dungeon relaxations {maxRelax}, dungeon relaxations mean {(double)sumDungeon / 200:F0} max {maxDungeon} (bound {(inbound + 2) * outbound}); max states settled {maxPopped}; routed {routed} of 200";
            Console.WriteLine(msg);
            TestContext?.WriteLine(msg);

            Assert.AreEqual(200, routed, "every query is at least walkable: " + msg);
            Assert.IsTrue(maxRelax <= 3_000_000, msg);
            // each inbound landing and each recall or gem drop inside the hub is settled once and tries every departure once
            Assert.IsTrue(maxDungeon <= (inbound + 2) * outbound, msg);
            Assert.IsTrue(p95 <= 50, msg);
        }

        [TestMethod]
        public void A_trivial_components_provider_leaves_the_work_counters_unchanged()
        {
            // A provider that names no cell (one component everywhere) must cost the search nothing: the same states popped and the same
            // departures walked as with components off, for every query.
            var portalGraph = SyntheticGraph(20261206, departures: 2500, arrivals: 2500, dungeons: 900, edges: 5000, out var outs, out var dungeonPoints);
            Func<ushort, IReadOnlyDictionary<uint, int>> trivial = _ => new Dictionary<uint, int>();

            var plain = NavGraph.BuildUncached(portalGraph, IsDungeon);
            var withProvider = NavGraph.BuildUncached(portalGraph, IsDungeon, trivial);

            Assert.AreEqual(plain.DungeonCount, withProvider.DungeonCount);

            var rng = new Random(777);
            var model = NavCostModel.Default;

            for (var i = 0; i < 60; i++)
            {
                var player = Player(i % 3 == 2 ? dungeonPoints[rng.Next(dungeonPoints.Count)] : outs[rng.Next(outs.Count)], level: rng.Next(1, 120));
                var target = i % 5 == 4 ? dungeonPoints[rng.Next(dungeonPoints.Count)] : outs[rng.Next(outs.Count)];
                var a = new NavPlannerStats();
                var b = new NavPlannerStats();

                var planA = NavPlanner.Plan(plain, player, target, 0, "T", model, a);
                var planB = NavPlanner.Plan(withProvider, player, target, 0, "T", model, b);

                Assert.AreEqual(a.WalkRelaxations, b.WalkRelaxations, $"query {i}");
                Assert.AreEqual(a.StatesPopped, b.StatesPopped, $"query {i}");
                Assert.AreEqual(a.StateCount, b.StateCount, $"query {i}");
                Assert.AreEqual(planA.Outcome, planB.Outcome, $"query {i}");
                Assert.AreEqual(planA.Cost, planB.Cost, 1e-9, $"query {i}");
            }
        }

        [TestMethod]
        public void Synthetic_prod_size_with_personal_options()
        {
            // fixed seeds only: the graph and the queries are reproducible
            var portalGraph = SyntheticGraph(20261206, departures: 2500, arrivals: 2500, dungeons: 900, edges: 5000, out var outs, out var dungeonPoints);
            Assert.AreEqual(5000, portalGraph.EdgeCount);

            var cold = Stopwatch.StartNew();
            var graph = NavGraph.For(portalGraph, IsDungeon);
            cold.Stop();
            var warm = Stopwatch.StartNew();
            var rebuilt = NavGraph.BuildUncached(portalGraph, IsDungeon);
            warm.Stop();
            Assert.IsNotNull(rebuilt);

            var rng = new Random(424242);
            var model = NavCostModel.Default;
            var hubTn = Indoor(Hub, 70, -80, 0.005f);
            var hubDn = Indoor(Hub, 70, -85, 0.005f);
            var times = new List<double>();
            var maxRelaxations = 0L;
            var routed = 0;
            var recalled = 0;
            var noRoute = 0;

            NavPlayerSnapshot RandomPlayer()
            {
                var at = outs[rng.Next(outs.Count)];
                var recalls = new List<NavRecallOption>
                {
                    Recall("Town Network", hubTn),
                    Recall("Marketplace", outs[rng.Next(outs.Count)]),
                    Gem("Gem", outs[rng.Next(outs.Count)]),
                };
                for (var k = 0; k < 16; k++)
                    recalls.Add(Recall("P" + k, outs[rng.Next(outs.Count)], cast: rng.Next(3, 17)));
                for (var k = 0; k < 8; k++)
                    recalls.Add(Recall("D" + k, dungeonPoints[rng.Next(dungeonPoints.Count)], cast: rng.Next(3, 17)));
                for (var k = 0; k < 8; k++)
                    recalls.Add(Gem("PG" + k, outs[rng.Next(outs.Count)]));
                return Player(at, level: rng.Next(1, 120), recalls: recalls.ToArray());
            }

            // warm-up: JIT and first-touch allocation are not what the budget is about
            for (var i = 0; i < 10; i++)
                NavPlanner.Plan(graph, RandomPlayer(), outs[rng.Next(outs.Count)], 0, "T", model);

            for (var i = 0; i < 200; i++)
            {
                var player = RandomPlayer();
                var target = i % 5 == 4 ? dungeonPoints[rng.Next(dungeonPoints.Count)] : outs[rng.Next(outs.Count)];
                var stats = new NavPlannerStats();

                var sw = Stopwatch.StartNew();
                var plan = NavPlanner.Plan(graph, player, target, 0, "T", model, stats);
                sw.Stop();

                times.Add(sw.Elapsed.TotalMilliseconds);
                maxRelaxations = Math.Max(maxRelaxations, stats.WalkRelaxations);
                if (plan.Outcome == NavClearReason.None)
                {
                    routed++;
                    if (plan.Steps[0].Kind is NavStepKind.Recall or NavStepKind.Gem)
                        recalled++;
                }
                else
                {
                    noRoute++;
                }
            }

            times.Sort();
            var p50 = Percentile(times, 0.50);
            var p95 = Percentile(times, 0.95);
            var msg = $"synthetic +32 personal options, 2500 dep / 2500 arr / 900 dungeons / 5000 edges, 200 queries: p50 {p50:F2} ms, p95 {p95:F2} ms, max {times[^1]:F2} ms; "
                + $"max WalkRelaxations {maxRelaxations}; NavGraph build cold {cold.Elapsed.TotalMilliseconds:F1} ms, warm {warm.Elapsed.TotalMilliseconds:F1} ms; "
                + $"routed {routed} (recall-first {recalled}), no route {noRoute}";
            Console.WriteLine(msg);
            TestContext?.WriteLine(msg);

            Assert.IsTrue(routed > 150, "most queries find a route: " + msg);
            Assert.IsTrue(maxRelaxations <= 3_000_000, msg);
            Assert.IsTrue(p95 <= 50, msg);
            Assert.IsTrue(warm.Elapsed.TotalMilliseconds <= 250, msg);
        }
    }

    /// <summary>
    /// The same measurement on the real world graph. Needs the world database (read-only account only) and the cell dat; Inconclusive
    /// without either. Set the connection in ACE_NAV_PROBE_CS and the dat directory with ACE_DAT_PATH.
    /// </summary>
    [TestClass]
    public class NavPlannerRealGraphProbe
    {
        private static string FindDatDir()
        {
            var candidates = new List<string>();
            var fromEnv = System.Environment.GetEnvironmentVariable("ACE_DAT_PATH");
            if (!string.IsNullOrWhiteSpace(fromEnv))
                candidates.Add(fromEnv);
            candidates.Add(@"C:\ACE\Dats\");
            candidates.Add(@"C:\Turbine\Asheron's Call\");
            return candidates.FirstOrDefault(c => File.Exists(Path.Combine(c, "client_cell_1.dat")));
        }

        /// <summary>PinPlaceRule's dungeon-shape rule, on a private dat handle (no static DatManager state).</summary>
        private static Func<ushort, bool> DungeonRule(CellDatDatabase cellDat)
        {
            var cache = new Dictionary<ushort, bool>();
            return lb =>
            {
                if (cache.TryGetValue(lb, out var known))
                    return known;

                bool Compute()
                {
                    var id = (uint)lb << 16;
                    if (!cellDat.AllFiles.ContainsKey(id | 0xFFFF))
                        return false;
                    var cl = cellDat.ReadFromDat<CellLandblock>(id | 0xFFFF);
                    var info = cellDat.AllFiles.ContainsKey(id | 0xFFFE) ? cellDat.ReadFromDat<LandblockInfo>(id | 0xFFFE) : null;
                    return info?.Buildings != null
                        && ACE.Server.Pins.PinPlaceRule.HasDungeonShape(new ACE.Server.Pins.PinPlaceRule.LandblockFacts(cl.Height, info.NumCells, info.Buildings.Count));
                }

                return cache[lb] = Compute();
            };
        }

        [TestMethod]
        [TestCategory("RequiresMySql")]
        public void Real_graph_200_seeded_queries()
        {
            var connection = System.Environment.GetEnvironmentVariable("ACE_NAV_PROBE_CS");
            if (string.IsNullOrWhiteSpace(connection))
                Assert.Inconclusive("ACE_NAV_PROBE_CS is not set");

            try
            {
                using var probe = new MySqlConnector.MySqlConnection(connection);
                probe.Open();
            }
            catch (Exception ex)
            {
                Assert.Inconclusive("Skipped: the world database is not reachable with the read-only probe account: " + ex.Message);
            }

            var datDir = FindDatDir();
            if (datDir == null)
                Assert.Inconclusive("Skipped: client_cell_1.dat not found. Set ACE_DAT_PATH to a directory containing the client .dat files.");

            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var cellDat = new CellDatDatabase(Path.Combine(datDir, "client_cell_1.dat"), true);
            var isDungeon = DungeonRule(cellDat);

            var options = new DbContextOptionsBuilder<WorldDbContext>()
                .UseMySql(connection, ServerVersion.AutoDetect(connection)).Options;

            var loadWatch = Stopwatch.StartNew();
            var portalGraph = new WorldPortalGraphSource(() => new WorldDbContext(options)).Load();
            loadWatch.Stop();

            // production classifies every edge landblock before it publishes the graph (PortalGraphService), so the dat reads are not part of the nav build
            var classifyWatch = Stopwatch.StartNew();
            foreach (var e in portalGraph.AllEdges)
            {
                isDungeon(e.SourceLandblock);
                isDungeon(e.DestLandblock);
            }

            classifyWatch.Stop();

            var buildWatch = Stopwatch.StartNew();
            var graph = NavGraph.For(portalGraph, isDungeon);
            buildWatch.Stop();

            // seeded queries over real placements: players and targets sit at real portal positions
            var places = portalGraph.AllEdges.Where(e => e.Realm == 0).Select(e => (e.CellId, e.X, e.Y, e.Z)).Distinct().ToList();
            Assert.IsTrue(places.Count > 10, "the real graph has placements");
            var rng = new Random(20261206);
            Position At((uint CellId, float X, float Y, float Z) p, uint instance = 0) => new Position(p.CellId, p.X, p.Y, p.Z, 0, 0, 0, 1, instance);

            var hubTn = Indoor(Hub, 70, -80, 0.005f);
            var hubDn = Indoor(Hub, 70, -85, 0.005f);
            var model = NavCostModel.Default;
            var times = new List<double>();
            var maxRelax = 0L;
            long popped = 0, maxPopped = 0;
            var states = 0;
            var routed = 0;
            var recalled = 0;
            var steps = 0;

            for (var i = 0; i < 210; i++)
            {
                var realm1 = i % 4 == 3;
                var realm = (ushort)(realm1 ? 1 : 0);
                var instance = InstanceOf(realm);
                var start = At(places[rng.Next(places.Count)], instance);
                var target = At(places[rng.Next(places.Count)], instance);
                var player = Player(start, rng.Next(1, 276), realm, realm,
                    Recall("Town Network", hubTn, 0),
                    Recall("Drift Network", hubDn, 1),
                    Recall("Lifestone", At(places[rng.Next(places.Count)]), 0, 9f));

                var stats = new NavPlannerStats();
                var sw = Stopwatch.StartNew();
                var plan = NavPlanner.Plan(graph, player, target, realm, "T", model, stats);
                sw.Stop();

                if (i < 10)
                    continue; // warm-up

                times.Add(sw.Elapsed.TotalMilliseconds);
                maxRelax = Math.Max(maxRelax, stats.WalkRelaxations);
                popped += stats.StatesPopped;
                maxPopped = Math.Max(maxPopped, stats.StatesPopped);
                states = stats.StateCount;
                if (plan.Outcome == NavClearReason.None)
                {
                    routed++;
                    steps += plan.Steps.Count;
                    if (plan.Steps[0].Kind is NavStepKind.Recall or NavStepKind.Gem)
                        recalled++;
                }
            }

            times.Sort();
            var msg = $"REAL GRAPH: {portalGraph.EdgeCount} edges, {graph.DungeonCount} dungeons; world load {loadWatch.Elapsed.TotalMilliseconds:F0} ms, dungeon classification {classifyWatch.Elapsed.TotalMilliseconds:F0} ms, NavGraph build {buildWatch.Elapsed.TotalMilliseconds:F1} ms; "
                + $"200 queries p50 {times[(int)Math.Ceiling(0.50 * times.Count) - 1]:F2} ms, p95 {times[(int)Math.Ceiling(0.95 * times.Count) - 1]:F2} ms, max {times[^1]:F2} ms; "
                + $"max WalkRelaxations {maxRelax}; states in the space {states}, states settled per query mean {(double)popped / times.Count:F0} max {maxPopped}; routed {routed} of 200 (recall-first {recalled}; the rest have no route, e.g. a dungeon target nothing leads to), mean steps {(routed == 0 ? 0 : (double)steps / routed):F1}";
            Console.WriteLine(msg);
            Assert.IsTrue(routed > 0, msg);
        }
    }
}
