using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.Tests.QuestTracker;
using ACE.Server.Tests.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.Nav.NavPlannerTestKit;
using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.Nav
{
    /// <summary>Nav to a quest npc that is placed only in a realm (landblock_instance_realm): quest step -> LocateTarget -> NavPlanner.</summary>
    [TestClass]
    public class NavRealmNpcTests
    {
        private const uint Wcid = 1008175;

        private static (QuestPinPlanner planner, QuestGuide guide, PortalGraph graph) World(Position npcAt, params PortalEdge[] edges)
        {
            var graph = PortalGraph.Build(edges, System.Array.Empty<UnplacedPortal>());
            var placements = new FakePlacements();
            placements.Map[Wcid] = new List<WcidPlacement> { new(npcAt.Cell, npcAt.PositionX, npcAt.PositionY, npcAt.PositionZ, 1) };
            var planner = new QuestPinPlanner(new QuestPinResolver(() => graph, new RouteCache(), () => false), IsDungeon, placements);
            var guide = Guide("G", new[] { Step("s", Manual(), npc: (int)Wcid) }, giver: new QuestGuideGiver(30991, "Greeter"), realm: 1);
            return (planner, guide, graph);
        }

        [TestMethod]
        public void ARealmOnlyNpc_IsRoutedThroughTheRealmPortal()
        {
            var player = Outdoor(10000, 10000, InstanceOf(1));
            var npc = Outdoor(30000, 30000, InstanceOf(1));
            var (planner, guide, graph) = World(npc, Edge(Outdoor(10050, 10000, InstanceOf(1)), Outdoor(30010, 30000, InstanceOf(1)), "Realm 1 Camp Portal", realm: 1, destRealm: 1));

            var target = planner.LocateTarget(guide, guide.Steps[0], player, out var pending);

            Assert.IsFalse(pending);
            Assert.IsNotNull(target, "the realm-only npc has a target (it was null before realm rows were read)");
            Assert.AreEqual((ushort)1, target.RealmID);

            var plan = NavPlanner.Plan(NavGraph.For(graph, IsDungeon), Player(player, 50, 1, 1), target, target.RealmID, "Greeter", NavCostModel.Default);

            Assert.AreEqual(NavClearReason.None, plan.Outcome);
            Assert.AreEqual("Portal,Walk", Kinds(plan), "through the realm 1 portal, then the walk to the npc (28000 m of walking is the alternative)");
            Assert.AreEqual("Realm 1 Camp Portal", plan.Steps.First(s => s.Kind == NavStepKind.Portal).Name);
        }

        [TestMethod]
        public void ARealmOnlyNpc_FromRealmZero_WithNoWayIntoTheRealm_IsOtherRealm_NotAMissingTarget()
        {
            var player = Outdoor(10000, 10000);
            var npc = Outdoor(30000, 30000, InstanceOf(1));
            var (planner, guide, graph) = World(npc);

            var target = planner.LocateTarget(guide, guide.Steps[0], player, out _);

            Assert.IsNotNull(target, "the target is found; only the way in is missing");
            var plan = NavPlanner.Plan(NavGraph.For(graph, IsDungeon), Player(player), target, target.RealmID, "Greeter", NavCostModel.Default);

            Assert.AreEqual(NavClearReason.OtherRealm, plan.Outcome);
        }

        // A realm 0 portal with a PortalRealm of 1, standing near the player and landing near the npc (as "Drift Marae Lassel" does).
        private static PortalEdge IntoRealm1() =>
            Edge(Outdoor(10050, 10000), Outdoor(30010, 30000, InstanceOf(1)), "Drift Marae Lassel", destRealm: 1);

        [TestMethod]
        public void ARealmOnlyNpc_FromRealmZero_IsRoutedThroughAPortalIntoTheRealm()
        {
            var player = Outdoor(10000, 10000);
            var npc = Outdoor(30050, 30000, InstanceOf(1));
            var (planner, guide, graph) = World(npc, IntoRealm1());

            var target = planner.LocateTarget(guide, guide.Steps[0], player, out _);
            var plan = NavPlanner.Plan(NavGraph.For(graph, IsDungeon), Player(player), target, target.RealmID, "Greeter", NavCostModel.Default);

            Assert.AreEqual(NavClearReason.None, plan.Outcome, "a cross-realm route, not OtherRealm");
            Assert.AreEqual("Portal,Walk", Kinds(plan));
            var hop = plan.Steps[0];
            Assert.AreEqual("Drift Marae Lassel", hop.Name);
            Assert.AreEqual(0, hop.Realm, "taken from realm 0");
            Assert.AreEqual(1, hop.To.RealmID, "landing in realm 1");
            Assert.AreEqual(1, plan.Steps[1].Realm, "and the walk to the npc is in realm 1");

            // Strict planning still refuses another realm.
            Assert.AreEqual(NavClearReason.OtherRealm, NavPlanner.Plan(NavGraph.For(graph, IsDungeon), Player(player), target, target.RealmID, "Greeter", NavCostModel.Default, strict: true).Outcome);
        }

        // ---- the gates still apply to a cross-realm route --------------------------------------------------------------------

        private static NavPlan CrossRealmPlan(PortalEdge edge, int level = 50)
        {
            var player = Outdoor(10000, 10000);
            var npc = Outdoor(30050, 30000, InstanceOf(1));
            var (planner, guide, graph) = World(npc, edge);
            var target = planner.LocateTarget(guide, guide.Steps[0], player, out _);
            return NavPlanner.Plan(NavGraph.For(graph, IsDungeon), Player(player, level), target, target.RealmID, "Greeter", NavCostModel.Default);
        }

        [TestMethod]
        public void ALevelGatedPortalIntoTheRealm_IsOnlyARouteForAPlayerOfThatLevel()
        {
            var gated = Edge(Outdoor(10050, 10000), Outdoor(30010, 30000, InstanceOf(1)), "Drift Marae Lassel", minLevel: 60, destRealm: 1);

            Assert.AreEqual(NavClearReason.OtherRealm, CrossRealmPlan(gated, level: 50).Outcome, "level 50 cannot use it, so there is no way in");
            Assert.AreEqual("Portal,Walk", Kinds(CrossRealmPlan(gated, level: 60)));
        }

        [TestMethod]
        public void AQuestGatedPortalIntoTheRealm_IsARouteFlaggedLocked()
        {
            var plan = CrossRealmPlan(Edge(Outdoor(10050, 10000), Outdoor(30010, 30000, InstanceOf(1)), "Drift Marae Lassel", questGated: true, destRealm: 1));

            Assert.AreEqual("Portal,Walk", Kinds(plan));
            Assert.IsTrue(plan.Steps[0].Flags.HasFlag(NavStepFlags.Locked), "the step says the portal needs a quest");
        }

        [TestMethod]
        public void AnEphemeralPortalIntoTheRealm_IsNeverARoute()
        {
            var plan = CrossRealmPlan(Edge(Outdoor(10050, 10000), Outdoor(30010, 30000, InstanceOf(1)), "Private Copy", destRealm: 1, ephemeral: true));

            Assert.AreEqual(NavClearReason.OtherRealm, plan.Outcome);
        }

        [TestMethod]
        public void ASameLandblockPortalIntoTheRealmsCopyOfThatLandblock_IsRefused()
        {
            // Both ends are in landblock (156, 156): the server refuses a hop between two realm copies of one landblock.
            var plan = CrossRealmPlan(Edge(Outdoor(30000, 30000), Outdoor(30010, 30000, InstanceOf(1)), "Mirror In", destRealm: 1));

            Assert.AreEqual(NavClearReason.OtherRealm, plan.Outcome);
        }

        [TestMethod]
        public void TheRealmHop_LandsInTheNpcsRealm_AndTheWalkIsInThatRealm()
        {
            var player = Outdoor(10000, 10000);
            var npc = Outdoor(30050, 30000, InstanceOf(1));
            var (planner, guide, graph) = World(npc, IntoRealm1());
            var target = planner.LocateTarget(guide, guide.Steps[0], player, out _);
            var plan = NavPlanner.Plan(NavGraph.For(graph, IsDungeon), Player(player), target, target.RealmID, "Greeter", NavCostModel.Default);

            Assert.AreEqual(2, plan.Steps.Count);
            Assert.AreEqual(InstanceOf(1), plan.Steps[0].To.Instance, "the portal step says it lands in realm 1");
            Assert.AreEqual((ushort)1, plan.Steps[1].Realm, "and the walk is taken there");
        }
    }
}
