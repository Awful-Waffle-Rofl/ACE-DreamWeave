using System;
using System.Linq;

using ACE.Entity;
using ACE.Server.QuestTracker.Portals.Nav;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.Nav.NavPlannerTestKit;

namespace ACE.Server.Tests.Nav
{
    /// <summary>
    /// Walking inside a dungeon is charged from where the player landed: a dungeon is not one free node. The first fixture is the shape of the
    /// Skeleton Fort to Jacob Durstan playtest (gem to the Facility Hub, two portals through the Town Network hub, a short walk) with the real
    /// distances, where the old free-walk rule priced the gem chain 340.1 against /tn's 342.3 and sent the player the long way.
    /// </summary>
    [TestClass]
    public class NavDungeonWalkCostTests
    {
        private const ushort Fh = 0xF030;

        private static readonly Position Start = Outdoor(10000, 10000);
        private static readonly Position Target = Outdoor(30092, 10000);

        // The gem drops 72 m from the facility's exit portal; the exit lands outdoors; 48 m away a portal leads into the hub, landing 26 m from
        // the hub's Arwic portal; that lands 92 m from the target. /tn drops in the hub 43 m from the same Arwic portal.
        private static NavGraph World() => Graph(
            Edge(Indoor(Fh, 72, 0, 0), Outdoor(20000, 10000), "Facility Exit"),
            Edge(Outdoor(20048, 10000), Indoor(Hub, 10, 0, 0), "Hub Portal"),
            Edge(Indoor(Hub, 36, 0, 0), Outdoor(30000, 10000), "Arwic Portal"));

        private static NavRecallOption Gem1() => Gem("Hub Gem", Indoor(Fh, 0, 0, 0));
        private static NavRecallOption Tn() => Recall("/tn Town Network", Indoor(Hub, -7, 0, 0));

        [TestMethod]
        public void The_gem_chain_pays_its_walks_inside_both_dungeons()
        {
            var plan = Plan(World(), Player(Start, recalls: Gem1()), Target);

            Assert.AreEqual("Gem,Portal,Portal,Portal,Walk", Kinds(plan));
            // gem 50; Facility Exit: 72 m inside + hop 50; Hub Portal: 48 m outdoors + hop 50; Arwic Portal: 26 m inside the hub + hop 50; 92 m walk
            Assert.AreEqual(50 + (72 + 50) + (48 + 50) + (26 + 50) + 92, plan.Cost, 1e-6);
        }

        [TestMethod]
        public void The_tn_route_pays_its_walk_inside_the_hub()
        {
            var plan = Plan(World(), Player(Start, recalls: Tn()), Target);

            Assert.AreEqual("Recall,Portal,Walk", Kinds(plan));
            // /tn 200; Arwic Portal: 43 m inside the hub + hop 50; 92 m walk
            Assert.AreEqual(200 + (43 + 50) + 92, plan.Cost, 1e-6);
        }

        [TestMethod]
        public void Tn_beats_the_three_portal_gem_chain_that_the_free_walk_rule_preferred()
        {
            var both = Plan(World(), Player(Start, recalls: new[] { Gem1(), Tn() }), Target);
            var gemOnly = Plan(World(), Player(Start, recalls: Gem1()), Target);
            var tnOnly = Plan(World(), Player(Start, recalls: Tn()), Target);

            // the near-tie: with the in-dungeon walks free (72 m + 26 m for the gem chain, 43 m for /tn) the gem chain is 340 against /tn's 342, the playtest's near-tie
            var gemFree = gemOnly.Cost - 72 - 26;
            var tnFree = tnOnly.Cost - 43;
            Assert.IsTrue(gemFree < tnFree, $"fixture: with the in-dungeon walks free the gem chain wins ({gemFree} vs {tnFree}), as it did in the playtest");

            Assert.IsTrue(tnOnly.Cost < gemOnly.Cost, $"charged, /tn is cheaper ({tnOnly.Cost} vs {gemOnly.Cost})");
            Assert.AreEqual("Recall,Portal,Walk", Kinds(both));
            Assert.AreEqual("/tn Town Network", both.Steps[0].Name);
            Assert.AreEqual(tnOnly.Cost, both.Cost, 1e-6);
        }

        [TestMethod]
        public void A_landing_near_the_exit_beats_a_nearer_portal_that_lands_far_from_it()
        {
            const ushort d = 0xF040;
            var graph = Graph(
                Edge(Outdoor(10060, 10000), Indoor(d, 5, 0, 0), "Near Landing"),
                Edge(Outdoor(10010, 10000), Indoor(d, 150, 0, 0), "Far Landing"),
                Edge(Indoor(d, 0, 0, 0), Outdoor(30000, 10000), "Cave Exit"));

            var plan = Plan(graph, Player(Start), Outdoor(30000, 10000));

            Assert.AreEqual("Portal,Portal,Walk", Kinds(plan));
            Assert.AreEqual("Near Landing", plan.Steps[0].Name, "one dungeon node used to make every landing equal, so the 10 m approach won");
            Assert.AreEqual((60 + 50) + (5 + 50), plan.Cost, 1e-6);
        }

        [TestMethod]
        public void The_walk_inside_a_dungeon_is_the_3d_line_including_height()
        {
            const ushort d = 0xF041;
            var graph = Graph(
                Edge(Outdoor(10050, 10000), Indoor(d, 0, 0, 0), "Cave Mouth"),
                Edge(Indoor(d, 3, 4, 12), Outdoor(30000, 10000), "Cave Exit"));

            var plan = Plan(graph, Player(Start), Outdoor(30000, 10000));

            Assert.AreEqual(50 + 50 + 13 + 50, plan.Cost, 1e-6, "sqrt(3^2 + 4^2 + 12^2) = 13 m inside");
            Assert.AreEqual(13f, plan.Steps[1].Distance, 1e-3f, "the step shows the same distance the cost charged");
        }

        [TestMethod]
        public void A_recall_or_gem_drop_in_a_dungeon_walks_to_a_target_in_the_same_dungeon()
        {
            const ushort d = 0xF050;
            var target = Indoor(d, 30, 40, 0);

            // a dungeon the graph has no edge for (an id past the graph's own)
            var recall = Plan(Graph(), Player(Start, recalls: Recall("Dungeon Recall", Indoor(d, 0, 0, 0))), target);
            Assert.AreEqual("Recall,Walk", Kinds(recall));
            Assert.AreEqual(200 + 50, recall.Cost, 1e-6, "recall 200 + the 50 m (3-4-5 triangle) walk inside from the drop");
            Assert.AreEqual(50f, recall.Steps[1].Distance, 1e-3f);

            var gem = Plan(Graph(), Player(Start, recalls: Gem("Dungeon Gem", Indoor(d, 0, 0, 0))), target);
            Assert.AreEqual("Gem,Walk", Kinds(gem));
            Assert.AreEqual(50 + 50, gem.Cost, 1e-6);

            // the same dungeon when the graph does have an edge into it
            var withEdge = Graph(Edge(Outdoor(10500, 10000), Indoor(d, 500, 500, 0), "Far Gate"));
            var viaGraph = Plan(withEdge, Player(Start, recalls: Gem("Dungeon Gem", Indoor(d, 0, 0, 0))), target);
            Assert.AreEqual("Gem,Walk", Kinds(viaGraph));
            Assert.AreEqual(50 + 50, viaGraph.Cost, 1e-6, "the drop beats walking to the gate and landing 500 m away");
        }

        [TestMethod]
        public void The_cost_of_a_route_equals_the_sum_of_its_steps_hops_and_walks()
        {
            var plan = Plan(World(), Player(Start, recalls: new[] { Gem1(), Tn() }), Target);

            // recompute from the steps: the reported distances are exactly what the planner charged
            var sum = 200.0 + plan.Steps.Where(s => s.Kind == NavStepKind.Portal).Sum(s => 50 + s.Distance) + plan.Steps.Last().Distance;
            Assert.AreEqual(sum, plan.Cost, 1e-3);
        }
    }
}
