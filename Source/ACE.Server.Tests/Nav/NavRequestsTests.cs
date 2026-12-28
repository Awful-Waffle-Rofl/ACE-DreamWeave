using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Server.Managers;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.Nav.NavPlannerTestKit;

namespace ACE.Server.Tests.Nav
{
    /// <summary>One request, one answer (<see cref="NavRequests"/>): every outcome, the one-plan flag and the request id.</summary>
    [TestClass]
    public class NavRequestsTests
    {
        private const uint Now = 0x65000000;
        private const ushort Id = 0x1234;

        /// <summary>Every outside dependency faked. Background jobs and posted results wait until the test runs them.</summary>
        private sealed class Rig
        {
            public Position Here = Outdoor(60000, 60000);
            public bool Enabled = true;
            public PortalGraph Graph;
            public bool GraphFailed;
            public NavTargetLookup Lookup;
            public NavRecallOption[] Recalls = Array.Empty<NavRecallOption>();
            public Func<NavPlayerSnapshot> Snapshot;
            public NavGateFacts Gates = NavGateFacts.None;
            public bool PlanRunning;
            public bool SendThrows;
            public readonly List<Action> Jobs = new();
            public readonly List<Action> Posted = new();
            public readonly List<byte[]> Sent = new();
            public readonly List<string> Said = new();
            public readonly NavEnvironment Env;

            public Rig()
            {
                Env = new NavEnvironment
                {
                    Enabled = () => Enabled,
                    Location = () => Here,
                    BuildSnapshot = () => Snapshot != null ? Snapshot() : Player(Here, realm: Here.RealmID, recalls: Recalls),
                    PassedGates = _ => Gates,
                    LookupTarget = _ => Lookup,
                    Graph = () => Graph,
                    GraphFailed = () => GraphFailed,
                    IsDungeon = NavPlannerTestKit.IsDungeon,
                    RunBackground = Jobs.Add,
                    PostToPlayer = Posted.Add,
                    PlanRunning = () => PlanRunning,
                    SetPlanRunning = v => PlanRunning = v,
                    Send = body => { if (SendThrows) throw new InvalidOperationException("session gone"); Sent.Add(body); },
                    Say = Said.Add,
                    NowUnix = () => Now,
                };
            }

            public void SetTarget(Position at, string label = "Pin 2", ushort realm = 0) => Lookup = NavTargetLookup.Found(new NavTarget(at, realm, label));

            public void RunJobs() { var jobs = Jobs.ToArray(); Jobs.Clear(); foreach (var j in jobs) j(); }

            public void Deliver() { var posted = Posted.ToArray(); Posted.Clear(); foreach (var p in posted) p(); }

            public void Settle() { RunJobs(); Deliver(); }

            /// <summary>The wire answers so far as "kind/indicator/count/current/reason/requestId".</summary>
            public string[] Wire() => Sent.Select(b => $"{b[4]}/{b[5]}/{BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(6))}/{b[12]}/{b[13]}/{BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(14))}").ToArray();
        }

        // ---- the realistic route: far from Holtburg, /tn, the hub's Holtburg portal, a short walk ---------------------------

        private static readonly Position HubDrop = new Position(0x00070145, 70f, -80f, 0.005f, 0, 0, 0, 1, 0);

        private static Rig HoltburgRig()
        {
            var rig = new Rig();
            var landing = Outdoor(19980, 20000);
            rig.Graph = PortalGraph.Build(new[] { Edge(Indoor(Hub, 60, -80, 0.005f), landing, "Portal to Holtburg") }, Array.Empty<UnplacedPortal>());
            rig.Recalls = new[]
            {
                Recall("/tn Town Network", HubDrop, 0, 14f),
                Recall("/ls Lifestone", Outdoor(30000, 30000), 0, 10f),
            };
            rig.SetTarget(Outdoor(20000, 20000));
            return rig;
        }

        [TestMethod]
        public void A_web_request_gets_one_snapshot_at_step_0_carrying_its_id_and_nothing_in_chat()
        {
            var rig = HoltburgRig();
            NavRequests.AskWeb(rig.Env, 2, Id);

            Assert.AreEqual(0, rig.Sent.Count, "no Pending: the one message is the answer");
            Assert.IsTrue(rig.PlanRunning, "a plan is running between the request and the answer");

            rig.Settle();

            CollectionAssert.AreEqual(new[] { "0/2/3/0/0/4660" }, rig.Wire());
            StringAssert.Contains(System.Text.Encoding.UTF8.GetString(rig.Sent[0]), "Recall: /tn Town Network", "the wire label is the chat label");
            Assert.AreEqual(0, rig.Said.Count);
            Assert.IsFalse(rig.PlanRunning);
            Assert.AreEqual(0, rig.Jobs.Count + rig.Posted.Count, "nothing is left behind");
        }

        [TestMethod]
        public void A_chat_request_prints_the_whole_route_once_then_the_ask_again_line()
        {
            var rig = HoltburgRig();
            NavRequests.AskChat(rig.Env, 2);
            rig.Settle();

            CollectionAssert.AreEqual(new[]
            {
                "1/3 Recall: /tn Town Network",
                "2/3 Take Portal to Holtburg (10 m)",
                "3/3 Walk to Pin 2 (20 m)",
                "Type /navto again for a new route from where you stand.",
            }, rig.Said);
            Assert.AreEqual(0, rig.Sent.Count, "/navto sends nothing on the wire");
            Assert.IsFalse(rig.PlanRunning);
        }

        [TestMethod]
        public void A_test_request_answers_only_its_observer_and_takes_no_plan_flag()
        {
            var rig = HoltburgRig();
            var heard = new List<NavSettled>();

            NavRequests.AskWeb(rig.Env, 2, Id);
            NavRequests.AskTest(rig.Env, 0, heard.Add);
            Assert.AreEqual(2, rig.Jobs.Count, "exempt from the one-plan limit");
            Assert.AreEqual(0, heard.Count, "no answer while the plan is being made");

            var testJob = rig.Jobs[1];
            rig.Jobs.RemoveAt(1);
            testJob();
            rig.Deliver();

            CollectionAssert.AreEqual(new[] { new NavSettled(NavClearReason.None, 3) }, heard);
            Assert.IsTrue(rig.PlanRunning, "the test plan did not free the web plan's flag");
            Assert.AreEqual(0, rig.Sent.Count + rig.Said.Count, "a test request reaches neither the page nor chat");

            rig.Settle();
            Assert.AreEqual(1, rig.Sent.Count);
            Assert.AreEqual(1, heard.Count);

            NavRequests.AskTest(rig.Env, 0, heard.Add);
            Assert.IsFalse(rig.PlanRunning, "and a test plan alone never sets it");
        }

        // ---- every refusal is one answer ---------------------------------------------------------------------------------------

        public enum Refusal
        {
            Off, TargetGone, QuestLocationLoading, GraphBuilding, GraphFailed, NoLocation, Ephemeral, OtherRealm, NoRoute, TooManySteps,
            PlannerThrows, PlayerThreadThrows,
        }

        /// <summary>A chain of <paramref name="portals"/> portals, each landing beside the next, ending 20 m short of the target: portals + 1 steps.</summary>
        private static Rig ChainRig(int portals)
        {
            var rig = new Rig { Here = Outdoor(1000, 1000) };
            rig.Graph = PortalGraph.Build(Enumerable.Range(0, portals)
                .Select(i => Edge(Outdoor(1010, 1000 + i * 2500), Outdoor(1000, 1000 + (i + 1) * 2500), "Hop " + i)).ToArray(), Array.Empty<UnplacedPortal>());
            rig.SetTarget(Outdoor(1020, 1000 + portals * 2500));
            return rig;
        }

        private static (Rig rig, NavClearReason reason, string line) Refused(Refusal refusal)
        {
            var rig = HoltburgRig();

            switch (refusal)
            {
                case Refusal.Off:
                    rig.Enabled = false;
                    return (rig, NavClearReason.Disabled, "Navigation is turned off.");
                case Refusal.TargetGone:
                    rig.Lookup = NavTargetLookup.Gone("Pin 2 is empty.");
                    return (rig, NavClearReason.TargetGone, "Pin 2 is empty.");
                case Refusal.QuestLocationLoading:
                    rig.Lookup = NavTargetLookup.Pending();
                    return (rig, NavClearReason.NotReady, "The route planner is still starting. Try again in a few seconds.");
                case Refusal.GraphBuilding:
                    rig.Graph = null;
                    return (rig, NavClearReason.NotReady, "The route planner is still starting. Try again in a few seconds.");
                case Refusal.GraphFailed:
                    rig.Graph = null;
                    rig.GraphFailed = true;
                    return (rig, NavClearReason.GraphFailed, "The route planner is unavailable right now.");
                case Refusal.NoLocation:
                    rig.Snapshot = () => Player(Outdoor(60000, 60000));
                    rig.Here = null;
                    return (rig, NavClearReason.NotReady, "The route planner is still starting. Try again in a few seconds.");
                case Refusal.Ephemeral:
                    rig.Here = Outdoor(60000, 60000, Position.InstanceIDFromVars(1, 5, true));
                    return (rig, NavClearReason.NotHere, "Navigation does not work from here.");
                case Refusal.OtherRealm:
                    rig.SetTarget(Outdoor(20000, 20000, InstanceOf(1)), realm: 1);
                    return (rig, NavClearReason.OtherRealm, "That target is in another realm.");
                case Refusal.NoRoute:
                    rig.Graph = PortalGraph.Build(Array.Empty<PortalEdge>(), Array.Empty<UnplacedPortal>());
                    rig.Recalls = Array.Empty<NavRecallOption>();
                    rig.SetTarget(Indoor(0xF030, 12, 12));
                    return (rig, NavClearReason.NoRoute, "No route found.");
                case Refusal.TooManySteps:
                    return (ChainRig(NavRouteWire.MaxSteps), NavClearReason.NoRoute, "No route found.");
                case Refusal.PlannerThrows:
                    rig.SetTarget(null);
                    return (rig, NavClearReason.GraphFailed, "The route planner is unavailable right now.");
                default:
                    rig.Snapshot = () => throw new InvalidOperationException("pack");
                    return (rig, NavClearReason.GraphFailed, "The route planner is unavailable right now.");
            }
        }

        [TestMethod]
        [DataRow(Refusal.Off)]
        [DataRow(Refusal.TargetGone)]
        [DataRow(Refusal.QuestLocationLoading)]
        [DataRow(Refusal.GraphBuilding)]
        [DataRow(Refusal.GraphFailed)]
        [DataRow(Refusal.NoLocation)]
        [DataRow(Refusal.Ephemeral)]
        [DataRow(Refusal.OtherRealm)]
        [DataRow(Refusal.NoRoute)]
        [DataRow(Refusal.TooManySteps)]
        [DataRow(Refusal.PlannerThrows)]
        [DataRow(Refusal.PlayerThreadThrows)]
        public void A_refused_request_gets_exactly_one_answer_on_each_channel_and_frees_the_flag(Refusal refusal)
        {
            var (web, reason, line) = Refused(refusal);
            NavRequests.AskWeb(web.Env, 2, Id);
            web.Settle();

            var expected = reason == NavClearReason.Disabled ? "2/0/0/0/0/4660" : $"1/2/0/0/{(byte)reason}/4660";
            CollectionAssert.AreEqual(new[] { expected }, web.Wire());
            Assert.AreEqual(0, web.Said.Count);
            Assert.IsFalse(web.PlanRunning);
            Assert.AreEqual(0, web.Jobs.Count + web.Posted.Count);

            var (chat, _, _) = Refused(refusal);
            NavRequests.AskChat(chat.Env, 2);
            chat.Settle();
            CollectionAssert.AreEqual(new[] { line }, chat.Said, "one line, and no ask-again line without a route");
            Assert.AreEqual(0, chat.Sent.Count);
            Assert.IsFalse(chat.PlanRunning);

            var (test, _, _) = Refused(refusal);
            var heard = new List<NavSettled>();
            NavRequests.AskTest(test.Env, 0, heard.Add);
            test.Settle();
            CollectionAssert.AreEqual(new[] { new NavSettled(reason, 0) }, heard);
        }

        [TestMethod]
        public void A_route_of_exactly_the_wire_limit_is_sent()
        {
            var rig = ChainRig(NavRouteWire.MaxSteps - 1);
            NavRequests.AskWeb(rig.Env, 2, Id);
            rig.Settle();

            CollectionAssert.AreEqual(new[] { "0/2/16/0/0/4660" }, rig.Wire());
        }

        [TestMethod]
        public void After_the_planner_throws_the_next_request_is_planned()
        {
            var rig = HoltburgRig();
            rig.SetTarget(null);
            NavRequests.AskWeb(rig.Env, 2, 1);
            Assert.AreEqual(1, rig.Jobs.Count, "fixture: the throw is on the background job");
            rig.Settle();
            Assert.IsFalse(rig.PlanRunning, "a plan that threw does not leave the flag set");

            rig.SetTarget(Outdoor(20000, 20000));
            NavRequests.AskWeb(rig.Env, 2, 2);
            rig.Settle();

            CollectionAssert.AreEqual(new[] { "1/2/0/0/7/1", "0/2/3/0/0/2" }, rig.Wire());
        }

        [TestMethod]
        public void A_second_request_while_a_plan_runs_is_TooSoon_and_the_first_is_still_answered()
        {
            var rig = HoltburgRig();
            NavRequests.AskWeb(rig.Env, 2, 1);
            NavRequests.AskWeb(rig.Env, 3, 2);

            CollectionAssert.AreEqual(new[] { "1/3/0/0/10/2" }, rig.Wire(), "the second is answered at once");
            Assert.AreEqual(1, rig.Jobs.Count, "and nothing is queued for it");

            NavRequests.AskChat(rig.Env, 2);
            Assert.AreEqual("A route is already being planned. Try again in a few seconds.", rig.Said.Single());

            rig.Settle();
            CollectionAssert.AreEqual(new[] { "1/3/0/0/10/2", "0/2/3/0/0/1" }, rig.Wire());

            NavRequests.AskWeb(rig.Env, 2, 3);
            rig.Settle();
            Assert.AreEqual("0/2/3/0/0/3", rig.Wire().Last(), "the flag is free again");
        }

        [TestMethod]
        public void A_teleport_while_the_plan_runs_replans_nothing_and_frees_the_flag()
        {
            var rig = HoltburgRig();
            NavRequests.AskWeb(rig.Env, 2, Id);
            rig.RunJobs();

            rig.Here = Outdoor(30010, 30000);
            rig.Deliver();

            CollectionAssert.AreEqual(new[] { "0/2/3/0/0/4660" }, rig.Wire(), "the client drops an answer it no longer wants; the server does not watch");
            Assert.AreEqual(0, rig.Jobs.Count);
            Assert.IsFalse(rig.PlanRunning);
        }

        [TestMethod]
        public void An_answer_that_cannot_be_sent_does_not_leave_the_flag_set()
        {
            var rig = HoltburgRig();
            NavRequests.AskWeb(rig.Env, 2, Id);
            rig.RunJobs();

            rig.SendThrows = true;   // the player has logged out: there is nowhere to send to
            Assert.ThrowsExactly<InvalidOperationException>(rig.Deliver);

            Assert.IsFalse(rig.PlanRunning);
        }

        [TestMethod]
        public void Subscribe_is_answered_only_when_the_feature_is_off()
        {
            var rig = HoltburgRig();
            NavRequests.Subscribe(rig.Env, Id);
            Assert.AreEqual(0, rig.Sent.Count);

            rig.Enabled = false;
            NavRequests.Subscribe(rig.Env, Id);
            CollectionAssert.AreEqual(NavRouteWire.EncodeDisabled(Now, Id), rig.Sent.Single());
        }

        [TestMethod]
        public void A_stop_is_answered_with_an_empty_snapshot_an_older_client_applies_to_any_route()
        {
            var rig = HoltburgRig();
            NavRequests.Stop(rig.Env, 0, Id);   // an older client always sends indicator 0, whatever route it has drawn

            // Kind Snapshot with count 0: that client clears its route on it for any indicator, and drops a Cleared for another one.
            CollectionAssert.AreEqual(new[] { "0/0/0/0/0/4660" }, rig.Wire());
            Assert.AreEqual(NavRouteWire.HeaderLength, rig.Sent[0].Length, "no entries");
            Assert.AreEqual(0, rig.Jobs.Count + rig.Posted.Count);
            Assert.IsFalse(rig.PlanRunning);
        }

        [TestMethod]
        public void The_rate_limit_answer_is_one_Cleared_TooSoon_with_the_id()
        {
            var rig = HoltburgRig();
            NavRequests.TooSoon(rig.Env, 5, 7);

            CollectionAssert.AreEqual(new[] { "1/5/0/0/10/7" }, rig.Wire());
            Assert.AreEqual(0, rig.Jobs.Count);
        }

        [TestMethod]
        public void The_live_setting_is_read_at_each_request()
        {
            // Seeded, never read first: with no cache entry a read falls through to the shard database, which a unit test has not got.
            // Restored to the shipped default, not to a read-back.
            PropertyManager.ModifyBool("nav_route_enabled", false);

            try
            {
                var rig = HoltburgRig();
                var env = NavWiring.Create(new WiringHost(rig), () => PropertyManager.GetBool("nav_route_enabled").Item, () => rig.Graph, () => false,
                    NavPlannerTestKit.IsDungeon, () => NavCostModel.Default, runBackground: rig.Jobs.Add, nowUnix: () => Now);

                NavRequests.AskWeb(env, 2, Id);

                CollectionAssert.AreEqual(NavRouteWire.EncodeDisabled(Now, Id), rig.Sent.Single());
                Assert.AreEqual(0, rig.Jobs.Count, "nothing was planned");
            }
            finally
            {
                PropertyManager.ModifyBool("nav_route_enabled", true);
            }
        }

        private sealed class WiringHost : INavHost
        {
            private readonly Rig rig;
            public WiringHost(Rig rig) => this.rig = rig;
            public Position NavLocation => rig.Here;
            public NavPlayerSnapshot BuildNavSnapshot() => Player(rig.Here, recalls: rig.Recalls);
            public NavTargetLookup LookupNavTarget(int indicator) => rig.Lookup;
            public NavTargetLookup LookupNavGuide(string guideId) => rig.Lookup;
            public void NavPost(Action work) => rig.Posted.Add(work);
            public void NavSend(byte[] body) => rig.Sent.Add(body);
            public void NavSay(string line) => rig.Said.Add(line);
            public bool NavPlanRunning { get => rig.PlanRunning; set => rig.PlanRunning = value; }
        }

        [TestMethod]
        public void A_target_in_another_realm_with_a_portal_into_it_is_a_route()
        {
            var rig = new Rig { Here = Outdoor(10000, 10000) };
            rig.Graph = PortalGraph.Build(new[] { Edge(Outdoor(10050, 10000), Outdoor(30010, 30000, InstanceOf(1)), "Drift Marae Lassel", destRealm: 1) }, Array.Empty<UnplacedPortal>());
            rig.SetTarget(Outdoor(30050, 30000, InstanceOf(1)), "Greeter", realm: 1);

            NavRequests.AskChat(rig.Env, 0);
            rig.Settle();

            Assert.AreEqual(3, rig.Said.Count, string.Join(" | ", rig.Said));
            StringAssert.Contains(rig.Said[0], "Drift Marae Lassel");
            StringAssert.StartsWith(rig.Said[1], "2/2 Walk to Greeter");
        }

        [TestMethod]
        public void Quest_indicator_with_no_tracked_quest_says_to_track_one()
        {
            var rig = HoltburgRig();
            rig.Lookup = NavTargetLookup.Gone(NavTargets.NoQuestMessage);
            NavRequests.AskChat(rig.Env, 0);

            Assert.AreEqual("Track a quest first (/quest track <id or title>).", rig.Said.Single());
        }

        [TestMethod]
        public void The_route_is_planned_with_the_quest_gates_passed_at_the_time_of_asking()
        {
            var rig = new Rig { Here = Outdoor(10000, 10000) };
            rig.Graph = PortalGraph.Build(new[] { Edge(Outdoor(10010, 10000), Outdoor(13000, 10000), "Shortcut", questGated: true, questName: "gate") }, Array.Empty<UnplacedPortal>());
            rig.SetTarget(Outdoor(13000, 10000), "Target");

            NavRequests.AskChat(rig.Env, 2);
            rig.Settle();
            StringAssert.StartsWith(rig.Said[0], "1/1 Walk to Target", "unpassed: the penalty sends the player on the 3 km walk");

            rig.Said.Clear();
            rig.Gates = new NavGateFacts(new HashSet<string> { "gate" }, false);
            NavRequests.AskChat(rig.Env, 2);
            rig.Settle();
            StringAssert.StartsWith(rig.Said[0], "1/2 Take Shortcut");

            rig.Said.Clear();
            rig.Gates = new NavGateFacts(new HashSet<string>(), true);   // the character ignores portal restrictions
            NavRequests.AskChat(rig.Env, 2);
            rig.Settle();
            StringAssert.StartsWith(rig.Said[0], "1/2 Take Shortcut");
            Assert.IsFalse(rig.Said[0].Contains("quest-gated"), rig.Said[0]);
        }
    }
}
