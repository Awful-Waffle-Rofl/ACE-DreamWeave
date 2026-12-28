using System.Linq;

using ACE.Server.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Portals.Fx;

namespace ACE.Server.Tests.QuestTracker.Portals
{
    /// <summary>PortalRealm (9022) and PortalInstancing (9021): portals that leave the player's shared world are no route.</summary>
    [TestClass]
    public class PortalRealmCrossingTests
    {
        private const ushort Keep = 0x01F5;   // realm 0's Aerfalle Keep, the same landblock id as realm 1's Marketplace
        private const ushort Pit = 0x01C9;

        // the wcid 23032 shape: a dungeon portal at 0x01C9 into 0x01F5 with PortalRealm = 1
        private static PortalEdge Crossing(ushort realm = 0) =>
            new PortalEdge(0x01C9022Du, 1, 2, 3, Keep, 0x01F50224u, 23032, "Marketplace Portal", 0, 0, false, realm, PortalEdgeSource.Placed, 1, false);

        private static bool Dungeon(ushort lb) => lb == Pit || lb == Keep;

        [TestMethod]
        public void PortalRealmOne_IsNoRouteToARealmZeroTarget()
        {
            var g = PortalGraph.Build(new[] { Crossing() }, System.Array.Empty<UnplacedPortal>());

            var r = RouteFinder.Find(g, Keep, 0, SpaceKey.ForDungeon(Pit, 0), Dungeon);

            Assert.IsFalse(r.Found, "the portal lands the player in realm 1, not in realm 0's 0x01F5");
        }

        [TestMethod]
        public void PortalRealmOne_IsARouteToARealmOneTarget()
        {
            // the portal is also placed in realm 1 (an overlay), where its own realm is the destination realm
            var g = PortalGraph.Build(new[] { Crossing(realm: 1) }, System.Array.Empty<UnplacedPortal>());

            var r = RouteFinder.Find(g, Keep, 1, SpaceKey.ForDungeon(Pit, Position1()), Dungeon);

            Assert.IsTrue(r.Found);
        }

        private static uint Position1() => 1u << 16;

        [TestMethod]
        public void PortalRealmZeroPortal_StaysARouteInRealmZero()
        {
            var e = new PortalEdge(0x01C9022Du, 1, 2, 3, Keep, 0x01F50224u, 1, "Back", 0, 0, false, 0, PortalEdgeSource.Placed, 0, false);
            var g = PortalGraph.Build(new[] { e }, System.Array.Empty<UnplacedPortal>());
            Assert.IsTrue(RouteFinder.Find(g, Keep, 0, SpaceKey.ForDungeon(Pit, 0), Dungeon).Found);
        }

        [TestMethod]
        public void PortalInstancing_IsNoRoute()
        {
            var e = Edge(Holtburg, A, "Private copy", ephemeral: true);
            var g = Graph(e);

            Assert.IsFalse(Find(g, A, Out).Found, "each use lands in a fresh private copy no quest target can be in");
        }

        [TestMethod]
        public void ResolverNoLongerAsksTheGraph_ForTheCrossingPortal()
        {
            var g = PortalGraph.Build(new[] { Crossing() }, System.Array.Empty<UnplacedPortal>());
            var resolver = new QuestPinResolver(() => g, new RouteCache());
            var target = new ACE.Entity.Position(0x01F50224u, 5, 5, 0, 0, 0, 0, 1, 0);
            var player = new ACE.Entity.Position(0x01C9022Du, 5, 5, 0, 0, 0, 0, 1, 0);

            var r = resolver.Resolve(target, player, Dungeon);

            Assert.AreEqual(QuestPinMode.IndoorMarker, r.Mode, "the pin is on the target; whether Nav can route there is Nav's business");
            Assert.AreEqual(target.Cell, r.CellId);
        }

        [TestMethod]
        public void SourceRows_CarryPortalRealmAndInstancingOntoTheEdge()
        {
            var rows = new PortalSourceRows();
            rows.Portals.Add(new PortalWeenieRow { Wcid = 23032, Name = "M", DestCell = 0x01F50224u, DestRealm = 1, Ephemeral = true, DestX = 9f, DestY = 8f, DestZ = 7f });
            rows.Placements.Add(new PlacementRow { Realm = 0, Wcid = 23032, Cell = 0x01C9022Du });

            var e = WorldPortalGraphSource.BuildGraph(rows).AllEdges.Single();

            Assert.AreEqual(1, e.DestRealm);
            Assert.IsTrue(e.Ephemeral);
            Assert.AreEqual(9f, e.DestX);
            Assert.IsFalse(e.UsableIn(0));
            Assert.IsFalse(e.UsableIn(1), "instanced, so never a shared-world route");
        }

        [TestMethod]
        public void UsableIn_Rules()
        {
            Assert.IsTrue(Edge(Holtburg, A).UsableIn(0));
            Assert.IsTrue(Edge(Holtburg, A, destRealm: 2).UsableIn(2));
            Assert.IsFalse(Edge(Holtburg, A, destRealm: 2).UsableIn(0));
            Assert.IsFalse(Edge(Holtburg, A, ephemeral: true).UsableIn(0));
        }
    }
}
