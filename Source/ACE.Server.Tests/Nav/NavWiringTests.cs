using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Server.Pins;
using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.Tests.QuestTracker;
using ACE.Server.Tests.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.Nav.NavPlannerTestKit;

namespace ACE.Server.Tests.Nav
{
    /// <summary>
    /// The seam Player_Nav.cs is built on: <see cref="NavWiring"/> turns an <see cref="INavHost"/> (what Player implements) into one request's
    /// environment, and <see cref="NavTargets"/> are the lookups the host answers with. A request and its answer run through them here.
    /// </summary>
    [TestClass]
    public class NavWiringTests
    {
        private sealed class FakeHost : INavHost
        {
            public Position Where = Outdoor(60000, 60000);
            public PinRecord[] Pins = new PinRecord[PinBook.SlotCount + 1];
            public bool PinsEnabled = true;
            public readonly List<Action> Jobs = new();
            public readonly List<Action> Posted = new();
            public readonly List<byte[]> Sent = new();
            public readonly List<string> Said = new();
            public PortalGraph Graph;
            public int Snapshots;

            /// <summary>One request's environment over this host; the host's own queue stands in for the planner thread.</summary>
            public NavEnvironment Env() => NavWiring.Create(this, () => true, () => Graph, () => false, NavPlannerTestKit.IsDungeon,
                () => NavCostModel.Default, runBackground: Jobs.Add, nowUnix: () => 0x65000000);

            public Position NavLocation => Where;
            public bool NavPlanRunning { get; set; }

            public NavPlayerSnapshot BuildNavSnapshot()
            {
                Snapshots++;
                return Player(Where, recalls: new[] { Recall("/ls Lifestone", Outdoor(30000, 30000), 0, 10f) });
            }

            public NavTargetLookup LookupNavTarget(int indicator) => NavTargets.ForPin(Pins[indicator], indicator, PinsEnabled, "Pins are turned off.");
            public NavTargetLookup LookupNavGuide(string guideId) => NavTargetLookup.Gone();

            public void NavPost(Action work) => Posted.Add(work);
            public void NavSend(byte[] body) => Sent.Add(body);
            public void NavSay(string line) => Said.Add(line);

            public void RunPlanner() { var j = Jobs.ToArray(); Jobs.Clear(); foreach (var x in j) x(); var p = Posted.ToArray(); Posted.Clear(); foreach (var x in p) x(); }
        }

        private static PinRecord Pin(Position at, string label = "Camp", ushort realm = 0) =>
            new PinRecord(PinSource.Player, "", at.Cell, at.PositionX, at.PositionY, at.PositionZ, realm, label, "", 0, false, 0f);

        [TestMethod]
        public void A_pin_slot_request_is_looked_up_planned_and_answered_through_the_host()
        {
            var host = new FakeHost();
            host.Pins[2] = Pin(Outdoor(20000, 20000));
            host.Graph = PortalGraph.Build(Array.Empty<PortalEdge>(), Array.Empty<UnplacedPortal>());

            NavRequests.AskChat(host.Env(), 2);                   // the pin is looked up through the host
            Assert.IsTrue(host.NavPlanRunning, "the flag is the host's");
            Assert.AreEqual(1, host.Jobs.Count);
            Assert.AreEqual(1, host.Snapshots, "the snapshot is taken on the host's own thread when the job starts");

            host.RunPlanner();                                    // answered
            Assert.IsFalse(host.NavPlanRunning);
            Assert.AreEqual(2, host.Said.Count, string.Join(" | ", host.Said));
            StringAssert.StartsWith(host.Said[0], "1/1 Walk to Camp");
            Assert.AreEqual(NavRequests.AskAgainText, host.Said[1]);
        }

        [TestMethod]
        public void An_empty_slot_or_pins_off_say_so_through_the_host()
        {
            var host = new FakeHost();
            NavRequests.AskChat(host.Env(), 3);
            Assert.AreEqual("Pin 3 is empty.", host.Said.Single());

            host.Said.Clear();
            host.Pins[3] = Pin(Outdoor(20000, 20000));
            host.PinsEnabled = false;
            NavRequests.AskChat(host.Env(), 3);
            Assert.AreEqual("Pins are turned off.", host.Said.Single());
        }

        [TestMethod]
        public void Pin_lookup_follows_the_pin_and_names_it()
        {
            var a = NavTargets.ForPin(Pin(Outdoor(20000, 20000)), 1, true, "off");
            var c = NavTargets.ForPin(Pin(Outdoor(20000, 20100)), 1, true, "off");
            Assert.AreNotEqual(a.Target.Position.PositionY, c.Target.Position.PositionY);
            Assert.AreEqual("Camp", a.Target.Label);
            Assert.AreEqual("pin 4", NavTargets.ForPin(Pin(Outdoor(1, 1), label: ""), 4, true, "off").Target.Label);
        }

        // ---- indicator 0: the tracked quest's current step ----------------------------------------------------------------

        private static QuestGuide Guide(bool withPlace = true) =>
            Gd.Guide("Q", new[]
            {
                Gd.Step("a", Gd.Stamp("StepA"), pin: withPlace ? new AbsoluteLocation(Outdoor(20000, 20000).Cell, 12, 34, 0, null) : null),
                Gd.Step("b", Gd.Manual(), pin: new AbsoluteLocation(Outdoor(21000, 21000).Cell, 1, 2, 0, null)),
            }, complete: Gd.Stamp("QDone"), title: "The Quest");

        private static QuestPinPlanner Planner() => new QuestPinPlanner(new QuestPinResolver(() => null), Fx.IsDungeon);

        [TestMethod]
        public void The_quest_indicator_points_at_the_current_step_and_moves_when_the_step_changes()
        {
            var facts = new FakeTrackerFacts();
            var here = Outdoor(20100, 20100);

            var first = NavTargets.ForQuest(Guide(), false, facts, here, Planner(), QuestGuideCatalog.Empty);
            Assert.AreEqual(NavLookupState.Found, first.State);
            Assert.AreEqual(12f, first.Target.Position.PositionX);

            facts.Stamp("StepA");
            var second = NavTargets.ForQuest(Guide(), false, facts, here, Planner(), QuestGuideCatalog.Empty);
            Assert.AreEqual(1f, second.Target.Position.PositionX, "finishing a step points the next request at the next one");
        }

        [TestMethod]
        public void The_quest_indicator_says_why_it_has_nothing()
        {
            var facts = new FakeTrackerFacts();
            var here = Outdoor(20100, 20100);

            Assert.AreEqual(NavTargets.NoQuestMessage, NavTargets.ForQuest(null, false, facts, here, Planner(), QuestGuideCatalog.Empty).Message);
            Assert.AreEqual(NavLookupState.Pending, NavTargets.ForQuest(Guide(), false, facts, null, Planner(), QuestGuideCatalog.Empty).State);

            facts.Stamp("QDone");
            var done = NavTargets.ForQuest(Guide(), false, facts, here, Planner(), QuestGuideCatalog.Empty);
            Assert.AreEqual(NavLookupState.Gone, done.State);
            StringAssert.Contains(done.Message, "complete");
        }
    }
}
