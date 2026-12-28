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
    /// <summary>A step priced for a quest gate the player does not pass names that gate in chat, and never in the wire label.</summary>
    [TestClass]
    public class NavLockedGateTests
    {
        private const string Gate = "some_gate_flag";

        private static readonly Position Start = Outdoor(10000, 10000);

        [TestMethod]
        public void A_locked_step_names_its_gate_in_the_step_chat_line_but_not_in_the_wire_label()
        {
            // the only way to the target is the gated portal: it is taken priced as locked
            var start = Outdoor(10000, 10000);
            var target = Outdoor(40000, 10000);
            var graph = Graph(Edge(Outdoor(10010, 10000), target, "Shortcut", questGated: true, questName: Gate));
            var plan = Plan(graph, PlayerPassing(start, Array.Empty<string>()), target);

            Assert.AreEqual("Portal,Walk", Kinds(plan));
            Assert.AreEqual(Gate, plan.Steps[0].Gate, "the planner carries the gate the step was priced for");
            Assert.IsNull(plan.Steps[1].Gate);

            var open = Plan(graph, PlayerPassing(start, new[] { Gate }), target);
            Assert.IsNull(open.Steps[0].Gate, "a passed gate is not a locked step and names none");

            Assert.AreEqual("Take Shortcut (quest-gated)", NavStepText.Label(plan.Steps[0].Kind, plan.Steps[0].Flags, plan.Steps[0].Name), "the wire label is a shared vector and does not change");
        }

        [TestMethod]
        public void The_chat_line_of_a_locked_step_says_which_gate()
        {
            // the lone gated portal beats a 30 km walk even with the 5000 penalty
            var far = Outdoor(40000, 10000);
            var graph = PortalGraph.Build(new[] { Edge(Outdoor(10010, 10000), far, "Shortcut", questGated: true, questName: Gate) }, Array.Empty<UnplacedPortal>());
            var jobs = new List<Action>();
            var posted = new List<Action>();
            var said = new List<string>();

            var env = new NavEnvironment
            {
                Location = () => Start,
                BuildSnapshot = () => Player(Start),
                PassedGates = _ => NavGateFacts.None,
                LookupTarget = _ => NavTargetLookup.Found(new NavTarget(far, 0, "Far")),
                Graph = () => graph,
                IsDungeon = IsDungeon,
                RunBackground = jobs.Add,
                PostToPlayer = posted.Add,
                Say = said.Add,
            };

            NavRequests.AskChat(env, 0);
            foreach (var j in jobs.ToArray()) j();
            foreach (var p in posted.ToArray()) p();

            Assert.IsTrue(said.Any(l => l.Contains("Take Shortcut (quest-gated)") && l.EndsWith("[gate: " + Gate + "]")), string.Join(" | ", said));
            Assert.IsFalse(said.Any(l => l.Contains("Walk to") && l.Contains("[gate:")), "only a locked step names a gate");
        }
    }
}
