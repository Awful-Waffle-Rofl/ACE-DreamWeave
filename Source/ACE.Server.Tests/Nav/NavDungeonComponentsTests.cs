using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.Nav.NavPlannerTestKit;

namespace ACE.Server.Tests.Nav
{
    /// <summary>
    /// The planner's dungeon components: a dungeon landblock with rooms joined only by a portal is not one connected space.
    /// Dungeon D (0xF100) has cell A (component 0) and cell B (component 1); a portal inside D joins them.
    /// </summary>
    [TestClass]
    public class NavDungeonComponentsTests
    {
        private const ushort D = 0xF100;
        private const ushort Other = 0xF200;
        private const ushort CellA = 0x0100;
        private const ushort CellB = 0x0101;

        private static readonly Func<ushort, IReadOnlyDictionary<uint, int>> TwoRooms =
            FakeComponents(((uint)D << 16 | CellA, 0), ((uint)D << 16 | CellB, 1));

        private static readonly Func<ushort, IReadOnlyDictionary<uint, int>> NoComponents = null;

        private static Position InA(float x = 10f) => IndoorCell(D, CellA, x, 10f, 0f);

        private static Position InB(float x = 10f) => IndoorCell(D, CellB, x, 10f, 0f);

        private static Position Exit => Outdoor(50 * 192 + 20, 60 * 192 + 20);

        /// <summary>The portal inside D that joins room A to room B.</summary>
        private static PortalEdge AToB() => Edge(IndoorCell(D, CellA, 20f, 10f, 0f), IndoorCell(D, CellB, 30f, 10f, 0f), "Inner Portal");

        private static PortalEdge OutOfB() => Edge(IndoorCell(D, CellB, 40f, 10f, 0f), Exit, "Exit Portal");

        [TestMethod]
        public void StartInOneRoomTargetInAnother_WithAnInnerPortal_TakesThePortalThenWalks()
        {
            var plan = Plan(Graph(TwoRooms, AToB()), Player(InA()), InB());

            Assert.AreEqual(NavClearReason.None, plan.Outcome);
            Assert.AreEqual("Portal,Walk", Kinds(plan));
            Assert.AreEqual("Inner Portal", plan.Steps[0].Name);
        }

        [TestMethod]
        public void StartInOneRoomTargetInAnother_WithNoPortalBack_IsNoRoute_WhereTodaysCodeWalks()
        {
            // D is split (A to B has a portal) and nothing leads from B back to A, so a player in B cannot reach room A on foot or by portal.
            var split = Plan(Graph(TwoRooms, AToB()), Player(InB()), InA());
            Assert.AreEqual(NavClearReason.NoRoute, split.Outcome, "the rooms are different components and no portal leads back");

            var today = Plan(Graph(AToB()), Player(InB()), InA());
            Assert.AreEqual("Walk", Kinds(today), "with components off the dungeon is one connected space, as before (the walk inside is still charged by length)");
        }

        [TestMethod]
        public void StartInOneRoom_WithTheOnlyExitInTheOther_GoesThroughTheInnerPortal()
        {
            var plan = Plan(Graph(TwoRooms, AToB(), OutOfB()), Player(InA()), Outdoor(50 * 192 + 40, 60 * 192 + 40));

            Assert.AreEqual(NavClearReason.None, plan.Outcome);
            Assert.AreEqual("Portal,Portal,Walk", Kinds(plan));
            Assert.AreEqual("Inner Portal", plan.Steps[0].Name);
            Assert.AreEqual("Exit Portal", plan.Steps[1].Name);
        }

        [TestMethod]
        public void AnExitInTheStartRoom_StillWorksAndSkipsTheInnerPortal()
        {
            var exitA = Edge(IndoorCell(D, CellA, 5f, 10f, 0f), Exit, "Near Exit");
            var plan = Plan(Graph(TwoRooms, AToB(), OutOfB(), exitA), Player(InA()), Outdoor(50 * 192 + 40, 60 * 192 + 40));

            Assert.AreEqual("Portal,Walk", Kinds(plan));
            Assert.AreEqual("Near Exit", plan.Steps[0].Name);
        }

        [TestMethod]
        public void AProviderThatThrowsOrReturnsNothing_GivesTodaysPlan()
        {
            var edge = OutOfB();
            var baseline = Plan(Graph(edge), Player(InA()), InB());
            Assert.AreEqual("Walk", Kinds(baseline));

            Func<ushort, IReadOnlyDictionary<uint, int>> throws = _ => throw new InvalidOperationException("no dat");
            Func<ushort, IReadOnlyDictionary<uint, int>> nothing = _ => null;

            foreach (var provider in new[] { throws, nothing })
            {
                var plan = Plan(Graph(provider, AToB(), edge), Player(InA()), InB());
                Assert.AreEqual(Kinds(Plan(Graph(AToB(), edge), Player(InA()), InB())), Kinds(plan), "the same plan as with components off");
                Assert.AreEqual(Plan(Graph(AToB(), edge), Player(InA()), InB()).Cost, plan.Cost, 1e-6);
            }
        }

        [TestMethod]
        public void ComponentsOff_IsTodaysPlanForTheSameEdges()
        {
            var off = Plan(Graph(NoComponents, AToB(), OutOfB()), Player(InA()), InB());
            var plain = Plan(Graph(AToB(), OutOfB()), Player(InA()), InB());

            Assert.AreEqual("Walk", Kinds(off));
            Assert.AreEqual(Kinds(plain), Kinds(off));
            Assert.AreEqual(plain.Cost, off.Cost, 1e-6);
        }

        [TestMethod]
        public void AnUnsplitLandblock_WithSeveralComponents_PlansExactlyAsOriginMasterDoes()
        {
            // D has an exit in room A only and no portal inside it, so D is not split. The dat says room B is another component, but an unsplit
            // dungeon is one connected space as it was before components existed: nothing about its partition is believed.
            var exitA = Edge(IndoorCell(D, CellA, 5f, 10f, 0f), Exit, "Near Exit");
            var graph = Graph(TwoRooms, exitA);
            var far = Outdoor(50 * 192 + 40, 60 * 192 + 40);

            Assert.IsFalse(graph.Splits(D));
            Assert.AreEqual(1, graph.DungeonCount, "one node for the whole landblock");

            foreach (var start in new[] { InA(), InB() })
            {
                foreach (var target in new[] { far, InA(), InB() })
                {
                    var withComponents = Plan(graph, Player(start), target);
                    var master = Plan(Graph(exitA), Player(start), target);

                    Assert.AreEqual(master.Outcome, withComponents.Outcome);
                    Assert.AreEqual(Kinds(master), Kinds(withComponents));
                    Assert.AreEqual(master.Cost, withComponents.Cost, 1e-9);
                }
            }

            Assert.AreEqual("Portal,Walk", Kinds(Plan(graph, Player(InB()), far)), "from room B too: today's code walks to the exit");
        }

        [TestMethod]
        public void ASplitLandblock_StillRespectsItsComponents_ForTheStartCellAndTheStraightWalk()
        {
            var exitA = Edge(IndoorCell(D, CellA, 5f, 10f, 0f), Exit, "Near Exit");
            var graph = Graph(TwoRooms, AToB(), exitA);

            Assert.IsTrue(graph.Splits(D));

            // Start in room B: the exit is in room A and nothing leads back, so there is no route on foot or by portal.
            Assert.AreEqual(NavClearReason.NoRoute, Plan(graph, Player(InB()), Outdoor(50 * 192 + 40, 60 * 192 + 40)).Outcome);

            // From room A the exit is reachable, and room B only through the portal.
            Assert.AreEqual("Portal,Walk", Kinds(Plan(graph, Player(InA()), Outdoor(50 * 192 + 40, 60 * 192 + 40))));
            Assert.AreEqual("Portal,Walk", Kinds(Plan(graph, Player(InA()), InB())));
        }

        [TestMethod]
        public void AnInnerPortal_SplitsItsLandblockIntoOneNodePerComponent_AndOnlyThatLandblock()
        {
            var otherExit = Edge(IndoorCell(Other, CellA, 5f, 10f, 0f), Exit, "Other Exit");
            var provider = FakeComponents(((uint)D << 16 | CellA, 0), ((uint)D << 16 | CellB, 1), ((uint)Other << 16 | CellA, 0), ((uint)Other << 16 | CellB, 1));
            var graph = Graph(provider, AToB(), OutOfB(), otherExit);

            Assert.IsTrue(graph.Splits(D));
            Assert.IsFalse(graph.Splits(Other), "no inner portal there");
            Assert.AreEqual(3, graph.DungeonCount, "D has two nodes, the other landblock one");
        }

        [TestMethod]
        public void ACellTheMapDoesNotName_IsComponentZeroAndConnected()
        {
            var stray = IndoorCell(D, 0x0155, 10f, 10f, 0f);
            var plan = Plan(Graph(TwoRooms, AToB()), Player(stray), InA());

            Assert.AreEqual(NavClearReason.None, plan.Outcome);
            Assert.AreEqual("Walk", Kinds(plan), "no evidence of a wall between an unnamed cell and room A");
        }

        [TestMethod]
        public void TheNavGraphCache_KeysOnTheComponentsProviderAsWellAsTheDungeonRule()
        {
            var portalGraph = PortalGraph.Build(new[] { AToB() }, Array.Empty<UnplacedPortal>());
            var other = FakeComponents(((uint)D << 16 | CellA, 0), ((uint)D << 16 | CellB, 1));

            var withTwoRooms = NavGraph.For(portalGraph, IsDungeon, TwoRooms);

            Assert.AreSame(withTwoRooms, NavGraph.For(portalGraph, IsDungeon, TwoRooms), "the same provider reuses the graph");
            Assert.AreNotSame(withTwoRooms, NavGraph.For(portalGraph, IsDungeon, other), "another provider is another graph");
            Assert.AreNotSame(withTwoRooms, NavGraph.For(portalGraph, IsDungeon), "components off is another graph");

            var off = NavGraph.For(portalGraph, IsDungeon, null);
            Assert.AreSame(off, NavGraph.For(portalGraph, IsDungeon));
            Assert.AreEqual(1, off.DungeonCount);
            Assert.AreEqual(2, NavGraph.For(portalGraph, IsDungeon, TwoRooms).DungeonCount);
        }

        [TestMethod]
        public void TheProductionProvider_AsTwoSeparateMethodGroupConversions_IsTheSameCacheKey()
        {
            // Player_Nav builds the provider by converting the NavCellComponents.FromDat method group on every plan; the cache key must see one provider.
            Func<ushort, IReadOnlyDictionary<uint, int>> first = NavCellComponents.FromDat;
            Func<ushort, IReadOnlyDictionary<uint, int>> second = NavCellComponents.FromDat;
            var portalGraph = PortalGraph.Build(new[] { OutOfB() }, Array.Empty<UnplacedPortal>()); // no inner portal: the provider is never asked

            Assert.AreEqual(first, second);
            Assert.AreSame(NavGraph.For(portalGraph, IsDungeon, first), NavGraph.For(portalGraph, IsDungeon, second));
        }

        private static Func<ushort, IReadOnlyDictionary<uint, int>> CapturingProvider(IReadOnlyDictionary<uint, int> map) => lb => lb == D ? map : null;

        [TestMethod]
        public void ACapturingLambda_IsOneCacheKeyPerClosure_SoItIsNotAProductionShape()
        {
            // A lambda that captures state is a new delegate target per closure, so a provider built like that on every plan would miss the
            // cache each time. Production passes a static method group, which is why TheProductionProvider test above holds.
            var portalGraph = PortalGraph.Build(new[] { AToB() }, Array.Empty<UnplacedPortal>());

            var map = TwoRooms(D);

            var one = CapturingProvider(map);
            Assert.AreSame(NavGraph.For(portalGraph, IsDungeon, one), NavGraph.For(portalGraph, IsDungeon, one), "the very same delegate hits");
            Assert.AreNotSame(NavGraph.For(portalGraph, IsDungeon, one), NavGraph.For(portalGraph, IsDungeon, CapturingProvider(map)), "a fresh closure is a fresh key");
        }

        [TestMethod]
        public void TheCellComponentsHelper_FailuresReadAsOneConnectedSpace()
        {
            var off = NavCellComponents.Off;
            Assert.IsFalse(off.Enabled);
            Assert.IsTrue(off.Same(0xF1000100, 0xF1000101));
            Assert.AreEqual(0, off.ComponentOf(0xF1000101));

            var on = new NavCellComponents(TwoRooms);
            Assert.IsFalse(on.Same(0xF1000100, 0xF1000101));
            Assert.IsTrue(on.Same(0xF1000100, 0xF1000100));
            Assert.IsFalse(on.Same(0xF1000100, 0xF2000100), "two landblocks are never one space");
            Assert.AreEqual(1, on.ComponentOf(0xF1000101));
            Assert.AreEqual(2, on.ComponentCount(D));
            Assert.AreEqual(1, on.ComponentCount(0xF300), "an unreadable landblock counts as one component");
            Assert.IsTrue(on.Same(0xF3000100, 0xF3000101), "and reads as connected");
        }

        private sealed class StubHost : INavHost
        {
            public Position NavLocation => null;
            public bool NavPlanRunning { get; set; }
            public NavPlayerSnapshot BuildNavSnapshot() => null;
            public NavTargetLookup LookupNavTarget(int indicator) => NavTargetLookup.Gone();
            public NavTargetLookup LookupNavGuide(string guideId) => NavTargetLookup.Gone();
            public void NavPost(Action work) { }
            public void NavSend(byte[] body) { }
            public void NavSay(string line) { }
        }

        [TestMethod]
        public void TheWiring_CarriesTheComponentsProviderToTheRequest_AndDefaultsToOff()
        {
            var host = new StubHost();

            var on = NavWiring.Create(host, () => true, () => null, () => false, IsDungeon, () => NavCostModel.Default, components: () => TwoRooms);
            Assert.AreSame(TwoRooms, on.Components());

            var off = NavWiring.Create(host, () => true, () => null, () => false, IsDungeon, () => NavCostModel.Default);
            Assert.IsNull(off.Components(), "no provider: components off, today's behaviour");
            Assert.IsNull(new NavEnvironment().Components(), "an environment built without wiring has components off too");

            Assert.AreEqual(NavGateFacts.None, off.PassedGates(Array.Empty<string>()), "the default host passes no gate");
        }
    }
}
