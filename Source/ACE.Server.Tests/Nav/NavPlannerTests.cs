using System;
using System.Linq;

using ACE.Entity;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.Nav.NavPlannerTestKit;

namespace ACE.Server.Tests.Nav
{
    [TestClass]
    public class NavPlannerTests
    {
        // The player stands at P, the target is `walk` metres east of it, and a recall drops 0 m from a portal that lands
        // exactly on the target, far away from the player. Marketplace-style recall: 14 s.
        private static (NavGraph graph, NavPlayerSnapshot player, Position target) BreakEvenWorld(double walk, bool withRecall = true)
        {
            var p = Outdoor(10000, 10000);
            var t = Outdoor(10000 + walk, 10000);
            var drop = Outdoor(40000, 40000);
            var graph = Graph(Edge(drop, t, "Shortcut"));
            var player = withRecall ? Player(p, recalls: Recall("Marketplace", drop)) : Player(p);
            return (graph, player, t);
        }

        [TestMethod]
        public void Walk_249_beats_recall()
        {
            var (graph, player, target) = BreakEvenWorld(249);
            var plan = Plan(graph, player, target);

            Assert.AreEqual(NavClearReason.None, plan.Outcome);
            Assert.AreEqual("Walk", Kinds(plan));
            Assert.AreEqual(249.0, plan.Cost, 1e-6);
            Assert.AreEqual(249f, plan.Steps[0].Distance, 1e-3f);
        }

        [TestMethod]
        public void Recall_wins_at_251()
        {
            var (graph, player, target) = BreakEvenWorld(251);
            var plan = Plan(graph, player, target);

            Assert.AreEqual("Recall,Portal,Walk", Kinds(plan));
            Assert.AreEqual(250.0, plan.Cost, 1e-6, "14 s recall 200 + one portal hop 50, drop 0 m from the portal");
            Assert.AreEqual(0f, plan.Steps[1].Distance, 1e-3f, "the portal is where the recall drops the player");
            Assert.AreEqual(0f, plan.Steps[2].Distance, 1e-3f, "the portal lands on the target");
            Assert.AreEqual("Marketplace", plan.Steps[0].Name);
            Assert.AreEqual("Shortcut", plan.Steps[1].Name);
            Assert.AreEqual("Target", plan.Steps[2].Name);
        }

        [TestMethod]
        public void Tie_250_prefers_fewer_steps()
        {
            var (graph, player, target) = BreakEvenWorld(250);
            var plan = Plan(graph, player, target);

            Assert.AreEqual("Walk", Kinds(plan), "the walk and the recall route both cost exactly 250; fewer steps wins");
            Assert.AreEqual(250.0, plan.Cost, 1e-6);
        }

        [TestMethod]
        public void Gem_costs_one_hop()
        {
            Assert.AreEqual(50.0, NavCostModel.Default.RecallCost(0f), 1e-9);

            // a gem that drops 0 m from a portal onto the target: 50 + 50 = 100, so it wins from 101 m
            var p = Outdoor(10000, 10000);
            var drop = Outdoor(40000, 40000);
            var t = Outdoor(10101, 10000);
            var graph = Graph(Edge(drop, t, "Shortcut"));
            var plan = Plan(graph, Player(p, recalls: Gem("Stamped Mines Gem", drop)), t);

            Assert.AreEqual("Gem,Portal,Walk", Kinds(plan));
            Assert.AreEqual(100.0, plan.Cost, 1e-6);
            Assert.AreEqual(NavStepFlags.NoWaypoint, plan.Steps[0].Flags & NavStepFlags.NoWaypoint);
        }

        [TestMethod]
        public void Recall14_costs_200()
        {
            Assert.AreEqual(200.0, NavCostModel.Default.RecallCost(14f), 1e-9);
            Assert.AreEqual(250.0, NavCostModel.Default.RecallCost(14f) + NavCostModel.Default.PortalHopMetres, 1e-9, "recall plus one hop is the break-even");

            var custom = new NavCostModel(2000, 100);
            Assert.AreEqual(1900.0, custom.RecallCost(14f), 1e-9);
            Assert.AreEqual(100.0 + 1800.0 * 7 / 14, custom.RecallCost(7f), 1e-9);

            // the old default pair still prices the way it did
            var old = new NavCostModel(1500, 150);
            Assert.AreEqual(1350.0, old.RecallCost(14f), 1e-9);
        }

        [TestMethod]
        public void RecallCost_never_falls_with_cast_time_and_a_gem_never_costs_more_than_a_recall()
        {
            // hop >= break-even / 2 would make the raw slope zero or negative: 250 / 150 is the pair the owner's 250 m rule first hit
            foreach (var (breakEven, hop) in new[] { (250.0, 50.0), (250.0, 125.0), (250.0, 150.0), (250.0, 250.0), (0.0, 1.0), (1500.0, 150.0), (1500.0, 900.0), (10.0, 100.0) })
            {
                var m = new NavCostModel(breakEven, hop);
                var prev = m.RecallCost(0f);
                Assert.AreEqual(m.PortalHopMetres, prev, 1e-9, $"a gem costs one hop at {breakEven}/{hop}");
                for (var cast = 1f; cast <= 30f; cast += 1f)
                {
                    var c = m.RecallCost(cast);
                    Assert.IsTrue(c >= prev - 1e-9, $"cost fell from {prev} to {c} at {cast} s with break-even {breakEven} hop {hop}");
                    prev = c;
                }

                Assert.IsTrue(m.RecallCost(0f) <= m.RecallCost(14f), $"a gem must not cost more than a 14 s recall at {breakEven}/{hop}");
            }

            // the raw formula at 250 / 150 has slope -50: a 14 s recall would cost 100 and a gem 150
            var bad = new NavCostModel(250, 150);
            Assert.AreEqual(150.0, bad.RecallCost(14f), 1e-9, "slope floored at 0, so a 14 s recall costs no less than a gem");

            // a zero slope times an infinite or NaN cast must not become NaN (0 * Infinity)
            Assert.AreEqual(150.0, bad.RecallCost(float.PositiveInfinity), 1e-9);
            Assert.AreEqual(150.0, bad.RecallCost(float.NaN), 1e-9);
            Assert.AreEqual(50.0, NavCostModel.Default.RecallCost(float.NaN), 1e-9);
        }

        [TestMethod]
        public void MinLevel50_excluded_at_49_used_at_50()
        {
            var p = Outdoor(10000, 10000);
            var t = Outdoor(30000, 30000);
            var graph = Graph(Edge(Outdoor(10100, 10000), t, "Gated Portal", minLevel: 50));

            Assert.AreEqual("Walk", Kinds(Plan(graph, Player(p, level: 49), t)));
            var at50 = Plan(graph, Player(p, level: 50), t);
            Assert.AreEqual("Portal,Walk", Kinds(at50));
            Assert.AreEqual(100 + 50, at50.Cost, 1e-6);
        }

        [TestMethod]
        public void MaxLevel30_excluded_at_31()
        {
            var p = Outdoor(10000, 10000);
            var t = Outdoor(30000, 30000);
            var graph = Graph(Edge(Outdoor(10100, 10000), t, "Newbie Portal", maxLevel: 30));

            Assert.AreEqual("Portal,Walk", Kinds(Plan(graph, Player(p, level: 30), t)));
            Assert.AreEqual("Walk", Kinds(Plan(graph, Player(p, level: 31), t)));
            Assert.AreEqual("Portal,Walk", Kinds(Plan(graph, Player(p, level: 1), t)), "MinLevel 0 and MaxLevel 30 admit level 1");
        }

        [TestMethod]
        public void QuestGated_flagged_Locked_and_ungated_detour_under_5000_wins()
        {
            var p = Outdoor(10000, 10000);
            var t = Outdoor(30000, 30000);
            var gated = Edge(Outdoor(10100, 10000), t, "Locked Door", questGated: true);

            // only the gated portal: used, flagged Locked, costs the 5000 penalty on top of walk 100 + hop 50
            var only = Plan(Graph(gated), Player(p), t);
            Assert.AreEqual("Portal,Walk", Kinds(only));
            Assert.AreEqual(NavStepFlags.Locked, only.Steps[0].Flags & NavStepFlags.Locked);
            Assert.AreEqual(100 + 50 + 5000, only.Cost, 1e-6);

            // plus an ungated two-hop detour via a dungeon that costs 100 + 50 + 50 = 200: the detour wins
            var dungeon = (ushort)0xF001;
            var detour = Graph(gated,
                Edge(Outdoor(10000, 10100), Indoor(dungeon, 20, 20), "Cave Mouth"),
                Edge(Indoor(dungeon, 40, 40), t, "Cave Exit"));
            var plan = Plan(detour, Player(p), t);
            Assert.AreEqual("Portal,Portal,Walk", Kinds(plan));
            Assert.IsTrue(plan.Steps.All(s => (s.Flags & NavStepFlags.Locked) == 0));
            Assert.AreEqual(200.0 + Math.Sqrt(20 * 20 + 20 * 20), plan.Cost, 1e-3, "was 200: the walk inside the cave, landing (20,20) to exit portal (40,40), is now charged");
            Assert.AreEqual("Cave Mouth", plan.Steps[0].Name);
            Assert.AreEqual(NavStepFlags.ToIndoor, plan.Steps[0].Flags & NavStepFlags.ToIndoor);
            Assert.AreEqual(NavStepFlags.Indoor, plan.Steps[1].Flags & NavStepFlags.Indoor);
            Assert.AreEqual(Math.Sqrt(20 * 20 + 20 * 20), plan.Steps[1].Distance, 1e-3, "inside a dungeon the step shows the straight line from the landing to the exit");
        }

        [TestMethod]
        public void Recall_only_at_step0()
        {
            // a small seeded world with recalls on offer: whatever the route, a recall or gem is never anything but step 0
            var graph = NavGraph.For(SyntheticGraph(7, 120, 120, 40, 240, out var outs, out _), IsDungeon);
            var rng = new Random(11);
            var withRecall = 0;

            for (var i = 0; i < 60; i++)
            {
                var p = outs[rng.Next(outs.Count)];
                var t = outs[rng.Next(outs.Count)];
                var drop = outs[rng.Next(outs.Count)];
                var player = Player(p, 100, 0, 0, Recall("Marketplace", drop), Gem("Gem", outs[rng.Next(outs.Count)]));
                var plan = Plan(graph, player, t);

                Assert.AreEqual(NavClearReason.None, plan.Outcome, "an outdoor target is always at least walkable");
                Assert.AreEqual(NavStepKind.Walk, plan.Steps.Last().Kind);
                Assert.IsTrue(plan.Steps.Skip(1).All(s => s.Kind != NavStepKind.Recall && s.Kind != NavStepKind.Gem), Kinds(plan));
                if (plan.Steps[0].Kind is NavStepKind.Recall or NavStepKind.Gem)
                    withRecall++;
            }

            Assert.IsTrue(withRecall > 0, "positive control: in a sparse world with a 14 s recall on offer, some routes use one");
        }

        [TestMethod]
        public void Dungeon_start_pays_the_3d_first_leg_to_the_exit()
        {
            var d = (ushort)0xF010;
            var t = Outdoor(20000, 20000);
            var start = Indoor(d, 10, 10, 0);
            var exit = Edge(Indoor(d, 40, 50, 12), t, "Cave Exit");
            var plan = Plan(Graph(exit), Player(start), t);

            Assert.AreEqual("Portal,Walk", Kinds(plan));
            var first = Math.Sqrt(30 * 30 + 40 * 40 + 12 * 12);
            Assert.AreEqual(first, plan.Steps[0].Distance, 1e-3);
            Assert.AreEqual(first + 50, plan.Cost, 1e-3);
            Assert.AreEqual(NavStepFlags.Indoor, plan.Steps[0].Flags & NavStepFlags.Indoor);
        }

        [TestMethod]
        public void Dungeon_target_pays_the_walk_inside_from_the_landing_and_is_flagged_Indoor()
        {
            var d = (ushort)0xF020;
            var p = Outdoor(10000, 10000);
            var target = Indoor(d, 100, 100, 0);
            var graph = Graph(Edge(Outdoor(10050, 10000), Indoor(d, 5, 5, 0), "Gate"));
            var plan = Plan(graph, Player(p), target);

            Assert.AreEqual("Portal,Walk", Kinds(plan));
            Assert.AreEqual(50 + 50 + Math.Sqrt(95 * 95 + 95 * 95), plan.Cost, 1e-3, "was 100: the walk inside the dungeon, landing (5,5) to the target (100,100), is now charged");
            Assert.AreEqual(NavStepFlags.Indoor, plan.Steps[1].Flags & NavStepFlags.Indoor);
            Assert.AreEqual((uint)d, plan.Steps[1].At.Cell >> 16, "the final walk is inside the dungeon");
        }

        [TestMethod]
        public void Npc_teleport_is_a_Talk_step()
        {
            var p = Outdoor(10000, 10000);
            var t = Outdoor(30000, 30000);
            var graph = Graph(Edge(Outdoor(10100, 10000), t, "Portal Mage", source: PortalEdgeSource.NpcEmote));
            Assert.AreEqual("Talk,Walk", Kinds(Plan(graph, Player(p), t)));
        }

        [TestMethod]
        public void Unreachable_dungeon_target_gives_NoRoute()
        {
            var plan = Plan(Graph(), Player(Outdoor(10000, 10000)), Indoor(0xF030, 5, 5));
            Assert.AreEqual(NavClearReason.NoRoute, plan.Outcome);
            Assert.AreEqual(0, plan.Steps.Count);
        }

        [TestMethod]
        public void Same_seeded_query_gives_the_same_plan()
        {
            var graph = NavGraph.For(SyntheticGraph(3, 200, 200, 60, 400, out var outs, out _), IsDungeon);
            var p = Player(outs[1], 100);
            var a = Plan(graph, p, outs[300]);
            var b = Plan(graph, p, outs[300]);
            Assert.AreEqual(a.Cost, b.Cost);
            CollectionAssert.AreEqual(a.Steps.Select(s => s.Name).ToList(), b.Steps.Select(s => s.Name).ToList());
        }

        [TestMethod]
        public void NavGraph_is_cached_per_graph_and_dropped_on_invalidation()
        {
            var graph = PortalGraph.Build(new[] { Edge(Outdoor(10100, 10000), Outdoor(30000, 30000)) }, Array.Empty<UnplacedPortal>());
            var a = NavGraph.For(graph, IsDungeon);
            Assert.AreSame(a, NavGraph.For(graph, IsDungeon));

            PortalGraphCaches.InvalidateAll(new PortalGraphService(() => PortalGraph.Empty), new RouteCache());
            Assert.AreNotSame(a, NavGraph.For(graph, IsDungeon), "PortalGraphCaches.Invalidated clears the nav graph cache");
        }
    }
}
