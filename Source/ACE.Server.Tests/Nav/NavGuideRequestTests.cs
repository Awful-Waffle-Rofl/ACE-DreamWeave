using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Entity;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.Tests.QuestTracker;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.Nav.NavPlannerTestKit;
using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.Nav
{
    /// <summary>
    /// NavRequest op 3, StartGuide (Docs/WebClient/nav-route-v1.md): where the route to a kill task leads by the task's state, the answers
    /// of the request, and the real Player as the reader of the facts.
    /// </summary>
    [TestClass]
    public class NavGuideRequestTests
    {
        private const long Now = 2_000_000;
        private const uint WireNow = 0x65000000;
        private const ushort Id = 0x1234;
        private const int Cooldown = 72000;
        private const int ThreeDays = 3 * 86400;

        private const uint IntroCell = 0xA9B40001, TakeCell = 0xA9B40002, KillCell = 0xA9B40003, ReturnCell = 0xA9B40004;
        private const uint GiverCell = 0xA9B40005;
        private const int Giver = 500, TakeNpc = 501;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            DefaultPropertyManager.LoadDefaultProperties();
            TestGameTables.EnsureInitialized();
        }

        // ---- kit -----------------------------------------------------------------------------------------------------------

        /// <summary>The middle of an outdoor cell: a Position derives an outdoor cell id from x and y, so a point must stand in its own cell.</summary>
        private static (float X, float Y) In(uint cell)
        {
            var index = (int)(cell & 0xFFFF) - 1;
            return ((index / 8) * 24 + 12, (index % 8) * 24 + 12);
        }

        private static AbsoluteLocation At(uint cell) => new(cell, In(cell).X, In(cell).Y, 5, null);

        private static WcidPlacement Placed(uint cell) => new(cell, In(cell).X, In(cell).Y, 5);

        /// <summary>An optional intro, then take (the first REQUIRED step, index 1), kill 50, return.</summary>
        private static QuestGuide Hunt(string id = "SampleHunt", bool takePin = true, int? takeNpc = null, bool killPin = true, bool returnPin = true,
            bool giver = true, string kind = null)
            => Guide(id, new[]
            {
                Step("intro", Stamp(id + "Intro"), optional: true, pin: At(IntroCell)),
                Step("start", Stamp(id + "Start"), npc: takeNpc, pin: takePin ? At(TakeCell) : null),
                Step("kill", Count(id + "Count", 50), pin: killPin ? At(KillCell) : null),
                Step("return", Stamp(id + "Wait"), pin: returnPin ? At(ReturnCell) : null),
            }, Stamp(id + "Wait"), giver: giver ? new QuestGuideGiver(Giver, "Hunter Sample") : null, kind: kind);

        /// <summary>A guide with places on every step that is not a kill task: nothing counts.</summary>
        private static QuestGuide Errand()
            => Guide("Errand", new[] { Step("go", Stamp("ErrandStart"), pin: At(TakeCell)), Step("back", Stamp("ErrandDone"), pin: At(ReturnCell)) },
                Stamp("ErrandDone"), giver: new QuestGuideGiver(Giver, "Hunter Sample"));

        private static FakePlacements GiverPlaced()
        {
            var p = new FakePlacements();
            p.Map[Giver] = new List<WcidPlacement> { Placed(GiverCell) };
            return p;
        }

        private static QuestPinPlanner Planner(IWcidPlacements placements)
            => new(new QuestPinResolver(() => null, new RouteCache(), () => false), NavPlannerTestKit.IsDungeon, placements);

        private static FakeTrackerFacts Facts() => new() { NowUnix = Now };

        /// <summary>A stamp on a quest with a timer: solved at <paramref name="at"/>, solvable again <see cref="Cooldown"/> later.</summary>
        private static FakeTrackerFacts Timed(FakeTrackerFacts f, string name, long at, int max = -1)
            => f.Stamp(name, 1, at).WorldRow(name, max, Cooldown).WorldQuest(name, at + Cooldown);

        private static FakeTrackerFacts Counter(FakeTrackerFacts f, int solves)
            => f.Stamp("SampleHuntCount", solves, Now - 60).WorldRow("SampleHuntCount", 50, 0).WorldQuest("SampleHuntCount", Now - 60);

        private static readonly Position Here = Outdoor(10000, 10000);

        private static NavTargetLookup Look(QuestGuide guide, FakeTrackerFacts facts, FakePlacements placements = null, string id = null)
            => NavTargets.ForGuide(id ?? guide.Id, Catalog(guide), _ => true, facts, Here, Planner(placements ?? GiverPlaced()));

        private static void AssertAt(NavTargetLookup lookup, uint cell, string label)
        {
            Assert.AreEqual(NavLookupState.Found, lookup.State, lookup.Message);
            Assert.AreEqual(cell, lookup.Target.Position.Cell, "cell");
            Assert.AreEqual(label, lookup.Target.Label);
            Assert.AreEqual(lookup.Target.Position.RealmID, lookup.Target.Realm);
        }

        private static FakeTrackerFacts TurnedIn() => Timed(Facts(), "SampleHuntWait", Now - 10);
        private static FakeTrackerFacts OnCooldown() => Timed(Facts(), "SampleHuntWait", Now - 600);
        private static FakeTrackerFacts ReadyAgain() => Timed(Facts(), "SampleHuntWait", Now - Cooldown - 10);

        private static FakeTrackerFacts StateFacts(KillTaskState state) => state switch
        {
            KillTaskState.NotTaken => Facts(),
            KillTaskState.InProgress => Counter(Facts(), 12),
            KillTaskState.Ready => Counter(Facts(), 50),
            KillTaskState.TurnedIn => TurnedIn(),
            KillTaskState.OnCooldown => OnCooldown(),
            KillTaskState.ReadyAgain => ReadyAgain(),
            _ => throw new ArgumentOutOfRangeException(nameof(state)),
        };

        // ---- where it leads ------------------------------------------------------------------------------------------------

        [TestMethod]
        [DataRow(KillTaskState.NotTaken, TakeCell, "Step start")]
        [DataRow(KillTaskState.InProgress, KillCell, "Step kill")]
        [DataRow(KillTaskState.Ready, ReturnCell, "Step return")]
        [DataRow(KillTaskState.TurnedIn, TakeCell, "Step start")]
        [DataRow(KillTaskState.OnCooldown, TakeCell, "Step start")]
        [DataRow(KillTaskState.ReadyAgain, TakeCell, "Step start")]
        public void The_target_follows_the_state_of_the_task(KillTaskState state, uint cell, string label)
        {
            var guide = Hunt();
            var facts = StateFacts(state);

            Assert.AreEqual(state, KillTaskEvaluator.Evaluate(KillTaskCatalog.Of(Catalog(guide)).Get(guide.Id), facts).State, "the fixture is in the state");
            AssertAt(Look(guide, facts), cell, label);
        }

        [TestMethod]
        [DataRow(KillTaskState.NotTaken)]
        [DataRow(KillTaskState.TurnedIn)]
        [DataRow(KillTaskState.OnCooldown)]
        [DataRow(KillTaskState.ReadyAgain)]
        public void A_take_step_with_no_place_is_stood_in_for_by_the_giver(KillTaskState state)
        {
            AssertAt(Look(Hunt(takePin: false), StateFacts(state)), GiverCell, "Hunter Sample");
            // a step that names an npc nobody has placed has no place either
            AssertAt(Look(Hunt(takePin: false, takeNpc: TakeNpc), StateFacts(state)), GiverCell, "Hunter Sample");
        }

        [TestMethod]
        public void The_take_steps_own_npc_wins_over_the_giver()
        {
            var placements = GiverPlaced();
            placements.Map[TakeNpc] = new List<WcidPlacement> { Placed(TakeCell) };

            AssertAt(Look(Hunt(takePin: false, takeNpc: TakeNpc), Facts(), placements), TakeCell, "Step start");
        }

        [TestMethod]
        public void The_giver_does_not_stand_in_for_a_turn_in_or_a_current_step_with_no_place()
        {
            var ready = Look(Hunt(returnPin: false), StateFacts(KillTaskState.Ready));
            var inProgress = Look(Hunt(killPin: false), StateFacts(KillTaskState.InProgress));

            Assert.AreEqual(NavLookupState.Gone, ready.State);
            Assert.AreEqual(NavLookupState.Gone, inProgress.State);
        }

        [TestMethod]
        public void No_place_anywhere_is_gone_and_so_is_a_task_that_is_over()
        {
            Assert.AreEqual(NavLookupState.Gone, Look(Hunt(takePin: false, giver: false), Facts()).State, "no giver");
            Assert.AreEqual(NavLookupState.Gone, Look(Hunt(takePin: false), Facts(), new FakePlacements()).State, "giver not placed");

            var once = Hunt(kind: QuestGuideRepeat.Once);
            var over = Timed(Facts(), "SampleHuntWait", Now - 600);
            Assert.AreEqual(KillTaskState.Gone, KillTaskEvaluator.Evaluate(KillTaskCatalog.Of(Catalog(once)).Get(once.Id), over).State);
            Assert.AreEqual(NavLookupState.Gone, Look(once, over).State, "a once-only task turned in");
        }

        [TestMethod]
        public void A_task_done_long_ago_that_can_be_done_again_leads_to_its_take_step()
        {
            var long_ago = Timed(Facts(), "SampleHuntWait", Now - Cooldown - ThreeDays - 10);

            Assert.AreEqual(KillTaskState.Gone, KillTaskEvaluator.Evaluate(KillTaskCatalog.Of(Catalog(Hunt())).Get("SampleHunt"), long_ago).State, "the fixture");
            AssertAt(Look(Hunt(), long_ago), TakeCell, "Step start");
            AssertAt(Look(Hunt(takePin: false), long_ago), GiverCell, "Hunter Sample");
            Assert.AreEqual(NavLookupState.Gone, Look(Hunt(kind: QuestGuideRepeat.Once), long_ago).State, "once-only stays gone");
        }

        [TestMethod]
        public void A_place_still_loading_is_pending_and_never_skips_to_the_giver()
        {
            var placements = GiverPlaced();
            placements.Loading.Add(TakeNpc);
            Assert.AreEqual(NavLookupState.Pending, Look(Hunt(takePin: false, takeNpc: TakeNpc), Facts(), placements).State, "the step's npc");

            var giverLoading = new FakePlacements();
            giverLoading.Loading.Add(Giver);
            Assert.AreEqual(NavLookupState.Pending, Look(Hunt(takePin: false), Facts(), giverLoading).State, "the giver");
        }

        [TestMethod]
        public void A_counter_cleared_task_leads_to_its_last_step_when_ready()
        {
            var golem = Guide("Golem", new[]
            {
                Step("start", Stamp("OnGolem"), pin: At(TakeCell)),
                Step("kill", Count("GolemDead", 10), pin: At(KillCell)),
                Step("return", Item(27271), pin: At(ReturnCell)),
            }, AllSteps(), killTask: true);

            AssertAt(Look(golem, Facts().Stamp("GolemDead", 10, Now - 5).Items(27271, 1).Stamp("OnGolem", 1, Now - 90)), ReturnCell, "Step return");
            AssertAt(Look(golem, Facts()), TakeCell, "Step start");
        }

        [TestMethod]
        public void Only_a_kill_task_is_routed_to()
        {
            var errand = Errand();

            Assert.IsNull(KillTaskCatalog.Of(Catalog(errand)).Get(errand.Id), "the fixture is a guide and not a kill task");
            Assert.AreEqual(NavLookupState.Gone, Look(errand, Facts()).State, "a guide that is not a kill task");
            Assert.AreEqual(NavLookupState.Gone, Look(Hunt(), Facts(), id: "NoSuchGuide").State, "an unknown id");
            AssertAt(Look(Hunt(), Facts(), id: "samplehunt"), TakeCell, "Step start");
        }

        [TestMethod]
        public void Nothing_is_read_until_the_world_quest_rows_of_the_guide_are_loaded()
        {
            var guide = Hunt();
            var facts = Facts();
            var asked = new List<string>();

            var cold = NavTargets.ForGuide(guide.Id, Catalog(guide), names => { asked.AddRange(names); return false; }, facts, Here, Planner(GiverPlaced()));

            Assert.AreEqual(NavLookupState.Pending, cold.State);
            CollectionAssert.IsSubsetOf(guide.ReferencedStamps.ToList(), asked, "every stamp of the guide is warmed");
            Assert.AreEqual(0, facts.HasQuestCalls.Count, "no state is judged from a cold row");

            Assert.AreEqual(NavLookupState.Pending, NavTargets.ForGuide(guide.Id, Catalog(guide), _ => true, facts, null, Planner(GiverPlaced())).State, "no location");
        }

        // ---- the request ---------------------------------------------------------------------------------------------------

        /// <summary>A host over the real <see cref="NavWiring"/>, answering guide lookups with the real <see cref="NavTargets.ForGuide"/>.</summary>
        private sealed class Host : INavHost
        {
            public bool Enabled = true;
            public bool Warm = true;
            public QuestGuide[] Guides = { Hunt(), Errand() };
            public readonly FakeTrackerFacts Facts = NavGuideRequestTests.Facts();
            public readonly List<Action> Jobs = new();
            public readonly List<Action> Posted = new();
            public readonly List<byte[]> Sent = new();
            public readonly List<string> Lookups = new();

            public NavEnvironment Env() => NavWiring.Create(this, () => Enabled,
                () => PortalGraph.Build(Array.Empty<PortalEdge>(), Array.Empty<UnplacedPortal>()), () => false, NavPlannerTestKit.IsDungeon,
                () => NavCostModel.Default, runBackground: Jobs.Add, nowUnix: () => WireNow);

            public Position NavLocation => Here;
            public bool NavPlanRunning { get; set; }
            public NavPlayerSnapshot BuildNavSnapshot() => Player(Here);
            public NavTargetLookup LookupNavTarget(int indicator) => throw new InvalidOperationException("a StartGuide asks no indicator");

            public NavTargetLookup LookupNavGuide(string guideId)
            {
                Lookups.Add(guideId);
                return NavTargets.ForGuide(guideId, Catalog(Guides), _ => Warm, Facts, Here, Planner(GiverPlaced()));
            }

            public void NavPost(Action work) => Posted.Add(work);
            public void NavSend(byte[] body) => Sent.Add(body);
            public void NavSay(string line) => throw new InvalidOperationException("nothing is said for a web request");

            public void Settle()
            {
                var jobs = Jobs.ToArray(); Jobs.Clear(); foreach (var j in jobs) j();
                var posted = Posted.ToArray(); Posted.Clear(); foreach (var p in posted) p();
            }

            /// <summary>"kind/indicator/count/current/reason/requestId" of each answer.</summary>
            public string[] Wire() => Sent.Select(b => $"{b[4]}/{b[5]}/{BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(6))}/{b[12]}/{b[13]}/{BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(14))}").ToArray();
        }

        [TestMethod]
        public void A_guide_request_gets_one_snapshot_on_indicator_6_with_its_request_id()
        {
            var host = new Host();
            host.Facts.Stamp("SampleHuntCount", 50, Now - 60).WorldRow("SampleHuntCount", 50, 0);

            NavRequests.AskGuide(host.Env(), "SampleHunt", Id);
            Assert.IsTrue(host.NavPlanRunning);
            Assert.AreEqual(0, host.Sent.Count, "the plan runs in the background job");
            host.Settle();

            CollectionAssert.AreEqual(new[] { "0/6/1/0/0/4660" }, host.Wire());
            StringAssert.Contains(Encoding.UTF8.GetString(host.Sent[0]), "Walk to Step return", "the label is the step's direct label");
            Assert.IsFalse(host.NavPlanRunning);
        }

        [TestMethod]
        [DataRow("NoSuchGuide")]
        [DataRow("Errand")]
        public void An_id_that_is_not_a_kill_task_is_answered_TargetGone(string guideId)
        {
            var host = new Host();

            NavRequests.AskGuide(host.Env(), guideId, Id);

            Assert.AreEqual(0, host.Jobs.Count, "nothing is planned");
            Assert.AreEqual(NavRouteWireTests.GoldenClearedGuideGoneHex, Convert.ToHexString(host.Sent.Single()).ToLowerInvariant());
        }

        [TestMethod]
        public void Rows_still_loading_are_answered_NotReady()
        {
            var host = new Host { Warm = false };

            NavRequests.AskGuide(host.Env(), "SampleHunt", Id);

            CollectionAssert.AreEqual(new[] { "1/6/0/0/9/4660" }, host.Wire());
            Assert.IsFalse(host.NavPlanRunning);
        }

        [TestMethod]
        public void A_second_guide_request_during_a_plan_is_TooSoon_and_reads_nothing()
        {
            var host = new Host();

            NavRequests.AskGuide(host.Env(), "SampleHunt", 1);
            NavRequests.AskGuide(host.Env(), "SampleHunt", 2);

            Assert.AreEqual(1, host.Jobs.Count, "no second plan");
            Assert.AreEqual(1, host.Lookups.Count);
            CollectionAssert.AreEqual(new[] { "1/6/0/0/10/2" }, host.Wire());

            host.Settle();
            Assert.IsFalse(host.NavPlanRunning);
        }

        [TestMethod]
        public void With_navigation_off_a_guide_request_is_answered_Disabled_and_reads_nothing()
        {
            var host = new Host { Enabled = false };

            NavRequests.AskGuide(host.Env(), "SampleHunt", Id);

            CollectionAssert.AreEqual(new[] { "2/0/0/0/0/4660" }, host.Wire());
            Assert.AreEqual(0, host.Lookups.Count);
        }

        // ---- the real Player -----------------------------------------------------------------------------------------------

        private static void WithRealPlayer(Action<Player> body)
        {
            var stamps = new[] { "K2RealIntro", "K2RealStart", "K2RealCount", "K2RealWait", "ErrandStart", "ErrandDone" };
            var prior = QuestGuideCatalog.Current;
            var trackerWas = PropertyManager.GetBool("quest_tracker_enabled").Item;

            foreach (var name in stamps)
                ACE.Database.DatabaseManager.World.AddCachedQuest(new ACE.Database.Models.World.Quest { Name = name, MaxSolves = -1, MinDelta = 0 });

            try
            {
                Assert.IsTrue(PropertyManager.ModifyBool("quest_tracker_enabled", true));
                QuestGuideCatalog.SetCurrent(Catalog(Hunt("K2Real"), Errand()));

                var player = QuestStatusPlayerKit.BarePlayer();
                player.Location = new Position(Here);
                body(player);
            }
            finally
            {
                PropertyManager.ModifyBool("quest_tracker_enabled", trackerWas);
                QuestGuideCatalog.SetCurrent(prior);

                foreach (var name in stamps)
                    ACE.Database.DatabaseManager.World.ClearCachedQuest(name);
            }
        }

        [TestMethod]
        public void The_real_player_answers_from_its_own_quest_registry() => WithRealPlayer(player =>
        {
            INavHost host = player;

            AssertAt(host.LookupNavGuide("K2Real"), TakeCell, "Step start");

            QuestStatusPlayerKit.AddRow(player, "K2RealCount", 12, 100);
            AssertAt(host.LookupNavGuide("K2Real"), KillCell, "Step kill");

            Assert.AreEqual(NavLookupState.Gone, host.LookupNavGuide("Errand").State, "not a kill task");

            PropertyManager.ModifyBool("quest_tracker_enabled", false);
            Assert.AreEqual(NavLookupState.Gone, host.LookupNavGuide("K2Real").State, "the tracker is off");
        });

        [TestMethod]
        public void The_players_entry_point_and_its_lookup_are_wired()
        {
            const string file = "Source/ACE.Server/WorldObjects/Player_Nav.cs";
            var entry = PooledLootSourceText.Read(file);

            StringAssert.Matches(entry, new System.Text.RegularExpressions.Regex(
                @"public void NavAskGuide\(string guideId, ushort requestId\) => NavRequests\.AskGuide\(NewNavEnvironment\(\), guideId, requestId\);"));
            StringAssert.Matches(entry, new System.Text.RegularExpressions.Regex(
                @"NavTargets\.ForGuide\(guideId, QuestGuideCatalog\.Current, cache\.EnsureCached, new PlayerQuestStatusFacts\(this, cache\), Location, QuestPinPlanner\.Shared\)"),
                "the player warms the rows through the cache its facts read");
        }
    }
}
