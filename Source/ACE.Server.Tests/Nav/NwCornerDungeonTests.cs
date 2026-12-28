using System;
using System.Linq;

using ACE.Entity;
using ACE.Server.Pins;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.Nav.NavPlannerTestKit;

namespace ACE.Server.Tests.Nav
{
    /// <summary>
    /// The north-west corner of the map (X below 0x08, Y above 0xF8) holds dungeon landblocks, some of which also have real outdoor
    /// ground. There a position is in a dungeon when its cell is indoor and the landblock has the dungeon shape.
    /// </summary>
    [TestClass]
    public class NwCornerDungeonTests
    {
        private const ushort Far = 0x01FD;       // corner dungeon holding the target
        private const ushort Near = 0x01FA;      // second corner dungeon, three landblocks south
        private const ushort Mixed = 0x02FC;     // corner landblock with a dungeon and outdoor ground
        private const ushort Normal = 0x01D9;    // an ordinary dungeon
        private const ushort Town = 0xA9B4;      // a building landblock

        private static PinPlaceRule.LandblockFacts Flat(uint cells = 10, int buildings = 0) => new(new byte[81], cells, buildings);

        private static PinPlaceRule.LandblockFacts? Dat(ushort lb) => lb switch
        {
            Far or Near or Mixed or Normal => Flat(),
            Town => new PinPlaceRule.LandblockFacts(Enumerable.Repeat((byte)20, 81).ToArray(), 40, 6),
            _ => null,
        };

        /// <summary>The production landblock rule over the fake dat.</summary>
        private static bool Shape(ushort lb) => PinPlaceRule.Compute(lb, Dat);

        private static uint Cell(ushort lb, ushort low) => ((uint)lb << 16) | low;

        private static bool InDungeon(ushort lb, ushort low) => PinPlaceRule.IsDungeonCell(Cell(lb, low), Shape);

        [TestMethod]
        public void CornerIndoorCell_IsInADungeon()
        {
            Assert.IsTrue(InDungeon(Far, 0x0100));
            Assert.IsTrue(InDungeon(Near, 0x0105));
            Assert.IsTrue(InDungeon(Mixed, 0x0100));
        }

        [TestMethod]
        public void CornerOutdoorOrZeroCell_IsOutdoors()
        {
            Assert.IsFalse(InDungeon(Mixed, 0x0001));
            Assert.IsFalse(InDungeon(Mixed, 0x0040));
            Assert.IsFalse(InDungeon(Mixed, 0x0000));
            Assert.IsFalse(InDungeon(Far, 0x00FF));
        }

        [TestMethod]
        public void NormalDungeon_AnyCell_IsInADungeon()
        {
            Assert.IsTrue(InDungeon(Normal, 0x0105));
            Assert.IsTrue(InDungeon(Normal, 0x0021));
            Assert.IsTrue(InDungeon(Normal, 0x0000));
        }

        [TestMethod]
        public void BuildingLandblockAndMissingDat_AreNotDungeons()
        {
            Assert.IsFalse(InDungeon(Town, 0x0105));
            Assert.IsFalse(InDungeon(Town, 0x0001));
            Assert.IsFalse(InDungeon(0x0305, 0x0105), "no dat entry");
            Assert.IsFalse(PinPlaceRule.IsDungeonCell(Cell(0x08FF, 0x0105), Shape), "no dat entry outside the corner");
        }

        [TestMethod]
        public void DungeonShape_NeedsFlatTerrainCellsAndNoBuildings()
        {
            var raised = new byte[81];
            raised[80] = 1;

            Assert.IsTrue(PinPlaceRule.HasDungeonShape(Flat()));
            Assert.IsFalse(PinPlaceRule.HasDungeonShape(new PinPlaceRule.LandblockFacts(raised, 10, 0)));
            Assert.IsFalse(PinPlaceRule.HasDungeonShape(Flat(cells: 0)));
            Assert.IsFalse(PinPlaceRule.HasDungeonShape(Flat(buildings: 1)));
            Assert.IsFalse(PinPlaceRule.HasDungeonShape(new PinPlaceRule.LandblockFacts(null, 10, 0)));
            Assert.IsFalse(PinPlaceRule.HasDungeonShape(null));
        }

        [TestMethod]
        public void CornerBounds_AreXBelow8AndYAboveF8()
        {
            Assert.IsTrue(PinPlaceRule.IsNorthWestCorner(0x00F9));
            Assert.IsTrue(PinPlaceRule.IsNorthWestCorner(0x07FF));
            Assert.IsFalse(PinPlaceRule.IsNorthWestCorner(0x08F9));
            Assert.IsFalse(PinPlaceRule.IsNorthWestCorner(0x07F8));
        }

        [TestMethod]
        public void PlayerPins_OutdoorCornerCellAllowed_IndoorCornerCellRefused()
        {
            bool Allowed(ushort lb, ushort low) => PinPlaceRule.Allowed(Cell(lb, low), l => Shape((ushort)l));

            Assert.IsTrue(Allowed(Mixed, 0x0021));
            Assert.IsFalse(Allowed(Mixed, 0x0105));
            Assert.IsFalse(Allowed(Far, 0x0105));
            Assert.IsFalse(Allowed(Normal, 0x0021), "outside the corner the cell does not matter");
            Assert.IsTrue(Allowed(Town, 0x0105));
        }

        [TestMethod]
        public void SpaceKey_DecidesByCellInTheCorner()
        {
            Assert.AreEqual(SpaceKey.ForOutdoor(0), SpaceKey.Of(Cell(Mixed, 0x0021), 0, Shape));
            Assert.AreEqual(SpaceKey.ForDungeon(Mixed, 0), SpaceKey.Of(Cell(Mixed, 0x0105), 0, Shape));
            Assert.AreEqual(SpaceKey.ForDungeon(Normal, 0), SpaceKey.Of(Cell(Normal, 0x0021), 0, Shape));
        }

        /// <summary>
        /// The real case: an outdoor start far off, a target in one corner dungeon, the only portal into it farther than a portal into
        /// another corner dungeon next door. The player walks to the right portal, takes it and walks in the dungeon (the portal step carries the
        /// first walk), and no leg walks from one dungeon to the other.
        /// </summary>
        [TestMethod]
        public void TargetInACornerDungeon_UsesItsOwnPortal_AndNeverWalksBetweenDungeons()
        {
            var start = Outdoor(20000, 20000);
            var rightEntrance = Outdoor(20000 + 1272, 20000);
            var temptingEntrance = Outdoor(20000 + 100, 20000);
            var graph = NavGraph.For(PortalGraph.Build(new[]
            {
                Edge(rightEntrance, Indoor(Far, 10, -10), "Right"),
                Edge(temptingEntrance, Indoor(Near, 10, -10), "Tempting"),
            }, Array.Empty<UnplacedPortal>()), Shape);

            var plan = NavPlanner.Plan(graph, Player(start), Indoor(Far, 50, -50), 0, "T", NavCostModel.Default);

            Assert.AreEqual(NavClearReason.None, plan.Outcome);
            CollectionAssert.AreEqual(new[] { NavStepKind.Portal, NavStepKind.Walk }, plan.Steps.Select(s => s.Kind).ToArray());
            Assert.AreEqual("Right", plan.Steps[0].Name);
            Assert.AreEqual(1272f, plan.Steps[0].Distance, 1f);
            Assert.IsTrue(plan.Steps[0].Flags.HasFlag(NavStepFlags.ToIndoor));
            Assert.IsTrue(plan.Steps[1].Flags.HasFlag(NavStepFlags.Indoor));
        }

        [TestMethod]
        public void StartInACornerDungeon_LeavesByPortal_BeforeWalkingToAnotherDungeon()
        {
            var exit = Indoor(Near, 30, -30);
            var graph = NavGraph.For(PortalGraph.Build(new[]
            {
                Edge(exit, Outdoor(20000, 20000), "Out"),
                Edge(Outdoor(20100, 20000), Indoor(Far, 10, -10), "In"),
            }, Array.Empty<UnplacedPortal>()), Shape);

            var plan = NavPlanner.Plan(graph, Player(Indoor(Near, 10, -10)), Indoor(Far, 50, -50), 0, "T", NavCostModel.Default);

            Assert.AreEqual(NavClearReason.None, plan.Outcome);
            CollectionAssert.AreEqual(new[] { "Out", "In" }, plan.Steps.Where(s => s.Kind == NavStepKind.Portal).Select(s => s.Name).ToArray());
        }

        [TestMethod]
        public void RecallDropInACornerDungeon_LandsIndoors()
        {
            var graph = NavGraph.For(PortalGraph.Build(Array.Empty<PortalEdge>(), Array.Empty<UnplacedPortal>()), Shape);
            var player = Player(Outdoor(20000, 20000), recalls: Recall("Home", Indoor(Far, 10, -10)));

            var plan = NavPlanner.Plan(graph, player, Indoor(Far, 50, -50), 0, "T", NavCostModel.Default);

            Assert.AreEqual(NavClearReason.None, plan.Outcome);
            CollectionAssert.AreEqual(new[] { NavStepKind.Recall, NavStepKind.Walk }, plan.Steps.Select(s => s.Kind).ToArray());
            Assert.IsTrue(plan.Steps[0].Flags.HasFlag(NavStepFlags.ToIndoor));
        }

        /// <summary>Outdoor ground of a corner landblock that also has a dungeon is still walked over land.</summary>
        [TestMethod]
        public void OutdoorCellsOfAMixedCornerLandblock_AreWalkedOverLand()
        {
            var start = new Position(Cell(Mixed, 0x0001), 10, 10, 0, 0, 0, 0, 1, 0u);
            var target = new Position(Cell(Mixed, 0x0002), 100, 10, 0, 0, 0, 0, 1, 0u);
            var graph = NavGraph.For(PortalGraph.Build(new[] { Edge(start, Indoor(Mixed, 10, -10), "Down") }, Array.Empty<UnplacedPortal>()), Shape);

            var plan = NavPlanner.Plan(graph, Player(start), target, 0, "T", NavCostModel.Default);

            Assert.AreEqual(NavClearReason.None, plan.Outcome);
            CollectionAssert.AreEqual(new[] { NavStepKind.Walk }, plan.Steps.Select(s => s.Kind).ToArray());
            Assert.IsFalse(plan.Steps[0].Flags.HasFlag(NavStepFlags.Indoor));

            // and the portal under the player's feet leads into the dungeon of the same landblock
            var down = NavPlanner.Plan(graph, Player(start), Indoor(Mixed, 50, -50), 0, "T", NavCostModel.Default);
            CollectionAssert.AreEqual(new[] { NavStepKind.Portal, NavStepKind.Walk }, down.Steps.Select(s => s.Kind).ToArray());
        }

        [TestMethod]
        public void PortalLandingOnCornerGround_IsAnOutdoorLanding()
        {
            var start = Outdoor(20000, 20000);
            var landing = new Position(Cell(Mixed, 0x0001), 10, 10, 0, 0, 0, 0, 1, 0u);
            var target = new Position(Cell(Mixed, 0x0002), 100, 10, 0, 0, 0, 0, 1, 0u);
            var graph = NavGraph.For(PortalGraph.Build(new[] { Edge(start, landing, "Up") }, Array.Empty<UnplacedPortal>()), Shape);

            var plan = NavPlanner.Plan(graph, Player(start), target, 0, "T", NavCostModel.Default);

            Assert.AreEqual(NavClearReason.None, plan.Outcome);
            CollectionAssert.AreEqual(new[] { NavStepKind.Portal, NavStepKind.Walk }, plan.Steps.Select(s => s.Kind).ToArray());
            Assert.IsFalse(plan.Steps[0].Flags.HasFlag(NavStepFlags.ToIndoor));
        }

        [TestMethod]
        public void SplitCornerDungeon_AnOutdoorStartIsNotAnUnmappedCell()
        {
            var a = IndoorCell(Mixed, 0x0100, 10, -10);
            var b = IndoorCell(Mixed, 0x0101, 90, -90);
            var graph = NavGraph.For(PortalGraph.Build(new[] { Edge(a, b, "Inside") }, Array.Empty<UnplacedPortal>()), Shape,
                FakeComponents((a.Cell, 0), (b.Cell, 1)));

            Assert.IsTrue(graph.Splits(Mixed), "control: the landblock is split");
            Assert.IsTrue(graph.StartIsUnmapped(Cell(Mixed, 0x0102)), "control: an unnamed dungeon cell");
            Assert.IsFalse(graph.StartIsUnmapped(Cell(Mixed, 0x0001)), "outdoor ground is in no component");
        }

        [TestMethod]
        public void RouteFinder_EdgesDecideByCell_ALandblockTargetMeansItsDungeon()
        {
            var ground = new Position(Cell(Mixed, 0x0001), 10, 10, 0, 0, 0, 0, 1, 0u);
            var graph = PortalGraph.Build(new[] { Edge(ground, Indoor(Mixed, 10, -10), "Down") }, Array.Empty<UnplacedPortal>());

            var route = RouteFinder.Find(graph, Mixed, 0, SpaceKey.ForOutdoor(0), Shape);

            Assert.IsTrue(route.Found);
            Assert.AreEqual(1, route.Route.ShortestHops);
        }
    }
}
