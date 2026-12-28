using System.Linq;

using ACE.Entity;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.Nav.NavPlannerTestKit;

namespace ACE.Server.Tests.Nav
{
    /// <summary>
    /// The planner reads the graph the source builds. A decoy portal next to the player is a 50 m hop to the target on paper, and a recall
    /// to the real portal is 250, so a graph that kept the decoy would send the player to a prop that does nothing.
    /// </summary>
    [TestClass]
    public class NavDecoyPortalTests
    {
        private const int No = 1, Remote = 0x20, DecoyState = 3092;

        private static PortalWeenieRow Row(uint wcid, string name, Position dest, int useable, int state) =>
            new PortalWeenieRow
            {
                Wcid = wcid, Name = name, DestCell = dest.Cell, DestX = dest.PositionX, DestY = dest.PositionY, DestZ = dest.PositionZ,
                ItemUseable = useable, PhysicsState = state,
            };

        private static PlacementRow Place(uint wcid, Position at) =>
            new PlacementRow { Wcid = wcid, Cell = at.Cell, X = at.PositionX, Y = at.PositionY, Z = at.PositionZ };

        // The player stands at p, the target is 5000 m away. The decoy sits 1 m from the player and lands on the target; the real portal
        // lands there too but sits at the recall's drop point, 30000 m off.
        private static (PortalGraph graph, NavPlayerSnapshot player, Position target) World(int decoyUseable, int decoyState)
        {
            var p = Outdoor(10000, 10000);
            var target = Outdoor(15000, 10000);
            var drop = Outdoor(40000, 40000);

            var rows = new PortalSourceRows();
            rows.Portals.Add(Row(1, "Destroyed Portal", target, decoyUseable, decoyState));
            rows.Portals.Add(Row(2, "Real Portal", target, Remote, 0));
            rows.Placements.Add(Place(1, Outdoor(10001, 10000)));
            rows.Placements.Add(Place(2, drop));

            return (WorldPortalGraphSource.BuildGraph(rows), Player(p, recalls: Recall("Marketplace", drop)), target);
        }

        [TestMethod]
        public void Decoy_IsNotInTheBuiltGraph_AndTheRouteTakesTheRecall()
        {
            var (portalGraph, player, target) = World(No, DecoyState);

            Assert.IsFalse(portalGraph.AllEdges.Any(e => e.Name == "Destroyed Portal"), "the decoy makes no edge");
            Assert.AreEqual(1, portalGraph.EdgeCount);

            var plan = Plan(NavGraph.For(portalGraph, IsDungeon), player, target);

            Assert.AreEqual("Recall,Portal,Walk", Kinds(plan));
            Assert.AreEqual("Real Portal", plan.Steps[1].Name);
            Assert.AreEqual(250.0, plan.Cost, 1e-6);
        }

        [TestMethod]
        public void Control_TheSameWorldWithAUsableDecoy_IsTheCheapRoute()
        {
            // Same world with the first portal made a real Remote portal: the planner takes it for a 1 m walk plus a 50 m hop. This is the
            // route a graph would plan if the source kept the decoy, so the test above fails when the filter is removed.
            var (portalGraph, player, target) = World(Remote, DecoyState);

            var plan = Plan(NavGraph.For(portalGraph, IsDungeon), player, target);

            Assert.AreEqual("Portal,Walk", Kinds(plan), "the 1 m walk to the portal is the portal step's own distance");
            Assert.AreEqual("Destroyed Portal", plan.Steps[0].Name);
            Assert.AreEqual(51.0, plan.Cost, 1e-6);
        }
    }
}
