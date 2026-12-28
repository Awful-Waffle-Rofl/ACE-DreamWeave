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
    /// <summary>A quest gate the character passes costs nothing and is not flagged Locked; one they do not pass keeps its penalty.</summary>
    [TestClass]
    public class NavPassedGatesTests
    {
        private const string Gate = "AcademyTokenGiven";

        private static Position Start => Outdoor(10000, 10000);
        private static Position Target => Outdoor(30000, 30000);

        private static PortalEdge Gated(string name = "Courtyard Portal", string quest = Gate, PortalEdgeSource source = PortalEdgeSource.Placed) =>
            Edge(Outdoor(10100, 10000), Target, name, questGated: true, questName: quest, source: source);

        /// <summary>An ungated two-hop detour through a dungeon: 100 + 50 + 50, plus the 28.28 m walk inside the cave from its landing (20,20) to its exit portal (40,40), = 228.28 metre-equivalents.</summary>
        private static PortalEdge[] Detour() => new[]
        {
            Edge(Outdoor(10000, 10100), Indoor(0xF001, 20, 20), "Cave Mouth"),
            Edge(Indoor(0xF001, 40, 40), Target, "Cave Exit"),
        };

        [TestMethod]
        public void APassedGate_CostsNothingAndIsNotLocked_ANotPassedOneKeepsThePenalty()
        {
            var graph = Graph(Gated());

            var passed = Plan(graph, PlayerPassing(Start, new[] { Gate }), Target);
            Assert.AreEqual("Portal,Walk", Kinds(passed));
            Assert.AreEqual(NavStepFlags.None, passed.Steps[0].Flags & NavStepFlags.Locked, "a passed gate is not Locked");
            Assert.AreEqual(100 + 50, passed.Cost, 1e-6, "and carries no 5000 penalty");

            var notPassed = Plan(graph, PlayerPassing(Start, Array.Empty<string>()), Target);
            Assert.AreEqual(NavStepFlags.Locked, notPassed.Steps[0].Flags & NavStepFlags.Locked);
            Assert.AreEqual(100 + 50 + 5000, notPassed.Cost, 1e-6);

            var unknown = Plan(graph, Player(Start), Target);
            Assert.AreEqual(100 + 50 + 5000, unknown.Cost, 1e-6, "a snapshot that says nothing about gates passes none");
        }

        [TestMethod]
        public void TwoRoutes_ThePassedGatePicksTheGatedOne_TheOtherPlayerTakesTheDetour()
        {
            var edges = new[] { Gated() }.Concat(Detour()).ToArray();
            var graph = Graph(edges);

            var passes = Plan(graph, PlayerPassing(Start, new[] { Gate }), Target);
            Assert.AreEqual("Portal,Walk", Kinds(passes));
            Assert.AreEqual("Courtyard Portal", passes.Steps[0].Name);
            Assert.AreEqual(150.0, passes.Cost, 1e-6, "the gated portal is the cheaper route once its gate costs nothing");

            var doesNot = Plan(graph, PlayerPassing(Start, new[] { "SomeOtherQuest" }), Target);
            Assert.AreEqual("Portal,Portal,Walk", Kinds(doesNot));
            Assert.AreEqual("Cave Mouth", doesNot.Steps[0].Name);
            Assert.IsTrue(doesNot.Steps.All(s => (s.Flags & NavStepFlags.Locked) == 0));
            Assert.AreEqual(200.0 + Math.Sqrt(20 * 20 + 20 * 20), doesNot.Cost, 1e-3, "was 200: the walk inside the cave, landing to exit portal, is now charged");
        }

        [TestMethod]
        public void IgnoringPortalRestrictions_PassesEveryPortalGate_EvenOneThatNamesNoQuest()
        {
            var named = Plan(Graph(Gated()), PlayerPassing(Start, null, all: true), Target);
            Assert.AreEqual(150.0, named.Cost, 1e-6);
            Assert.AreEqual(NavStepFlags.None, named.Steps[0].Flags & NavStepFlags.Locked);

            var nameless = Plan(Graph(Gated(quest: null)), PlayerPassing(Start, null, all: true), Target);
            Assert.AreEqual(150.0, nameless.Cost, 1e-6);

            var namelessNotAll = Plan(Graph(Gated(quest: null)), PlayerPassing(Start, new[] { Gate }), Target);
            Assert.AreEqual(5150.0, namelessNotAll.Cost, 1e-6, "an edge whose rows carry no quest name stays gated for a player who only passes named quests");
        }

        [TestMethod]
        public void AnNpcEmoteGate_IsAFlowGate_NotAPortalRestriction_SoItIsNeverPassed()
        {
            var talk = Gated("Greeter", quest: null, source: PortalEdgeSource.NpcEmote);
            var plan = Plan(Graph(talk), PlayerPassing(Start, new[] { Gate }, all: true), Target);

            Assert.AreEqual("Talk,Walk", Kinds(plan));
            Assert.AreEqual(NavStepFlags.Locked, plan.Steps[0].Flags & NavStepFlags.Locked);
            Assert.AreEqual(5150.0, plan.Cost, 1e-6);
        }

        [TestMethod]
        public void TheStepLabel_DropsQuestGatedForAPassedGate()
        {
            var graph = Graph(Gated());

            var passed = Plan(graph, PlayerPassing(Start, new[] { Gate }), Target).Steps[0];
            var notPassed = Plan(graph, PlayerPassing(Start, Array.Empty<string>()), Target).Steps[0];

            Assert.AreEqual("Take Courtyard Portal", NavStepText.Label(passed.Kind, passed.Flags, passed.Name));
            Assert.AreEqual("Take Courtyard Portal (quest-gated)", NavStepText.Label(notPassed.Kind, notPassed.Flags, notPassed.Name));
        }

        [TestMethod]
        public void TheNavGraph_ExposesTheGateNameOfEachEdge_AndThePortalGraphItsDistinctNames()
        {
            var plain = Edge(Outdoor(10000, 10100), Target, "Plain");
            var portalGraph = PortalGraph.Build(new[] { Gated(), Gated("Second", Gate), Gated("Other", "OtherQuest"), plain }, Array.Empty<UnplacedPortal>());
            var nav = NavGraph.For(portalGraph, IsDungeon);

            CollectionAssert.AreEquivalent(new[] { Gate, "OtherQuest" }, nav.DistinctGateNames.ToArray());
            CollectionAssert.AreEquivalent(new[] { Gate, "OtherQuest" }, portalGraph.QuestGateNames.ToArray());
            Assert.AreEqual(1, nav.GateNames.Count(n => n == "OtherQuest"));
            Assert.AreEqual(1, nav.GateNames.Count(n => n == null), "an ungated edge names no gate");
        }

        [TestMethod]
        public void ARequest_AsksTheHostForTheGraphsGateNames_AndPlansWithTheAnswer()
        {
            var graph = PortalGraph.Build(new[] { Gated() }, Array.Empty<UnplacedPortal>());

            IEnumerable<string> asked = null;

            List<NavStep> Run(NavGateFacts answer)
            {
                var jobs = new List<Action>();
                var posted = new List<Action>();
                IReadOnlyList<NavStep> steps = null;
                var env = new NavEnvironment
                {
                    Location = () => Start,
                    BuildSnapshot = () => Player(Start),
                    PassedGates = names => { asked = names.ToList(); return answer; },
                    LookupTarget = _ => NavTargetLookup.Found(new NavTarget(Target, 0, "Target")),
                    Graph = () => graph,
                    IsDungeon = IsDungeon,
                    RunBackground = jobs.Add,
                    PostToPlayer = posted.Add,
                };

                NavRequests.Ask(env, 2, true, a => steps = a.Steps);
                foreach (var j in jobs.ToArray()) j();
                foreach (var p in posted.ToArray()) p();
                return steps.ToList();
            }

            var open = Run(new NavGateFacts(new HashSet<string> { Gate }, false));
            CollectionAssert.AreEqual(new[] { Gate }, asked.ToArray(), "the gate names of the graph are what is asked");
            Assert.AreEqual(NavStepFlags.None, open[0].Flags & NavStepFlags.Locked);

            var shut = Run(NavGateFacts.None);
            Assert.AreEqual(NavStepFlags.Locked, shut[0].Flags & NavStepFlags.Locked);
        }
    }
}
