using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using ACE.Entity;
using ACE.Entity.Enum.Properties;
using ACE.Server.Managers;
using ACE.Server.QuestStatus;
using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.Tests.QuestTracker.Portals;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Wrapped guide steps at runtime: the Player's cheap filters, the planner calls and the stamp hooks, and the tracker feed's hooks, all
    /// looking through the bound guide of a wrapped step (the wrapper W tracks, the sub-steps' rows are QuestTracker:W/item:*). The wrapper
    /// used for the filter tests holds only manual steps, so it has no kill, enter, talk, latch or stamp of its own: every positive answer
    /// here can come only from the bound guide. The kill switch and the catalog are process statics: each test restores them.
    /// </summary>
    [TestClass]
    public class QuestTrackerWrapPlayerTests
    {
        private const ushort Room = 0x1234;
        private const ushort Elsewhere = 0xA9B4;
        private const string BoundOgre = "QuestTracker:W/item:ogre";
        private const string BoundTalk = "QuestTracker:W/item:talk";
        private const string BoundHand = "QuestTracker:W/item:hand";

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        // The inner guide: a stamp, a kill, a place, a talk, a hand-in, then an item (the cut-off). "warden" lies past the cut-off.
        private static QuestGuide Inner() => Guide("Inner", new[]
        {
            Step("leaf", Stamp("InnerLeaf")),
            Step("ogre", KillDet(1, 100)),
            Step("room", EnterDet("room")),
            Step("talk", TalkDet(200)),
            Step("hand", HandInDet(new[] { 400 }, new[] { 200 })),
            Step("pack", Item(300)),
            Step("warden", Stamp("PastCut")),
        }, sets: new Dictionary<string, IReadOnlyList<ushort>> { ["room"] = new[] { Room } });

        private static QuestGuideStep WrapStep() => new("item", "Step item", Manual(), null, null, Array.Empty<QuestLocation>(), false, Guide: new QuestGuideInnerRef("Inner", "pack"));

        // Manual steps only: no detector, latch or mark row, and no stamp read, of the wrapper's own except its completion stamp.
        private static QuestGuide Wrapper() => Guide("W", new[] { Step("first", Manual()), WrapStep(), Step("last", Manual()) }, complete: Stamp("WDone"));

        private static QuestGuideCatalog Cat(out QuestGuide w)
        {
            w = Wrapper();
            return QuestGuideCatalog.FromGuides(new[] { w, Inner() });
        }

        // QuestManager.Update on an existing row reads the world quest row, a database query on a miss; a test has no database, so it seeds
        // a no-limit row for every derived name of the fixtures.
        private readonly List<string> seeded = new();

        private void Seed(QuestGuideCatalog cat)
        {
            foreach (var g in cat.Guides)
            {
                var names = g.DetectorStamps.Concat(g.LatchStamps).Concat(g.MarkStamps);

                foreach (var wrap in cat.WrapsOf(g))
                    names = names.Concat(wrap.Bound.DetectorStamps).Concat(wrap.Bound.LatchStamps).Concat(wrap.Bound.MarkStamps);

                foreach (var name in names.Distinct())
                {
                    ACE.Database.DatabaseManager.World.AddCachedQuest(new ACE.Database.Models.World.Quest { Name = name, MaxSolves = -1, MinDelta = 0 });
                    seeded.Add(name);
                }
            }
        }

        [TestCleanup]
        public void ClearWorldQuests()
        {
            foreach (var name in seeded)
                ACE.Database.DatabaseManager.World.ClearCachedQuest(name);

            seeded.Clear();
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ephemeralPositions")]
        private static extern ref Dictionary<PositionType, ACE.Entity.Position> EphemeralPositions(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "positionCache")]
        private static extern ref Dictionary<PositionType, ACE.Entity.Position> PositionCache(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "questObservePending")]
        private static extern ref int ObservePending(Player player);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "questLatchPending")]
        private static extern ref int LatchPending(Player player);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "WriteQuestTrackerPrimary")]
        private static extern void WritePrimary(Player player, string value);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OnQuestTrackerHandIn")]
        private static extern void HandIn(Player player, int itemWcid, int npcWcid);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OnQuestTrackerTalk")]
        private static extern void Talk(Player player, int npcWcid, int realm);

        private static Player Bare()
        {
            var p = QuestStatusPlayerKit.BarePlayer();
            EphemeralPositions(p) = new Dictionary<PositionType, ACE.Entity.Position>();
            PositionCache(p) = new Dictionary<PositionType, ACE.Entity.Position>();
            return p;
        }

        private static ACE.Entity.Position At(ushort landblock) => Fx.Pos((uint)landblock << 16 | 0x0021);

        private static bool Has(Player p, string quest) => p.QuestManager.GetQuest(quest) != null;

        private static int Solves(Player p, string quest) => p.QuestManager.GetQuest(quest)?.NumTimesCompleted ?? 0;

        private static void Row(Player p, string quest) => QuestStatusPlayerKit.AddRow(p, quest, 1, 1_000_000);

        /// <summary>Runs the body with the fixture catalog current and the kill switch on, restoring both.</summary>
        private void With(Action<Player, QuestGuide, QuestGuideCatalog> body)
        {
            var prior = QuestGuideCatalog.Current;
            var cat = Cat(out var w);
            Seed(cat);

            try
            {
                PropertyManager.ModifyBool("quest_tracker_enabled", true);
                QuestGuideCatalog.SetCurrent(cat);

                var p = Bare();
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|W");
                body(p, w, cat);
            }
            finally
            {
                QuestGuideCatalog.SetCurrent(prior);
                PropertyManager.ModifyBool("quest_tracker_enabled", true);
            }
        }

        // ------------------------------------------------------------------ the cheap filters

        [TestMethod]
        public void QuestTrackerWatchesKill_IsTrueForAnInnerKillWcid()
        {
            With((p, w, _) =>
            {
                Assert.AreEqual(0, w.KillSteps.Count, "control: the wrapper has no kill step of its own");
                Assert.IsTrue(p.QuestTrackerWatchesKill(100), "an inner kill wcid");
                Assert.IsFalse(p.QuestTrackerWatchesKill(101), "not a wcid of the bound guide");

                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|W|done");
                Assert.IsFalse(p.QuestTrackerWatchesKill(100), "latched");

                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|Inner");
                Assert.IsTrue(p.QuestTrackerWatchesKill(100), "control: the inner guide tracked alone has the kill step itself");
            });
        }

        [TestMethod]
        public void KillOfTheInnerCreature_WhileTrackingTheWrapper_WritesTheBoundRow_OnThePlayer()
        {
            With((p, _, _) =>
            {
                p.OnQuestTrackerKill(100);
                Assert.IsFalse(Has(p, BoundOgre), "control: the leaf step before the kill is not done, so the kill is not reachable");

                Row(p, "InnerLeaf");
                p.OnQuestTrackerKill(999);
                Assert.IsFalse(Has(p, BoundOgre), "control: only the listed wcid counts");

                p.OnQuestTrackerKill(100);
                Assert.AreEqual(1, Solves(p, BoundOgre), "the row belongs to the wrapper's bound guide");
                Assert.IsFalse(Has(p, "QuestTracker:Inner:ogre"), "never the inner guide's own row");
                Assert.IsFalse(Has(p, "QuestTracker:W:ogre"));
            });
        }

        [TestMethod]
        public void QueueTalk_ForAnInnerTalkNpc_Queues()
        {
            With((p, w, _) =>
            {
                Assert.AreEqual(0, w.TalkSteps.Count, "control: the wrapper has no talk step of its own");
                Assert.IsFalse(ReachedTheQueue(p, 55555), "no guide names this npc");
                Assert.IsTrue(ReachedTheQueue(p, 200), "an inner talk npc reaches the queue");

                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|W|done");
                Assert.IsFalse(ReachedTheQueue(p, 200), "latched");

                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|Inner");
                Assert.IsTrue(ReachedTheQueue(p, 200), "control: the inner guide tracked alone has the talk step itself");
            });
        }

        /// <summary>True when the call got past the filters and reached the action queue, which a bare Player does not have.</summary>
        private static bool ReachedTheQueue(Player p, uint npc)
        {
            try
            {
                p.QueueQuestTrackerTalk(npc);
                return false;
            }
            catch
            {
                return true;
            }
        }

        // ------------------------------------------------------------------ the planner calls

        [TestMethod]
        public void Talk_WritesTheBoundRow_WhenTheSubStepIsReachable()
        {
            With((p, _, _) =>
            {
                Talk(p, 200, 0);
                Assert.IsFalse(Has(p, BoundTalk), "control: the earlier sub-steps are not done");

                Row(p, "InnerLeaf");
                Row(p, BoundOgre);
                Row(p, "QuestTracker:W/item:room");

                Talk(p, 200, 0);
                Assert.AreEqual(1, Solves(p, BoundTalk));
                Assert.IsFalse(Has(p, "QuestTracker:Inner:talk"));
            });
        }

        [TestMethod]
        public void HandIn_WritesTheBoundRow_WhenTheSubStepIsReachable()
        {
            With((p, _, _) =>
            {
                Row(p, "InnerLeaf");
                Row(p, BoundOgre);
                Row(p, "QuestTracker:W/item:room");

                HandIn(p, 400, 200);
                Assert.IsFalse(Has(p, BoundHand), "control: the talk sub-step before it is not done");

                Row(p, BoundTalk);
                HandIn(p, 400, 200);
                Assert.AreEqual(1, Solves(p, BoundHand));
                Assert.IsFalse(Has(p, "QuestTracker:Inner:hand"));
            });
        }

        [TestMethod]
        public void Place_InTheInnerSet_WritesTheBoundEnterRow_OnThePlayersTick()
        {
            With((p, w, _) =>
            {
                Assert.AreEqual(0, w.EnterSteps.Count, "control: the wrapper has no enter step of its own");

                Row(p, "InnerLeaf");
                Row(p, BoundOgre);

                p.Location = At(Elsewhere);
                p.CheckQuestTrackerLeave();
                Assert.IsFalse(Has(p, "QuestTracker:W/item:room"), "control: outside the set");

                p.Location = At(Room);
                p.CheckQuestTrackerLeave();
                Assert.AreEqual(1, Solves(p, "QuestTracker:W/item:room"));
                Assert.IsFalse(Has(p, "QuestTracker:Inner:room"));
            });
        }

        [TestMethod]
        public void Observe_AnInnerStampLeaf_IsLatchedIntoTheBoundRow_ForARealPlayer()
        {
            With((p, w, cat) =>
            {
                Assert.AreEqual(0, w.LatchStamps.Count, "control: the wrapper has no latch row of its own");
                var latchRow = cat.WrapAt(w, 1).Bound.DetectorStamp(0);
                StringAssert.StartsWith(latchRow, "QuestTracker:W/item:");

                Row(p, "InnerLeaf");
                p.OnQuestTrackerStamp("InnerLeaf");   // the desktop hook asks for one observe pass
                Assert.AreEqual(1, ObservePending(p));

                p.CheckQuestTrackerLeave();
                Assert.IsTrue(Has(p, latchRow), "the observe pass latched the leaf under the bound guide");
                Assert.IsFalse(Has(p, "QuestTracker:Inner:leaf"));
            });
        }

        // ------------------------------------------------------------------ the desktop stamp hook

        [TestMethod]
        public void DesktopStampHook_ForAnInnerStamp_AsksForAnObservePass()
        {
            With((p, w, _) =>
            {
                Assert.IsFalse(w.WatchesStamp("InnerLeaf"), "control: the wrapper does not read the inner stamp itself");

                p.OnQuestTrackerStamp("Unrelated");
                Assert.AreEqual(0, ObservePending(p), "a stamp nobody reads");

                p.OnQuestTrackerStamp("PastCut");
                Assert.AreEqual(0, ObservePending(p), "a stamp past the cut-off is not watched");

                p.OnQuestTrackerStamp("InnerLeaf");
                Assert.AreEqual(1, ObservePending(p), "an inner stamp");
                Assert.AreEqual(1, LatchPending(p), "and a latch pass for the desktop completion");

                ObservePending(p) = 0;
                p.OnQuestTrackerStamp(BoundOgre);
                Assert.AreEqual(1, ObservePending(p), "a bound row");

                ObservePending(p) = 0;
                p.OnQuestTrackerStamp("WDone");
                Assert.AreEqual(1, ObservePending(p), "control: the wrapper's own stamp still counts");
            });
        }

        // ------------------------------------------------------------------ the feed hooks

        private static FeedRig Rig(out QuestGuide w)
        {
            var cat = Cat(out w);
            var rig = new FeedRig { Catalog = cat, Primary = "v1|W" };
            rig.Tick();
            return rig;
        }

        [TestMethod]
        public void Feed_InnerStampOrItemChange_MarksTheFeedDirty()
        {
            var rig = Rig(out var w);
            rig.Tick(QuestTrackerFeed.CoalesceMs);
            Assert.IsFalse(rig.Feed.IsDirty, "control: settled");
            Assert.AreEqual("W", rig.Feed.HookGuide.Id);
            Assert.IsFalse(w.WatchesStamp("InnerLeaf"));
            Assert.IsFalse(w.ReferencedItemWcids.Contains(300), "control: the wrapper does not read the inner item itself");

            void Settle()
            {
                rig.Tick(QuestTrackerFeed.CoalesceMs);
                Assert.IsFalse(rig.Feed.IsDirty);
            }

            // controls: nothing the guide reads
            Assert.IsFalse(rig.Feed.OnQuestChanged("Unrelated"));
            Assert.IsFalse(rig.Feed.OnQuestChanged("PastCut"), "past the cut-off");
            rig.Feed.OnItemChanged(9999u);
            rig.Feed.OnQuestsChanged(new[] { "Unrelated", "PastCut" });
            Assert.IsFalse(rig.Feed.IsDirty, "nothing the bound guide reads");

            Assert.IsTrue(rig.Feed.OnQuestChanged("InnerLeaf"), "an inner stamp");
            Assert.IsTrue(rig.Feed.IsDirty);
            Settle();

            Assert.IsTrue(rig.Feed.OnQuestChanged(BoundOgre), "a bound row");
            Assert.IsTrue(rig.Feed.IsDirty);
            Settle();

            rig.Feed.OnQuestsChanged(new[] { "Unrelated", BoundOgre });
            Assert.IsTrue(rig.Feed.IsDirty, "EraseAll reaches the bound rows");
            Settle();

            rig.Feed.OnItemChanged(300u);
            Assert.IsTrue(rig.Feed.IsDirty, "an inner item");
            Settle();

            rig.Feed.OnItemChanged(FakeQuestFacts.MakePack(102, 7));
            Assert.IsTrue(rig.Feed.IsDirty, "a container moving while a bound guide reads an item");
        }

        [TestMethod]
        public void Feed_HooksFollowTheCatalogTheGuideCameFrom()
        {
            var rig = Rig(out _);
            rig.Tick(QuestTrackerFeed.CoalesceMs);

            // A reload swaps in a catalog where W no longer wraps anything: after the next evaluation the inner stamp is no longer watched.
            var plain = Guide("W", new[] { Step("first", Manual()), Step("item", Manual()), Step("last", Manual()) }, complete: Stamp("WDone"));
            rig.Catalog = QuestGuideCatalog.FromGuides(new[] { plain, Inner() });
            rig.Feed.Resync();
            rig.Tick(QuestTrackerFeed.CoalesceMs);
            rig.Tick(QuestTrackerFeed.CoalesceMs);
            Assert.IsFalse(rig.Feed.IsDirty);

            Assert.IsFalse(rig.Feed.OnQuestChanged("InnerLeaf"));
            Assert.IsFalse(rig.Feed.IsDirty);
        }

        [TestMethod]
        public void RealBoundRowWrite_OnAPlayerWithAFeed_MarksTheFeedDirty_ThroughTheRealQuestManager()
        {
            With((p, _, cat) =>
            {
                var rig = new FeedRig { Catalog = cat, Primary = "v1|W" };
                rig.Tick();
                p.QuestTracker = rig.Feed;
                rig.Tick(QuestTrackerFeed.CoalesceMs);
                Assert.IsFalse(rig.Feed.IsDirty, "control: settled");

                Row(p, "InnerLeaf");   // AddRow bypasses the hook
                Assert.IsFalse(rig.Feed.IsDirty);

                p.OnQuestTrackerKill(100);   // the real detector writes the bound row through QuestManager.Update, which fires the real stamp hook

                Assert.AreEqual(1, Solves(p, BoundOgre));
                Assert.IsTrue(rig.Feed.IsDirty, "the bound row write reached the feed");
                Assert.AreEqual(1, ObservePending(p), "and asked for an observe pass");
            });
        }

        // ------------------------------------------------------------------ re-track

        [TestMethod]
        public void Retrack_OfAFinishedWrapper_ErasesItsBoundRows_OnThePlayer()
        {
            With((p, _, cat) =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|W|done");
                Row(p, "WDone");
                Row(p, "InnerLeaf");
                Row(p, BoundOgre);
                Row(p, BoundTalk);

                WritePrimary(p, "v1|W");

                Assert.IsFalse(Has(p, BoundOgre), "the bound rows go");
                Assert.IsFalse(Has(p, BoundTalk));
                Assert.IsTrue(Has(p, "InnerLeaf"), "authored stamps belong to the quest, not the tracker");
                Assert.IsTrue(Has(p, "WDone"));
            });
        }

        [TestMethod]
        public void Retrack_OfAnUnfinishedWrapper_KeepsItsBoundRows()
        {
            With((p, _, _) =>
            {
                Row(p, BoundOgre);

                WritePrimary(p, "v1|W");

                Assert.IsTrue(Has(p, BoundOgre));
            });
        }

        // ------------------------------------------------------------------ Nav, through the real writer

        private static QuestGuideStep NavWrapStep() => new("item", "Step item", Manual(), null, new AbsoluteLocation(Fx.OutCell(Fx.Shoushi), 7, 8, 0, null), Array.Empty<QuestLocation>(), false, Guide: new QuestGuideInnerRef("NavInner", "b"));

        private static QuestGuide NavInner() => Guide("NavInner", new[]
        {
            Step("a", KillDet(1, 100), pin: new AbsoluteLocation(Fx.OutCell(Fx.Shoushi), 11, 12, 0, null)),
            Step("b", TalkDet(200), pin: new AbsoluteLocation(Fx.OutCell(Fx.Holtburg), 21, 22, 0, null)),
            Step("c", Stamp("PastCut")),
        });

        [TestMethod]
        public void Nav_FollowsTheSubStep_WhenARealKillWritesTheBoundRow()
        {
            var prior = QuestGuideCatalog.Current;
            var w = Guide("NavW", new[] { Step("first", Stamp("WStamp")), NavWrapStep(), Step("last", Stamp("WLast")) });
            var cat = QuestGuideCatalog.FromGuides(new[] { w, NavInner() });
            Seed(cat);

            try
            {
                PropertyManager.ModifyBool("quest_tracker_enabled", true);
                QuestGuideCatalog.SetCurrent(cat);

                var p = Bare();
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|NavW");
                Row(p, "WStamp");

                var facts = new PlayerQuestStatusFacts(p, WorldQuestStatusQuestCache.Instance);
                var planner = new QuestPinPlanner(new QuestPinResolver(() => null), Fx.IsDungeon);
                var here = Fx.Pos(Fx.OutCell(Fx.Holtburg));

                var first = NavTargets.ForQuest(w, false, facts, here, planner, cat);
                Assert.AreEqual(NavLookupState.Found, first.State);
                var firstX = first.Target.Position.PositionX;
                Assert.AreNotEqual(21f, firstX, "control: the first sub-step's pin is elsewhere");

                p.OnQuestTrackerKill(100);
                Assert.AreEqual(1, Solves(p, "QuestTracker:NavW/item:a"), "control: the real writer wrote the sub-step's row");

                var second = NavTargets.ForQuest(w, false, facts, here, planner, cat);
                Assert.AreEqual(21f, second.Target.Position.PositionX, "now the second sub-step's pin");
            }
            finally
            {
                QuestGuideCatalog.SetCurrent(prior);
                PropertyManager.ModifyBool("quest_tracker_enabled", true);
            }
        }
    }
}
