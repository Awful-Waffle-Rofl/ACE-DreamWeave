using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using ACE.Entity;
using ACE.Server.Managers;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.Nav.NavPlannerTestKit;

namespace ACE.Server.Tests.Nav
{
    /// <summary>The planner's guards: a clamped cost model, the settle cap, the same-landblock realm hop and the single-flight graph build.</summary>
    [TestClass]
    public class NavPlannerGuardTests
    {
        // two portals a short walk apart that lead into each other: a loop that a negative hop makes profitable
        private static NavGraph LoopGraph()
        {
            var a = Outdoor(10000, 10000);
            var b = Outdoor(10050, 10000);
            return Graph(Edge(a, Outdoor(30000, 30000), "A out"), Edge(Outdoor(30010, 30000), b, "B back"), Edge(b, Outdoor(30005, 30000), "B out"), Edge(Outdoor(30020, 30000), a, "A back"));
        }

        [TestMethod]
        public void The_cost_model_clamps_negative_inputs()
        {
            var m = new NavCostModel(-500, -150);
            Assert.AreEqual(0.0, m.BreakEvenMetres);
            Assert.AreEqual(NavCostModel.MinPortalHopMetres, m.PortalHopMetres);

            var zero = new NavCostModel(1500, 0);
            Assert.AreEqual(1.0, zero.PortalHopMetres, "a free hop would make portal cycles free");

            var fine = new NavCostModel(2000, 100);
            Assert.AreEqual(2000.0, fine.BreakEvenMetres);
            Assert.AreEqual(100.0, fine.PortalHopMetres);
        }

        [TestMethod]
        public void The_cost_model_clamps_absurdly_large_inputs_and_the_planner_still_answers()
        {
            var m = new NavCostModel(1e18, 1e18);
            Assert.AreEqual(NavCostModel.MaxBreakEvenMetres, m.BreakEvenMetres);
            Assert.AreEqual(NavCostModel.MaxPortalHopMetres, m.PortalHopMetres);

            var nan = new NavCostModel(double.NaN, double.PositiveInfinity);
            Assert.AreEqual(0.0, nan.BreakEvenMetres);
            Assert.AreEqual(NavCostModel.MaxPortalHopMetres, nan.PortalHopMetres);

            // the hop is now 100 km, so the 130 m portal route loses to the walk, and the answer is a normal one (not NoRoute from a wrapped sum)
            var start = Outdoor(10000, 10000);
            var graph = Graph(Edge(Outdoor(10010, 10000), Outdoor(13000, 10000), "Jump"));
            var plan = NavPlanner.Plan(graph, Player(start), Outdoor(13030, 10000), 0, "Target", m);
            Assert.AreEqual("Walk", Kinds(plan));
            Assert.AreEqual(3030.0, plan.Cost, 1e-6);
        }

        [TestMethod]
        public void A_negative_setting_is_clamped_by_FromSettings()
        {
            try
            {
                PropertyManager.ModifyLong("nav_portal_hop_m", -150);
                PropertyManager.ModifyLong("nav_walk_break_even_m", -9);

                var m = NavCostModel.FromSettings();

                Assert.AreEqual(NavCostModel.MinPortalHopMetres, m.PortalHopMetres);
                Assert.AreEqual(0.0, m.BreakEvenMetres);
            }
            finally
            {
                PropertyManager.ModifyLong("nav_portal_hop_m", 50);
                PropertyManager.ModifyLong("nav_walk_break_even_m", 250);
            }
        }

        [TestMethod]
        public void The_settle_cap_stops_a_negative_cycle()
        {
            var graph = LoopGraph();
            var player = Player(Outdoor(10000, 10000));
            var target = Outdoor(60000, 60000);

            // the model the clamp exists to stop: a negative hop. Without the cap this never returns.
            var model = NavCostModel.Unclamped(1500, -150);
            var task = Task.Run(() => NavPlanner.Plan(graph, player, target, 0, "Target", model));

            Assert.IsTrue(task.Wait(TimeSpan.FromSeconds(20)), "the planner must end by itself");
            Assert.AreEqual(NavClearReason.NoRoute, task.Result.Outcome);
            Assert.AreEqual(0, task.Result.Steps.Count);
        }

        [TestMethod]
        public void The_cap_leaves_a_real_route_alone_and_a_tiny_one_gives_NoRoute()
        {
            var start = Outdoor(10000, 10000);
            var portalAt = Outdoor(10100, 10000);
            var landing = Outdoor(13000, 10000);
            var target = Outdoor(13030, 10000);
            var graph = Graph(Edge(portalAt, landing, "Long Jump"));

            var normal = NavPlanner.Plan(graph, Player(start), target, 0, "Target", NavCostModel.Default);
            Assert.AreEqual("Portal,Walk", Kinds(normal));

            var capped = NavPlanner.Plan(graph, Player(start), target, 0, "Target", NavCostModel.Default, popLimit: 1);
            Assert.AreEqual(NavClearReason.NoRoute, capped.Outcome);
        }

        [TestMethod]
        public void A_same_landblock_portal_that_changes_realm_is_not_a_route()
        {
            // Both portals stand in one landblock. The first leads to realm 1's copy of it, the second back to realm 0's: the server refuses
            // each (Portal.cs, IsPersistentSameLandblockRealmHop). With a 1 m hop they would otherwise beat the 170 m walk.
            var player = Outdoor(10000, 10000);
            var target = Outdoor(10170, 10000);
            var graph = Graph(
                Edge(Outdoor(10005, 10000), Outdoor(10160, 10000), "Mirror In", destRealm: 1),
                Edge(Outdoor(10160, 10000), Outdoor(10168, 10000), "Mirror Out", realm: 1, destRealm: 0));

            var plan = NavPlanner.Plan(graph, Player(player), target, 0, "Target", new NavCostModel(1500, 1));

            Assert.AreEqual("Walk", Kinds(plan), "the same-landblock realm hops are not offered");
            Assert.AreEqual(170.0, plan.Cost, 1e-6);

            // positive control: the same two portals in DIFFERENT landblocks are taken
            var far = Graph(
                Edge(Outdoor(10005, 10000), Outdoor(10560, 10000), "Mirror In", destRealm: 1),
                Edge(Outdoor(10560, 10000), Outdoor(10960, 10000), "Mirror Out", realm: 1, destRealm: 0));
            var farTarget = Outdoor(10970, 10000);
            var farPlan = NavPlanner.Plan(far, Player(player), farTarget, 0, "Target", new NavCostModel(1500, 1));
            Assert.AreEqual("Portal,Portal,Walk", Kinds(farPlan));
        }

        [TestMethod]
        public void NavGraph_build_is_single_flight()
        {
            // The build calls isDungeon for every landblock. A slow one holds each build open long enough that, without the lock, all 16
            // tasks are inside it together whatever the JIT state. NavGraph.For caches per delegate, so every task shares this one instance.
            Func<ushort, bool> slow = lb => { Thread.Sleep(20); return NavPlannerTestKit.IsDungeon(lb); };

            for (var round = 0; round < 3; round++)
            {
                var graph = PortalGraph.Build(new[] { Edge(Outdoor(10000, 10000), Outdoor(20000, 20000), "P") }, Array.Empty<UnplacedPortal>());
                var before = NavGraph.BuildCount;
                var gate = new ManualResetEventSlim(false);
                var results = new NavGraph[16];

                var tasks = Enumerable.Range(0, results.Length).Select(i => Task.Factory.StartNew(() =>
                {
                    gate.Wait();
                    results[i] = NavGraph.For(graph, slow);
                }, TaskCreationOptions.LongRunning)).ToArray();

                gate.Set();
                Assert.IsTrue(Task.WaitAll(tasks, TimeSpan.FromSeconds(60)));

                Assert.AreEqual(1, NavGraph.BuildCount - before, "16 concurrent first plans build one graph");
                Assert.IsTrue(results.All(r => ReferenceEquals(r, results[0])));
            }
        }
    }
}
