using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using ACE.Server.Entity.Actions;
using ACE.Server.Managers;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.Nav.NavPlannerTestKit;

namespace ACE.Server.Tests.Nav
{
    /// <summary>The real Player as <see cref="INavHost"/>: where an answer runs, and that the one-plan flag is its own.</summary>
    [TestClass]
    public class NavPlayerHostTests
    {
        [ClassInitialize]
        public static void Init(TestContext _)
        {
            DefaultPropertyManager.LoadDefaultProperties();
            TestGameTables.EnsureInitialized();
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "actionQueue")]
        private static extern ref ActionQueue QueueOf(Player player);

        private static (Player player, NavEnvironment wired) Real()
        {
            var player = QuestStatusPlayerKit.BarePlayer();
            QueueOf(player) = new ActionQueue();

            var wired = NavWiring.Create(player, () => true, () => null, () => false, NavPlannerTestKit.IsDungeon, () => NavCostModel.Default);
            return (player, wired);
        }

        [TestMethod]
        public void An_answer_is_posted_to_the_players_own_queue_and_not_run_where_the_plan_ran()
        {
            var (player, wired) = Real();
            var ran = false;

            wired.PostToPlayer(() => ran = true);    // what the background job does with its result
            Assert.IsFalse(ran, "nothing runs on the caller's thread");

            QueueOf(player).RunActions();            // the player's tick
            Assert.IsTrue(ran);
        }

        [TestMethod]
        public void The_players_plan_flag_is_set_so_a_second_request_during_a_plan_is_TooSoon()
        {
            var (player, wired) = Real();
            var jobs = new List<Action>();
            var sent = new List<byte[]>();
            var here = Outdoor(10000, 10000);
            var graph = PortalGraph.Build(Array.Empty<PortalEdge>(), Array.Empty<UnplacedPortal>());

            // the real flag and the real post, everything else faked
            var env = new NavEnvironment
            {
                Location = () => here,
                BuildSnapshot = () => Player(here),
                LookupTarget = _ => NavTargetLookup.Found(new NavTarget(Outdoor(10100, 10000), 0, "Target")),
                Graph = () => graph,
                IsDungeon = NavPlannerTestKit.IsDungeon,
                RunBackground = jobs.Add,
                PostToPlayer = wired.PostToPlayer,
                PlanRunning = wired.PlanRunning,
                SetPlanRunning = wired.SetPlanRunning,
                Send = sent.Add,
                NowUnix = () => 0x65000000,
            };

            NavRequests.AskWeb(env, 1, 1);
            NavRequests.AskWeb(env, 2, 2);

            Assert.AreEqual(1, jobs.Count, "no second plan");
            CollectionAssert.AreEqual(NavRouteWire.EncodeCleared(0x65000000, 2, NavClearReason.TooSoon, 2), sent[0]);

            jobs[0]();
            QueueOf(player).RunActions();
            Assert.AreEqual(2, sent.Count);
            Assert.IsFalse(wired.PlanRunning(), "and the answer freed it");
        }
    }
}
