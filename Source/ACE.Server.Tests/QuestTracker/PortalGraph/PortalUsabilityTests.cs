using System.Linq;

using ACE.Entity.Enum;
using ACE.Server.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Portals.Fx;

namespace ACE.Server.Tests.QuestTracker.Portals
{
    /// <summary>
    /// A destroyed-portal decoy (ItemUseable No, no ReportCollisions) keeps the real portal's Destination but does nothing, so the
    /// graph must not hold an edge for it. A walk-in trap (also No, but it reports collisions) and a real portal (Remote) stay.
    /// </summary>
    [TestClass]
    public class PortalUsabilityTests
    {
        private const int No = (int)Usable.No;
        private const int Remote = (int)Usable.Remote;
        private const int ReportCollisions = (int)PhysicsState.ReportCollisions;

        // 3092 = 0xC14: the retail decoy's PhysicsState, which has no ReportCollisions (0x8).
        [DataTestMethod]
        [DataRow(No, 3092, true, "a retail decoy: Useable No, 3092 has no ReportCollisions")]
        [DataRow(No, 0, true, "Useable No and an empty state")]
        [DataRow(No, 3092 | ReportCollisions, false, "a walk-in trap: Useable No but it reports collisions")]
        [DataRow(No, ReportCollisions, false, "the bare ReportCollisions bit")]
        [DataRow(Remote, 3092, false, "a real portal: Useable Remote")]
        [DataRow(Remote, 0, false, "Remote with an empty state")]
        [DataRow(0, 3092, false, "Useable Undef")]
        [DataRow(No | Remote, 3092, true, "the No bit is tested as a bit, not by equality")]
        public void IsInertDecoy_Table(int useable, int state, bool expected, string why)
        {
            Assert.AreEqual(expected, PortalUsability.IsInertDecoy(useable, state), why);
        }

        [DataTestMethod]
        [DataRow(null, null)]
        [DataRow(No, null)]
        [DataRow(null, 3092)]
        public void IsInertDecoy_AMissingPropertyKeepsTheEdge(int? useable, int? state)
        {
            Assert.IsFalse(PortalUsability.IsInertDecoy(useable, state));
        }

        [TestMethod]
        public void RetailDecoyStateValue_LacksReportCollisions()
        {
            Assert.AreEqual(0, 3092 & ReportCollisions, "the constant in the table above is the retail decoy's 3092");
        }

        private static PortalWeenieRow Row(uint wcid, string name, ushort destLb, int? useable, int? state) =>
            new PortalWeenieRow { Wcid = wcid, Name = name, DestCell = InCell(destLb), ItemUseable = useable, PhysicsState = state };

        private static PlacementRow Place(uint wcid, ushort lb) =>
            new PlacementRow { Wcid = wcid, Cell = OutCell(lb), X = 1f, Y = 2f, Z = 3f };

        [TestMethod]
        public void BuildGraph_DropsTheDecoyEdge_AndKeepsTrapRemoteAndUnknown()
        {
            var rows = new PortalSourceRows();
            rows.Portals.Add(Row(1, "Decoy", A, No, 3092));
            rows.Portals.Add(Row(2, "Trap", A, No, 3092 | ReportCollisions));
            rows.Portals.Add(Row(3, "Real", A, Remote, 3092));
            rows.Portals.Add(Row(4, "Unknown", A, null, null));
            foreach (uint w in new uint[] { 1, 2, 3, 4 })
                rows.Placements.Add(Place(w, Holtburg));

            var g = WorldPortalGraphSource.BuildGraph(rows);

            CollectionAssert.AreEquivalent(new[] { "Real", "Trap", "Unknown" }, g.AllEdges.Select(e => e.Name).ToArray());
        }

        [TestMethod]
        public void BuildGraph_DecoyIsNotUnplaced_AndNotAGeneratorEdge()
        {
            var rows = new PortalSourceRows();
            rows.Portals.Add(Row(1, "Decoy", A, No, 3092));
            rows.Portals.Add(Row(2, "Decoy placed by a generator", B, No, 3092));
            rows.Placements.Add(Place(900, Holtburg));
            rows.GeneratorSpawns.Add(new GeneratorSpawnRow { GeneratorWcid = 900, PortalWcid = 2 });

            var g = WorldPortalGraphSource.BuildGraph(rows);

            Assert.AreEqual(0, g.EdgeCount, "no generator edge for a decoy");
            Assert.AreEqual(0, g.Unplaced.Count, "an unplaced decoy would otherwise offer a gem route to a portal that does nothing");
        }
    }
}
