using System.Linq;

using ACE.Entity;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.Nav.NavPlannerTestKit;

namespace ACE.Server.Tests.Nav
{
    /// <summary>Home-realm-aware planning: a recall lands in its drop realm, a portal with no PortalRealm in the player's HOME realm.</summary>
    [TestClass]
    public class NavPlannerRealmTests
    {
        private static readonly Position HubTn = Indoor(Hub, 70, -80, 0.005f);
        private static readonly Position HubDn = Indoor(Hub, 70, -85, 0.005f);

        // Realm 1 player, home 1, standing far from the target T (also realm 1). The hub (landblock 0x0007) has a realm 0
        // portal to a spot right beside T and no PortalRealm: it lands the player in their HOME realm, 1. Realm 1 replaces the
        // hub's rows with its own overlay (as a real realm does), whose portal goes nowhere useful, so only /tn reaches the near portal.
        private static (NavGraph graph, NavPlayerSnapshot player, Position target) HubWorld(ushort realm = 1, ushort home = 1)
        {
            var p = Outdoor(10000, 10000, InstanceOf(realm));
            var t = Outdoor(30000, 30000, InstanceOf(realm));
            var graph = Graph(
                Edge(Indoor(Hub, 60, -80), Outdoor(30010, 30000), "Hub Portal to Holtburg", realm: 0),
                Edge(Indoor(Hub, 60, -85), Outdoor(5000, 5000), "Realm 1 Hub Portal", realm: 1, destRealm: 1));
            var player = Player(p, 50, realm, home,
                Recall("Town Network", HubTn, 0),
                Recall("Drift Network", HubDn, 1));
            return (graph, player, t);
        }

        [TestMethod]
        public void Realm1_home1_tn_hub_portal_returns_realm1()
        {
            var (graph, player, target) = HubWorld();
            var plan = Plan(graph, player, target, 1);

            Assert.AreEqual(NavClearReason.None, plan.Outcome);
            Assert.AreEqual("Recall,Portal,Walk", Kinds(plan));
            Assert.AreEqual("Town Network", plan.Steps[0].Name, "/tn drops in realm 0 where the hub portal is; /dn drops in realm 1 where it is not");
            Assert.AreEqual(1, plan.Steps[2].Realm);
            Assert.AreEqual(1, plan.Steps[1].To.RealmID, "the portal has no PortalRealm: the player lands in their home realm");
            Assert.AreEqual(0, plan.Steps[1].Realm, "and takes it while standing in realm 0");
            Assert.AreEqual(200 + 50 + 10 + 10, plan.Cost, 1e-3, "14 s recall 200 + one hop 50 + 10 m inside the hub from the recall drop to the portal (was free) + 10 m from the landing to the target");
        }

        [TestMethod]
        public void Target_realm_differs_with_no_way_in_gives_OtherRealm()
        {
            var (graph, _, _) = HubWorld(realm: 0, home: 0);
            var player = Player(Outdoor(10000, 10000), 50, 0, 0); // no recall that drops in realm 1, and no portal into it
            var plan = Plan(graph, player, Outdoor(30000, 30000, InstanceOf(1)), targetRealm: 1);

            Assert.AreEqual(NavClearReason.OtherRealm, plan.Outcome);
            Assert.AreEqual(0, plan.Steps.Count);
        }

        [TestMethod]
        public void Target_realm_differs_routes_through_a_recall_that_drops_in_the_targets_realm()
        {
            var (graph, player, _) = HubWorld(realm: 0, home: 0);
            var plan = Plan(graph, player, Outdoor(5010, 5000, InstanceOf(1)), targetRealm: 1);

            Assert.AreEqual(NavClearReason.None, plan.Outcome, "the Drift Network recall drops in realm 1 and its hub portal leads on");
            Assert.AreEqual("Recall,Portal,Walk", Kinds(plan));
            Assert.AreEqual("Drift Network", plan.Steps[0].Name);

            Assert.AreEqual(NavClearReason.OtherRealm, Plan(graph, player, Outdoor(5010, 5000, InstanceOf(1)), targetRealm: 1, strict: true).Outcome, "strict still refuses another realm");
        }

        // A portal with NO PortalRealm lands the player in their HOME realm (Portal.ResolvePortalDestination), not the realm they stand in.
        [TestMethod]
        public void A_portal_without_a_PortalRealm_lands_in_the_home_realm_for_a_cross_realm_target()
        {
            var graph = Graph(Edge(Outdoor(10050, 10000), Outdoor(30010, 30000), "Plain Portal"));
            var from0 = Outdoor(10000, 10000);
            var from1 = Outdoor(10000, 10000, InstanceOf(1));

            var up = Plan(graph, Player(from0, 50, realm: 0, home: 1), Outdoor(30050, 30000, InstanceOf(1)), targetRealm: 1);
            Assert.AreEqual("Portal,Walk", Kinds(up), "realm 0, home 1: the plain portal lands in realm 1");
            Assert.AreEqual(1, up.Steps[0].To.RealmID);
            Assert.AreEqual(0, up.Steps[0].Realm);

            Assert.AreEqual(NavClearReason.OtherRealm, Plan(graph, Player(from0, 50, realm: 0, home: 0), Outdoor(30050, 30000, InstanceOf(1)), targetRealm: 1).Outcome,
                "realm 0, home 0: it lands in realm 0, so realm 1 is not reachable");

            var down = Plan(graph, Player(from1, 50, realm: 1, home: 0), Outdoor(30050, 30000), targetRealm: 0);
            Assert.AreEqual("Portal,Walk", Kinds(down), "realm 1, home 0: the plain portal lands in realm 0");
            Assert.AreEqual(0, down.Steps[0].To.RealmID);

            Assert.AreEqual(NavClearReason.OtherRealm, Plan(graph, Player(from1, 50, realm: 1, home: 1), Outdoor(30050, 30000), targetRealm: 0).Outcome,
                "realm 1, home 1: it lands in realm 1, so realm 0 is not reachable");
        }

        [TestMethod]
        public void A_search_cut_off_by_the_settle_cap_is_NoRoute_not_OtherRealm()
        {
            var graph = Graph(Edge(Outdoor(10050, 10000), Outdoor(30010, 30000, InstanceOf(1)), "Drift Marae Lassel", destRealm: 1));
            var player = Player(Outdoor(10000, 10000), 50, 0, 0);
            var target = Outdoor(30050, 30000, InstanceOf(1));

            Assert.AreEqual(NavClearReason.None, Plan(graph, player, target, targetRealm: 1).Outcome, "control: uncapped, the route exists");

            var capped = NavPlanner.Plan(graph, player, target, 1, "Target", NavCostModel.Default, popLimit: 1);
            Assert.AreEqual(NavClearReason.NoRoute, capped.Outcome, "the cap proved nothing about the realm: not \"in another realm\"");

            var noWay = NavPlanner.Plan(Graph(), player, target, 1, "Target", NavCostModel.Default, popLimit: 1);
            Assert.AreEqual(NavClearReason.OtherRealm, noWay.Outcome, "a search that ran to its end without reaching the realm is OtherRealm, even with a cap set");
        }

        [TestMethod]
        public void Strict_mode_drops_cross_realm_states()
        {
            var (graph, player, target) = HubWorld();

            Assert.AreEqual("Recall,Portal,Walk", Kinds(Plan(graph, player, target, 1, strict: false)), "positive control: the cross-realm route exists");
            var strict = Plan(graph, player, target, 1, strict: true);
            Assert.AreEqual("Walk", Kinds(strict), "strict: the /tn drop is in realm 0 and the player is in realm 1, so no route through it");
        }

        [TestMethod]
        public void Portal_without_PortalRealm_lands_in_HOME_realm_not_current_realm()
        {
            // realm 0 player whose home is realm 1: a portal with no PortalRealm sends them to realm 1, so it cannot be used to reach a realm 0 target
            var p = Outdoor(10000, 10000);
            var t = Outdoor(30000, 30000);
            var portal = Edge(Outdoor(10100, 10000), t, "Plain Portal");
            var plan = Plan(Graph(portal), Player(p, 50, 0, 1), t);
            Assert.AreEqual("Walk", Kinds(plan));

            // control: the same player with home realm 0 uses it
            Assert.AreEqual("Portal,Walk", Kinds(Plan(Graph(portal), Player(p, 50, 0, 0), t)));

            // an explicit PortalRealm 0 lands in realm 0 whatever the home realm is
            var explicit0 = Edge(Outdoor(10100, 10000), t, "Realm 0 Portal", destRealm: 0);
            Assert.AreEqual("Portal,Walk", Kinds(Plan(Graph(explicit0), Player(p, 50, 0, 1), t)));
        }

        [TestMethod]
        public void Ephemeral_and_foreign_DestRealm_never_used_to_end_in_other_realm()
        {
            var p = Outdoor(10000, 10000, InstanceOf(1));
            var t = Outdoor(30000, 30000, InstanceOf(1));
            var ephemeral = Edge(Outdoor(10100, 10000), t, "Private Copy", destRealm: 1, ephemeral: true);
            var foreign = Edge(Outdoor(10200, 10000), t, "Realm 2 Portal", destRealm: 2);
            var player = Player(p, 50, 1, 1);

            var none = Plan(Graph(ephemeral, foreign), player, t, 1);
            Assert.AreEqual("Walk", Kinds(none), "neither can end in realm 1's shared world");

            // positive control: a portal that names realm 1 is used, even though it is farther away
            var ok = Edge(Outdoor(13000, 10000), t, "Realm 1 Portal", destRealm: 1);
            var plan = Plan(Graph(ephemeral, foreign, ok), player, t, 1);
            Assert.AreEqual("Portal,Walk", Kinds(plan));
            Assert.AreEqual("Realm 1 Portal", plan.Steps[0].Name);
        }

        [TestMethod]
        public void Recall_drop_realm_selects_the_departure_edges()
        {
            // the hub holds a base (realm 0) portal that goes nowhere useful, and a realm 1 overlay portal beside the target.
            // /dn drops in realm 1, so it reads the overlay; /tn drops in realm 0 and reads the base row.
            var p = Outdoor(10000, 10000, InstanceOf(1));
            var t = Outdoor(30000, 30000, InstanceOf(1));
            var baseEdge = Edge(Indoor(Hub, 60, -80), Outdoor(45000, 45000), "Base Hub Portal", realm: 0);
            var overlay = Edge(Indoor(Hub, 60, -85), Outdoor(30010, 30000), "Realm 1 Hub Portal", realm: 1, destRealm: 1);
            var graph = Graph(baseEdge, overlay);
            var player = Player(p, 50, 1, 1, Recall("Town Network", HubTn, 0), Recall("Drift Network", HubDn, 1));

            var plan = Plan(graph, player, t, 1);
            Assert.AreEqual("Recall,Portal,Walk", Kinds(plan));
            Assert.AreEqual("Drift Network", plan.Steps[0].Name);
            Assert.AreEqual("Realm 1 Hub Portal", plan.Steps[1].Name);
        }

        [TestMethod]
        public void Realm1_home0_plain_portal_cannot_end_in_realm1()
        {
            var p = Outdoor(10000, 10000, InstanceOf(1));
            var t = Outdoor(30000, 30000, InstanceOf(1));
            var plain = Edge(Outdoor(10100, 10000), t, "Plain Portal");
            Assert.AreEqual("Walk", Kinds(Plan(Graph(plain), Player(p, 50, 1, 0), t, 1)), "home realm 0: it lands in realm 0");
            Assert.AreEqual("Portal,Walk", Kinds(Plan(Graph(plain), Player(p, 50, 1, 1), t, 1)), "home realm 1: it lands in realm 1");
        }

        [TestMethod]
        public void Step_records_carry_realm_and_space()
        {
            var (graph, player, target) = HubWorld();
            var plan = Plan(graph, player, target, 1);

            var recall = plan.Steps[0];
            Assert.AreEqual(0, recall.To.RealmID, "TN drops in realm 0");
            Assert.AreEqual(NavStepFlags.NoWaypoint | NavStepFlags.ToIndoor, recall.Flags);
            Assert.AreEqual((uint)Hub, recall.To.Cell >> 16);
            Assert.AreEqual(0u, recall.To.Instance);

            var last = plan.Steps.Last();
            Assert.AreEqual(NavStepKind.Walk, last.Kind);
            Assert.IsNull(last.To);
            Assert.AreEqual(InstanceOf(1), last.At.Instance);
        }
    }
}
