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
    /// Which of several copies of one destination is cheapest to route to (/test navto npc with no index): the pure chooser (<see cref="NavCheapestPick"/>,
    /// with a fake planner) and <see cref="NavRequests.PickCheapest"/> over a real planner and a small real graph.
    /// </summary>
    [TestClass]
    public class NavPickCheapestTests
    {
        private static NavTarget T(string key) => new NavTarget(Outdoor(60000, 60000), 0, key);

        private static NavPlan Route(double cost, int steps = 2) =>
            new NavPlan(NavClearReason.None, Enumerable.Range(0, steps).Select(_ => (NavStep)null).ToArray(), cost);

        private static NavPlan None(NavClearReason reason = NavClearReason.NoRoute) => new NavPlan(reason, Array.Empty<NavStep>(), 0);

        private static NavPick Choose(IReadOnlyList<NavTarget> ranked, Dictionary<string, NavPlan> plans, List<string> asked = null) =>
            NavCheapestPick.Choose(ranked, t =>
            {
                asked?.Add(t.Label);
                return plans[t.Label];
            });

        // ------------------------------------------------------------------ the chooser, with a fake planner

        [TestMethod]
        public void Choose_TheGridNearestCopyHasNoRoute_AFarOneDoes_TheFarOneWins()
        {
            var ranked = new[] { T("near"), T("mid"), T("far") };
            var pick = Choose(ranked, new() { ["near"] = None(), ["mid"] = None(), ["far"] = Route(900) });

            Assert.AreEqual(NavPickKind.Picked, pick.Kind);
            Assert.AreEqual(2, pick.Index);
            Assert.AreEqual(900, pick.Cost);
        }

        [TestMethod]
        public void Choose_TheLowestCostWins_NotTheFirstCopyThatHasARoute()
        {
            var ranked = new[] { T("near"), T("mid"), T("far") };
            var pick = Choose(ranked, new() { ["near"] = Route(800), ["mid"] = Route(120), ["far"] = Route(300) });

            Assert.AreEqual(1, pick.Index);
            Assert.AreEqual(120, pick.Cost);
        }

        [TestMethod]
        public void Choose_EqualCosts_GoToTheEarlierRankedCopy()
        {
            var ranked = new[] { T("a"), T("b"), T("c") };
            var pick = Choose(ranked, new() { ["a"] = None(), ["b"] = Route(50), ["c"] = Route(50) });

            Assert.AreEqual(1, pick.Index, "b and c cost the same: the better ranked of the two");
        }

        [TestMethod]
        public void Choose_EveryCopyNoRoute_IsNoRoute_AndAllOtherRealmIsOtherRealm()
        {
            var ranked = new[] { T("a"), T("b") };

            var none = Choose(ranked, new() { ["a"] = None(), ["b"] = None() });
            Assert.AreEqual(NavPickKind.NoRoute, none.Kind);
            Assert.AreEqual(NavClearReason.NoRoute, none.Reason);
            Assert.AreEqual(-1, none.Index);

            var other = Choose(ranked, new() { ["a"] = None(NavClearReason.OtherRealm), ["b"] = None(NavClearReason.OtherRealm) });
            Assert.AreEqual(NavClearReason.OtherRealm, other.Reason);

            var mixed = Choose(ranked, new() { ["a"] = None(NavClearReason.OtherRealm), ["b"] = None() });
            Assert.AreEqual(NavClearReason.NoRoute, mixed.Reason, "a mix is no route, not a realm answer");
        }

        [TestMethod]
        public void Choose_ARouteTheSessionWouldRefuseToFollow_IsNoRoute()
        {
            var ranked = new[] { T("long"), T("ok") };
            var pick = Choose(ranked, new() { ["long"] = Route(1, NavRouteWire.MaxSteps + 1), ["ok"] = Route(5000) });

            Assert.AreEqual(1, pick.Index, "NavRequests.Ask answers a route longer than the wire carries as NoRoute, so it cannot win");
        }

        [TestMethod]
        public void Choose_WhenTheFirstEightHaveARoute_PlansOnlyThoseEight_TheBestRankedEight()
        {
            var ranked = Enumerable.Range(0, 12).Select(i => T("c" + i)).ToArray();
            var plans = ranked.ToDictionary(t => t.Label, t => t.Label == "c11" ? Route(1) : Route(1000 - int.Parse(t.Label.Substring(1))));
            var asked = new List<string>();

            var pick = Choose(ranked, plans, asked);

            Assert.AreEqual(8, NavCheapestPick.MaxCandidates);
            CollectionAssert.AreEqual(Enumerable.Range(0, 8).Select(i => "c" + i).ToList(), asked, "only the first eight are planned, in rank order");
            Assert.AreEqual(7, pick.Index, "the ninth and later copies are never priced when an earlier batch has a route, however cheap");
        }

        [TestMethod]
        public void Choose_TheFirstEightHaveNoRoute_TheNextBatchIsPlanned_AndATenthThatRoutesIsPicked()
        {
            var ranked = Enumerable.Range(0, 12).Select(i => T("c" + i)).ToArray();
            var plans = ranked.ToDictionary(t => t.Label, t => t.Label == "c9" ? Route(500) : None());
            var asked = new List<string>();

            var pick = Choose(ranked, plans, asked);

            Assert.AreEqual(NavPickKind.Picked, pick.Kind);
            Assert.AreEqual(9, pick.Index);
            Assert.AreEqual(12, asked.Count, "the whole second batch is priced");
        }

        [TestMethod]
        public void Choose_TheNextBatchDecidesAmongItsOwnRoutes_CheapestWins_TieToTheEarlier()
        {
            var ranked = Enumerable.Range(0, 12).Select(i => T("c" + i)).ToArray();
            var plans = ranked.ToDictionary(t => t.Label, t => t.Label is "c9" or "c10" ? Route(300) : t.Label == "c11" ? Route(700) : None());

            Assert.AreEqual(9, Choose(ranked, plans).Index);

            plans["c11"] = Route(50);
            Assert.AreEqual(11, Choose(ranked, plans).Index);
        }

        [TestMethod]
        public void Choose_EveryCopyOfSeveralBatchesHasNoRoute_IsNoRoute_AfterPricingAll()
        {
            var ranked = Enumerable.Range(0, 20).Select(i => T("c" + i)).ToArray();
            var asked = new List<string>();

            var pick = Choose(ranked, ranked.ToDictionary(t => t.Label, _ => None()), asked);

            Assert.AreEqual(NavPickKind.NoRoute, pick.Kind);
            Assert.AreEqual(20, asked.Count);
        }

        [TestMethod]
        public void Choose_TwoHundredCopiesWithNoRoute_PlansAtMostFortyThenNoRoute()
        {
            var ranked = Enumerable.Range(0, 200).Select(i => T("c" + i)).ToArray();
            var asked = new List<string>();

            var pick = Choose(ranked, ranked.ToDictionary(t => t.Label, _ => None()), asked);

            Assert.AreEqual(NavPickKind.NoRoute, pick.Kind);
            Assert.AreEqual(NavClearReason.NoRoute, pick.Reason);
            Assert.AreEqual(5 * NavCheapestPick.MaxCandidates, asked.Count);
            Assert.AreEqual(40, asked.Count, "five batches of eight");
            CollectionAssert.AreEqual(ranked.Take(40).Select(t => t.Label).ToList(), asked, "the forty best ranked");
        }

        [TestMethod]
        public void Choose_ARouteInTheLastAllowedBatch_IsPicked_OneInTheNextIsNot()
        {
            var ranked = Enumerable.Range(0, 60).Select(i => T("c" + i)).ToArray();

            Assert.AreEqual(39, Choose(ranked, ranked.ToDictionary(t => t.Label, t => t.Label == "c39" ? Route(10) : None())).Index, "the fortieth copy is the last one priced");
            Assert.AreEqual(NavPickKind.NoRoute, Choose(ranked, ranked.ToDictionary(t => t.Label, t => t.Label == "c40" ? Route(10) : None())).Kind, "the forty-first never is");
        }

        [TestMethod]
        public void Choose_AStaleRequest_StopsBetweenCandidatePlans_AndAnswersStale()
        {
            var ranked = Enumerable.Range(0, 12).Select(i => T("c" + i)).ToArray();
            var plans = ranked.ToDictionary(t => t.Label, _ => None());
            var asked = new List<string>();

            var pick = NavCheapestPick.Choose(ranked, t => { asked.Add(t.Label); return plans[t.Label]; }, () => asked.Count >= 3);

            Assert.AreEqual(NavPickKind.Stale, pick.Kind);
            Assert.AreEqual(NavClearReason.Stopped, pick.Reason);
            Assert.AreEqual(3, asked.Count, "no plan after the check said stale");

            asked.Clear();
            Assert.AreEqual(NavPickKind.Stale, NavCheapestPick.Choose(ranked, t => { asked.Add(t.Label); return plans[t.Label]; }, () => true).Kind);
            Assert.AreEqual(0, asked.Count, "stale before the first plan: nothing is planned");

            asked.Clear();
            NavCheapestPick.Choose(ranked, t => { asked.Add(t.Label); return plans[t.Label]; }, () => false);
            Assert.AreEqual(12, asked.Count, "a check that stays false changes nothing");
        }

        [TestMethod]
        public void Choose_NoCandidates_IsNoRoute()
        {
            Assert.AreEqual(NavPickKind.NoRoute, NavCheapestPick.Choose(Array.Empty<NavTarget>(), _ => throw new InvalidOperationException()).Kind);
            Assert.AreEqual(NavPickKind.NoRoute, NavCheapestPick.Choose(null, _ => throw new InvalidOperationException()).Kind);
        }

        // ------------------------------------------------------------------ NavRequests.PickCheapest over the real planner

        // One outdoor start. Dungeon 0xF010 is a short hop away and its copy of the NPC is a 127 m walk from the landing; dungeon 0xF020 is a long way off
        // and its copy sits next to its landing; dungeon 0xF030 has no portal into it at all.
        private static readonly Position Start = Outdoor(100 * 192, 100 * 192);
        private static readonly Position NearPortal = Outdoor(100 * 192 + 30, 100 * 192);
        private static readonly Position FarPortal = Outdoor(100 * 192 + 900, 100 * 192);
        private static readonly Position CopyNearHop = Indoor(0xF010, 100, 100);
        private static readonly Position CopyFarHop = Indoor(0xF020, 12, 12);
        private static readonly Position CopyUnreachable = Indoor(0xF030, 12, 12);

        private static PortalGraph World() => PortalGraph.Build(new[]
        {
            Edge(NearPortal, Indoor(0xF010, 10, 10), "Near hop"),
            Edge(FarPortal, Indoor(0xF020, 10, 10), "Far hop"),
        }, Array.Empty<UnplacedPortal>());

        private static NavTarget Copy(Position at, string key) => new NavTarget(at, 0, key);

        private sealed class Rig
        {
            public Position Here = Start;
            public bool Enabled = true;
            public PortalGraph Graph = World();
            public bool GraphFailed;
            public NavPlayerSnapshot Snapshot;
            public Func<ushort, IReadOnlyDictionary<uint, int>> ComponentsProvider;
            public readonly List<Action> Jobs = new();
            public readonly List<Action> Posted = new();
            public readonly List<NavPick> Answers = new();
            public int SnapshotBuilds;
            public readonly NavEnvironment Env;
            public bool PlanRunning;
            public int FlagWrites;

            public Rig()
            {
                Env = new NavEnvironment
                {
                    Enabled = () => Enabled,
                    Location = () => Here,
                    BuildSnapshot = () => { SnapshotBuilds++; return Snapshot ?? Player(Here); },
                    Graph = () => Graph,
                    GraphFailed = () => GraphFailed,
                    IsDungeon = NavPlannerTestKit.IsDungeon,
                    Components = () => ComponentsProvider,
                    RunBackground = Jobs.Add,
                    PostToPlayer = Posted.Add,
                    PlanRunning = () => PlanRunning,
                    SetPlanRunning = v => { PlanRunning = v; FlagWrites++; },
                };
            }

            public void Pick(IReadOnlyList<NavTarget> ranked, long popLimit = 0) => NavRequests.PickCheapest(Env, ranked, Answers.Add, popLimit);

            public void Settle()
            {
                foreach (var j in Jobs.ToArray()) j();
                Jobs.Clear();
                foreach (var p in Posted.ToArray()) p();
                Posted.Clear();
            }
        }

        [TestMethod]
        public void Session_PicksTheCopyWithTheCheapestRoute_NotTheFirstListedAndNotTheGridNearest()
        {
            var rig = new Rig();
            var graph = NavGraph.For(rig.Graph, NavPlannerTestKit.IsDungeon);
            var near = Plan(graph, Player(Start), CopyNearHop);
            var far = Plan(graph, Player(Start), CopyFarHop);

            Assert.AreEqual(NavClearReason.None, near.Outcome);
            Assert.AreEqual(NavClearReason.None, far.Outcome);
            Assert.IsTrue(near.Cost < far.Cost, $"fixture: the near hop must be cheaper ({near.Cost} vs {far.Cost})");

            // Listed best-grid-rank first: the unreachable copy, then the far-hop copy, then the cheap one.
            rig.Pick(new[] { Copy(CopyUnreachable, "unreachable"), Copy(CopyFarHop, "far"), Copy(CopyNearHop, "near") });
            rig.Settle();

            Assert.AreEqual(1, rig.Answers.Count);
            Assert.AreEqual(NavPickKind.Picked, rig.Answers[0].Kind);
            Assert.AreEqual(2, rig.Answers[0].Index);
            Assert.AreEqual(near.Cost, rig.Answers[0].Cost);
        }

        [TestMethod]
        public void Session_TheGridNearestCopyIsNoRoute_TheFarOneRoutes_TheFarOneIsPicked()
        {
            var rig = new Rig();

            rig.Pick(new[] { Copy(CopyUnreachable, "unreachable"), Copy(CopyFarHop, "far") });
            rig.Settle();

            Assert.AreEqual(NavPickKind.Picked, rig.Answers.Single().Kind);
            Assert.AreEqual(1, rig.Answers.Single().Index);
        }

        [TestMethod]
        public void Session_NoCopyHasARoute_IsNoRoute()
        {
            var rig = new Rig();

            rig.Pick(new[] { Copy(CopyUnreachable, "a"), Copy(Indoor(0xF031, 1, 1), "b") });
            rig.Settle();

            Assert.AreEqual(NavPickKind.NoRoute, rig.Answers.Single().Kind);
            Assert.AreEqual(NavClearReason.NoRoute, rig.Answers.Single().Reason);
        }

        [TestMethod]
        public void Session_PlansAllCopiesOnOneBackgroundJob_AndTheAnswerComesBackThroughThePlayerThread()
        {
            var rig = new Rig();

            rig.Pick(new[] { Copy(CopyNearHop, "a"), Copy(CopyFarHop, "b"), Copy(CopyUnreachable, "c") });

            Assert.AreEqual(0, rig.Answers.Count, "nothing is planned, and nothing answered, on the calling (player) thread");
            Assert.AreEqual(1, rig.Jobs.Count, "one background job for all the copies");
            Assert.AreEqual(1, rig.SnapshotBuilds, "the snapshot is taken once, on the player thread, when the job starts");

            foreach (var j in rig.Jobs.ToArray()) j();
            rig.Jobs.Clear();

            Assert.AreEqual(0, rig.Answers.Count, "the job's result is posted to the player thread, not delivered from the job");
            Assert.AreEqual(1, rig.Posted.Count);

            rig.Posted[0]();
            Assert.AreEqual(1, rig.Answers.Count);
        }

        [TestMethod]
        public void Session_AStaleCheck_IsPassedToTheJob_AndEndsThePickBeforeItPlans()
        {
            var rig = new Rig();
            var stale = false;

            NavRequests.PickCheapest(rig.Env, new[] { Copy(CopyNearHop, "a"), Copy(CopyFarHop, "b") }, rig.Answers.Add, stale: () => stale);
            stale = true;
            rig.Settle();

            Assert.AreEqual(NavPickKind.Stale, rig.Answers.Single().Kind);
        }

        [TestMethod]
        public void Session_PopLimit_IsPassedToEveryPlan()
        {
            var rig = new Rig();
            var ranked = new[] { Copy(CopyNearHop, "a"), Copy(CopyFarHop, "b") };

            rig.Pick(ranked, popLimit: 1);
            rig.Settle();
            Assert.AreEqual(NavPickKind.NoRoute, rig.Answers[0].Kind, "a one-state budget settles nothing: the searches are cut off, which is no route");

            rig.Pick(ranked);
            rig.Settle();
            Assert.AreEqual(NavPickKind.Picked, rig.Answers[1].Kind, "the planner's own bound finds the route");
        }

        [TestMethod]
        public void Session_PlanningManyCopies_AddsNoCacheVariant_AndEvictsNone()
        {
            var rig = new Rig();
            var provider = FakeComponents((0xF0100100u, 0));
            var withComponents = NavGraph.For(rig.Graph, NavPlannerTestKit.IsDungeon, provider);
            var without = NavGraph.For(rig.Graph, NavPlannerTestKit.IsDungeon, null);
            var built = NavGraph.BuildCount;

            rig.ComponentsProvider = provider;

            // More copies than the cap, so every plan runs; the start cell is outdoors, so the components variant is the one in use.
            var ranked = Enumerable.Range(0, 12).Select(i => Copy(i % 2 == 0 ? CopyNearHop : CopyFarHop, "c" + i)).ToArray();
            rig.Pick(ranked);
            rig.Settle();
            rig.Pick(ranked);
            rig.Settle();

            Assert.AreEqual(2, rig.Answers.Count);
            Assert.AreEqual(built, NavGraph.BuildCount, "no graph was built for the picks");
            Assert.AreSame(withComponents, NavGraph.For(rig.Graph, NavPlannerTestKit.IsDungeon, provider), "the components variant is still cached");
            Assert.AreSame(without, NavGraph.For(rig.Graph, NavPlannerTestKit.IsDungeon, null), "the plain variant is still cached");
            Assert.AreEqual(built, NavGraph.BuildCount);
        }

        [TestMethod]
        public void Session_OneCopy_IsPickedWithoutPlanning_AndNothingElseIsAskedOfThePlayer()
        {
            var rig = new Rig { Graph = null };

            rig.Pick(new[] { Copy(CopyUnreachable, "only") });

            Assert.AreEqual(NavPickKind.Picked, rig.Answers.Single().Kind);
            Assert.AreEqual(0, rig.Answers.Single().Index);
            Assert.AreEqual(0, rig.Jobs.Count);
            Assert.AreEqual(0, rig.SnapshotBuilds);
        }

        [TestMethod]
        public void Session_GraphNotBuiltYet_IsPending_GraphFailed_IsFailed_RouteOff_IsDisabled()
        {
            var two = new[] { Copy(CopyNearHop, "a"), Copy(CopyFarHop, "b") };

            var building = new Rig { Graph = null };
            building.Pick(two);
            Assert.AreEqual(NavPickKind.Pending, building.Answers.Single().Kind);
            Assert.AreEqual(0, building.Jobs.Count);

            var failed = new Rig { Graph = null, GraphFailed = true };
            failed.Pick(two);
            Assert.AreEqual(NavPickKind.Failed, failed.Answers.Single().Kind);
            Assert.AreEqual(NavClearReason.GraphFailed, failed.Answers.Single().Reason);

            var off = new Rig { Enabled = false };
            off.Pick(two);
            Assert.AreEqual(NavPickKind.Disabled, off.Answers.Single().Kind);
            Assert.AreEqual(NavClearReason.Disabled, off.Answers.Single().Reason);
            Assert.AreEqual(0, off.Jobs.Count);
        }

        [TestMethod]
        public void Session_APlannerThatThrows_IsFailed_NotAnUnhandledJob()
        {
            var rig = new Rig { Snapshot = null };
            rig.Here = Start;

            // A target with a null position makes the planner throw inside the job.
            rig.Pick(new[] { new NavTarget(null, 0, "x"), new NavTarget(null, 0, "y") });
            rig.Settle();

            Assert.AreEqual(NavPickKind.Failed, rig.Answers.Single().Kind);
            Assert.AreEqual(NavClearReason.GraphFailed, rig.Answers.Single().Reason);
        }

        [TestMethod]
        public void Session_APick_TakesNoPlanFlag()
        {
            var rig = new Rig { PlanRunning = true };

            rig.Pick(new[] { Copy(CopyNearHop, "a"), Copy(CopyFarHop, "b") });
            rig.Settle();

            Assert.AreEqual(NavPickKind.Picked, rig.Answers.Single().Kind, "a plan already running does not stop a pick");
            Assert.IsTrue(rig.PlanRunning, "and the pick did not free it");
            Assert.AreEqual(0, rig.FlagWrites);
        }
    }
}
