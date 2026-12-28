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
    /// The server's portal gate rule in one place, the setting-off contract (nav_dungeon_components_enabled false plans exactly as before the
    /// feature) and the safety net that replans without components when they leave no route.
    /// </summary>
    [TestClass]
    public class NavSettingOffTests
    {
        private const ushort D = 0xF100;
        private const ushort CellA = 0x0100;
        private const ushort CellB = 0x0101;
        private const string Gate = "AcademyTokenGiven";

        private static readonly Func<ushort, IReadOnlyDictionary<uint, int>> TwoRooms =
            FakeComponents(((uint)D << 16 | CellA, 0), ((uint)D << 16 | CellB, 1));

        [DataTestMethod]
        [DataRow(false, false, false, false)]
        [DataRow(false, false, true, false)]
        [DataRow(false, true, false, true)]
        [DataRow(false, true, true, false)]
        [DataRow(true, false, false, true)]
        [DataRow(true, false, true, true)]
        [DataRow(true, true, false, true)]
        [DataRow(true, true, true, true)]
        public void Passes_IsTheServersRule_IgnoreOrHasQuestAndNotCanSolve(bool ignore, bool hasQuest, bool canSolve, bool expected)
        {
            Assert.AreEqual(expected, NavGateRule.Passes(ignore, hasQuest, canSolve));
        }

        [TestMethod]
        public void Facts_WhenOff_IsNone_WhateverThePlayerHoldsOrIgnores_AndAsksNothing()
        {
            var asked = 0;
            Func<string, bool> yes = _ => { asked++; return true; };

            var off = NavGateRule.Facts(false, true, new[] { Gate }, yes, _ => false);

            Assert.AreEqual(NavGateFacts.None, off);
            Assert.IsNull(off.Passed);
            Assert.IsFalse(off.All);
            Assert.AreEqual(0, asked);
        }

        [TestMethod]
        public void Facts_WhenOn_IgnoringRestrictionsPassesAll_WithoutAskingTheQuestManager()
        {
            var asked = 0;
            Func<string, bool> yes = _ => { asked++; return true; };

            var all = NavGateRule.Facts(true, true, new[] { Gate }, yes, yes);

            Assert.IsTrue(all.All);
            Assert.AreEqual(0, asked);
        }

        [TestMethod]
        public void Facts_WhenOn_PassesTheNamesTheRuleAccepts()
        {
            var has = new HashSet<string> { "Done", "Redo" };
            var solvable = new HashSet<string> { "Redo" };

            var facts = NavGateRule.Facts(true, false, new[] { "Done", "Redo", "Never", "Absent" }, has.Contains, solvable.Contains);

            Assert.IsFalse(facts.All);
            CollectionAssert.AreEquivalent(new[] { "Done" }, facts.Passed.ToArray(), "stamped and not solvable again is passed; solvable again, or no stamp, is not");
        }

        private static PortalEdge GatedAToB() =>
            Edge(IndoorCell(D, CellA, 20f, 10f, 0f), IndoorCell(D, CellB, 30f, 10f, 0f), "Inner Portal", questGated: true, questName: Gate);

        private static PortalEdge OutOfB() => Edge(IndoorCell(D, CellB, 40f, 10f, 0f), Outdoor(50 * 192 + 20, 60 * 192 + 20), "Exit Portal");

        private static NavTarget Goal(Position at) => new NavTarget(at, 0, "Target");

        private static NavPlan PlanLikeTheSession(PortalGraph graph, Func<ushort, IReadOnlyDictionary<uint, int>> components, NavGateFacts gates, Position start, Position target)
        {
            var snapshot = Player(start) with { PassedGates = gates.Passed, PassesAllGates = gates.All };
            return NavPlanner.Plan(NavRequests.GraphFor(graph, IsDungeon, components, start), snapshot, target, 0, "Target", NavCostModel.Default);
        }

        [TestMethod]
        public void WithTheSettingOff_NullProviderAndNoGates_ThePlansAreOriginMastersPlans()
        {
            var edges = new[] { GatedAToB(), OutOfB(), Edge(Outdoor(10000, 10100), Outdoor(30000, 30000), "Gated Outdoor", questGated: true, questName: Gate) };
            var graph = PortalGraph.Build(edges, Array.Empty<UnplacedPortal>());
            var inA = IndoorCell(D, CellA, 10f, 10f, 0f);
            var inB = IndoorCell(D, CellB, 10f, 10f, 0f);
            var offFacts = NavGateRule.Facts(false, true, new[] { Gate }, _ => true, _ => false);

            foreach (var (start, target) in new[] { (inA, inB), (inA, Outdoor(50 * 192 + 40, 60 * 192 + 40)), (Outdoor(10000, 10000), Outdoor(30000, 30000)) })
            {
                // origin/master: no components, a snapshot that says nothing about gates.
                var master = Plan(NavGraph.For(graph, IsDungeon), Player(start), target);
                var off = PlanLikeTheSession(graph, null, offFacts, start, target);

                Assert.AreEqual(master.Outcome, off.Outcome);
                Assert.AreEqual(Kinds(master), Kinds(off));
                Assert.AreEqual(master.Cost, off.Cost, 1e-9);
                CollectionAssert.AreEqual(master.Steps.Select(s => s.Flags).ToArray(), off.Steps.Select(s => s.Flags).ToArray());
            }

            // And the same inputs with the setting ON are NOT today's plans, so the comparison above has teeth.
            var onFacts = NavGateRule.Facts(true, false, new[] { Gate }, _ => true, _ => false);
            var on = PlanLikeTheSession(graph, TwoRooms, onFacts, inA, inB);
            Assert.AreEqual("Portal,Walk", Kinds(on));
            Assert.AreNotEqual(Kinds(Plan(NavGraph.For(graph, IsDungeon), Player(inA), inB)), Kinds(on));
        }

        private static PortalGraph InnerPortalGraph(int minLevel = 0) =>
            PortalGraph.Build(new[] { Edge(IndoorCell(D, CellA, 20f, 10f, 0f), IndoorCell(D, CellB, 30f, 10f, 0f), "Inner Portal", minLevel: minLevel) }, Array.Empty<UnplacedPortal>());

        [TestMethod]
        public void ASplitLandblock_WithNoPortalBack_IsNoRoute_NoFallbackWalksThroughTheWall()
        {
            // D is split (A to B has a portal) and nothing leads from B back to A: NoRoute is the correct answer, not a free walk.
            var graph = InnerPortalGraph();
            var plan = PlanLikeTheSession(graph, TwoRooms, NavGateFacts.None, IndoorCell(D, CellB, 10f, 10f, 0f), IndoorCell(D, CellA, 10f, 10f, 0f));

            Assert.AreEqual(NavClearReason.NoRoute, plan.Outcome);
        }

        [TestMethod]
        public void ASplitLandblock_WhosOnlyPortalIsLevelGated_IsNoRouteForALowLevelPlayer()
        {
            var graph = InnerPortalGraph(minLevel: 100);
            var inA = IndoorCell(D, CellA, 10f, 10f, 0f);
            var inB = IndoorCell(D, CellB, 10f, 10f, 0f);

            Assert.AreEqual(NavClearReason.NoRoute, PlanLikeTheSession(graph, TwoRooms, NavGateFacts.None, inA, inB).Outcome, "level 50 cannot take the level 100 portal and cannot walk through the wall");
            Assert.AreEqual("Portal,Walk", Kinds(Plan(NavGraph.For(graph, IsDungeon, TwoRooms), Player(inA, level: 100), inB)), "a level 100 player takes it");
        }

        [TestMethod]
        public void ARouteThroughThePortal_Plans()
        {
            var plan = PlanLikeTheSession(InnerPortalGraph(), TwoRooms, NavGateFacts.None, IndoorCell(D, CellA, 10f, 10f, 0f), IndoorCell(D, CellB, 10f, 10f, 0f));

            Assert.AreEqual("Portal,Walk", Kinds(plan));
        }

        [TestMethod]
        public void AStartCellTheSplitLandblocksMapDoesNotName_PlansAsAnUnsplitDungeon_AndBothVariantsStayCached()
        {
            var graph = InnerPortalGraph();
            var unnamed = IndoorCell(D, 0x0102, 10f, 10f, 0f); // the dat's walk graph left this cell out
            var named = IndoorCell(D, CellA, 10f, 10f, 0f);
            var inB = IndoorCell(D, CellB, 10f, 10f, 0f);

            var before = NavGraph.BuildCount;
            var forNamed = NavRequests.GraphFor(graph, IsDungeon, TwoRooms, named);
            var forUnnamed = NavRequests.GraphFor(graph, IsDungeon, TwoRooms, unnamed);

            Assert.IsTrue(forNamed.Splits(D));
            Assert.IsFalse(forUnnamed.Splits(D), "the unmapped start plans with components off");

            for (var i = 0; i < 3; i++)
            {
                Assert.AreSame(forNamed, NavRequests.GraphFor(graph, IsDungeon, TwoRooms, named));
                Assert.AreSame(forUnnamed, NavRequests.GraphFor(graph, IsDungeon, TwoRooms, unnamed));
            }

            Assert.AreEqual(2, NavGraph.BuildCount - before, "one build per variant, however many requests alternate between them");

            var master = Plan(NavGraph.For(graph, IsDungeon), Player(unnamed), inB);
            var plan = PlanLikeTheSession(graph, TwoRooms, NavGateFacts.None, unnamed, inB);
            Assert.AreEqual(Kinds(master), Kinds(plan));
            Assert.AreEqual(master.Cost, plan.Cost, 1e-9);
            Assert.AreEqual("Walk", Kinds(plan));

            Assert.AreSame(NavRequests.GraphFor(graph, IsDungeon, null, unnamed), NavGraph.For(graph, IsDungeon), "components off is the off graph for any start");
        }

        [TestMethod]
        public void Facts_AsksCanSolveOnlyForNamesThePlayerHasStamped()
        {
            var hasStamp = new HashSet<string> { "Done" };
            var canSolveCalls = new List<string>();
            Func<string, bool> canSolve = q => { canSolveCalls.Add(q); return false; };

            var facts = NavGateRule.Facts(true, false, new[] { "A", "B", "Done", "C" }, hasStamp.Contains, canSolve);

            CollectionAssert.AreEqual(new[] { "Done" }, canSolveCalls, "no stamp, no CanSolve (it can read the world database on a cache miss)");
            CollectionAssert.AreEquivalent(new[] { "Done" }, facts.Passed.ToArray());
        }
    }
}
