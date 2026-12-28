using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using ACE.Entity.Enum.Properties;
using ACE.Server.Managers;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestTracker.Portals;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The Player half of the detectors, on a bare Player with the real QuestManager: the writer, the kill and place hooks, the re-arm and
    /// the re-track erase. The catalog and the kill switch are process statics: each test restores them.
    /// </summary>
    [TestClass]
    public class QuestTrackerDetectorPlayerTests
    {
        private const ushort Dungeon = 0x1234;
        private const ushort Elsewhere = 0xA9B4;

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private static readonly string[] DerivedRows = { "QuestTracker:G:enter", "QuestTracker:G:kill", "QuestTracker:G:turnin" };

        // QuestManager.Update on an existing row reads the world quest row (IsMaxSolves), which is a database query on a miss. Production
        // caches a miss as null after one query; a test has no database, so it seeds a no-limit row for the derived names instead.
        [TestInitialize]
        public void SeedWorldQuests()
        {
            foreach (var name in DerivedRows)
                ACE.Database.DatabaseManager.World.AddCachedQuest(new ACE.Database.Models.World.Quest { Name = name, MaxSolves = -1, MinDelta = 0 });
        }

        [TestCleanup]
        public void ClearWorldQuests()
        {
            foreach (var name in DerivedRows)
                ACE.Database.DatabaseManager.World.ClearCachedQuest(name);
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ephemeralPositions")]
        private static extern ref Dictionary<PositionType, ACE.Entity.Position> EphemeralPositions(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "positionCache")]
        private static extern ref Dictionary<PositionType, ACE.Entity.Position> PositionCache(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "WriteQuestTrackerPrimary")]
        private static extern void WritePrimary(Player player, string value);

        private static Player Bare()
        {
            var p = QuestStatusPlayerKit.BarePlayer();
            EphemeralPositions(p) = new Dictionary<PositionType, ACE.Entity.Position>();
            PositionCache(p) = new Dictionary<PositionType, ACE.Entity.Position>();
            return p;
        }

        private static ACE.Entity.Position At(ushort landblock, ushort realm = 0)
            => Fx.Pos((uint)landblock << 16 | 0x0021, realm: realm);

        private static string Primary(Player p) => p.GetProperty(PropertyString.QuestTrackerPrimary);

        private static bool Has(Player p, string quest) => p.QuestManager.GetQuest(quest) != null;

        private static int Solves(Player p, string quest) => p.QuestManager.GetQuest(quest)?.NumTimesCompleted ?? 0;

        /// <summary>greet (stamp) -> enter -> kill 2 of wcid 100 -> hand in 200 to 300; finishes through allSteps.</summary>
        private static QuestGuide Chain(int realm = 0, QuestCondition complete = null)
            => Guide("G", new[]
            {
                Step("greet", Stamp("Greeted")),
                Step("enter", EnterDet("dungeon")),
                Step("kill", KillDet(2, 100)),
                Step("turnin", HandInDet(new[] { 200 }, new[] { 300 })),
            }, complete: complete ?? AllSteps(), sets: new() { ["dungeon"] = new ushort[] { Dungeon } }, realm: realm);

        private static void With(QuestGuide guide, Action body)
        {
            var prior = QuestGuideCatalog.Current;

            try
            {
                QuestGuideCatalog.SetCurrent(Catalog(guide));
                body();
            }
            finally
            {
                QuestGuideCatalog.SetCurrent(prior);
                PropertyManager.ModifyBool("quest_tracker_enabled", true);
            }
        }

        // ------------------------------------------------------------------ the writer

        [TestMethod]
        public void Writer_CreatesThenIncrementsThenEraseFirstRestarts_ThroughTheRealQuestManager()
        {
            var p = Bare();
            var stamp = "QuestTracker:G:kill";

            p.ApplyQuestTrackerDetectorWrites(new[] { new DetectorWrite(stamp, false) });
            Assert.AreEqual(1, Solves(p, stamp));

            p.ApplyQuestTrackerDetectorWrites(new[] { new DetectorWrite(stamp, false) });
            Assert.AreEqual(2, Solves(p, stamp), "an existing row is incremented");

            p.ApplyQuestTrackerDetectorWrites(new[] { new DetectorWrite(stamp, true) });
            Assert.AreEqual(1, Solves(p, stamp), "EraseFirst starts the counter again");

            p.ApplyQuestTrackerDetectorWrites(new[] { new DetectorWrite(stamp, true, Update: false) });
            Assert.IsFalse(Has(p, stamp), "erase only");
        }

        [TestMethod]
        public void Writer_IsGatedOnTheKillSwitch()
        {
            var p = Bare();

            With(Chain(), () =>
            {
                PropertyManager.ModifyBool("quest_tracker_enabled", false);
                p.ApplyQuestTrackerDetectorWrites(new[] { new DetectorWrite("QuestTracker:G:enter", false) });

                Assert.IsFalse(Has(p, "QuestTracker:G:enter"));
            });
        }

        [TestMethod]
        public void ADetectorRow_IsNotWorthAQuestStamp()
        {
            Assert.IsFalse(ACE.Server.Entity.QuestStamps.IsEligible("QuestTracker:G:enter"));
        }

        // ------------------------------------------------------------------ kill

        [TestMethod]
        public void Kill_CountsForThePrimaryGuide_OnceTheStepIsReachable()
        {
            var p = Bare();

            With(Chain(), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");

                p.OnQuestTrackerKill(100);
                Assert.IsFalse(Has(p, "QuestTracker:G:kill"), "the greeting and the enter step are not done");

                QuestStatusPlayerKit.AddRow(p, "Greeted", 1, 1_000_000);
                QuestStatusPlayerKit.AddRow(p, "QuestTracker:G:enter", 1, 1_000_000);

                p.OnQuestTrackerKill(100);
                p.OnQuestTrackerKill(999);
                Assert.AreEqual(1, Solves(p, "QuestTracker:G:kill"), "only the listed wcid counts");

                p.OnQuestTrackerKill(100);
                Assert.AreEqual(2, Solves(p, "QuestTracker:G:kill"));

                p.OnQuestTrackerKill(100);
                Assert.AreEqual(2, Solves(p, "QuestTracker:G:kill"), "a full counter stops counting");
            });
        }

        [TestMethod]
        public void Kill_IgnoresAGuideThatIsNotThePrimary_AndALatchedOne()
        {
            var p = Bare();

            With(Chain(), () =>
            {
                QuestStatusPlayerKit.AddRow(p, "Greeted", 1, 1_000_000);
                QuestStatusPlayerKit.AddRow(p, "QuestTracker:G:enter", 1, 1_000_000);

                p.OnQuestTrackerKill(100);
                Assert.IsFalse(Has(p, "QuestTracker:G:kill"), "no primary");

                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|Other");
                p.OnQuestTrackerKill(100);
                Assert.IsFalse(Has(p, "QuestTracker:G:kill"), "another primary");

                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G|done");
                p.OnQuestTrackerKill(100);
                Assert.IsFalse(Has(p, "QuestTracker:G:kill"), "latched");
            });
        }

        [TestMethod]
        public void WatchesKill_IsTheDeathHooksCheapFilter()
        {
            var p = Bare();

            With(Chain(), () =>
            {
                Assert.IsFalse(p.QuestTrackerWatchesKill(100), "no primary");
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");
                Assert.IsTrue(p.QuestTrackerWatchesKill(100));
                Assert.IsFalse(p.QuestTrackerWatchesKill(101), "not a wcid of this guide");
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G|done");
                Assert.IsFalse(p.QuestTrackerWatchesKill(100), "latched");
            });
        }

        // ------------------------------------------------------------------ place

        [TestMethod]
        public void Place_WritesTheEnterRow_WhenReachable_AndRearmsOnAStampChange()
        {
            var p = Bare();

            With(Chain(), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");
                p.Location = At(Dungeon);

                p.CheckQuestTrackerLeave();
                Assert.IsFalse(Has(p, "QuestTracker:G:enter"), "the greeting is still the current step");

                // the greeting is stamped while the player stands in the dungeon: the stamp hook re-arms the place check
                QuestStatusPlayerKit.AddRow(p, "Greeted", 1, 1_000_000);
                p.OnQuestTrackerStamp("Greeted");
                p.CheckQuestTrackerLeave();

                Assert.IsTrue(Has(p, "QuestTracker:G:enter"));
                Assert.AreEqual(1, Solves(p, "QuestTracker:G:enter"));

                p.OnQuestTrackerStamp("Greeted");
                p.CheckQuestTrackerLeave();
                Assert.AreEqual(1, Solves(p, "QuestTracker:G:enter"), "entering is written once");
            });
        }

        [TestMethod]
        public void Place_OutsideTheSet_WritesNothing_AndEnteringWritesIt()
        {
            var p = Bare();

            With(Chain(), () =>
            {
                QuestStatusPlayerKit.AddRow(p, "Greeted", 1, 1_000_000);
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");

                p.Location = At(Elsewhere);
                p.CheckQuestTrackerLeave();
                Assert.IsFalse(Has(p, "QuestTracker:G:enter"));

                p.Location = At(Dungeon);
                p.CheckQuestTrackerLeave();
                Assert.IsTrue(Has(p, "QuestTracker:G:enter"));
            });
        }

        [TestMethod]
        public void Place_InAnotherRealm_IsIgnored_AndAnInstanceOfTheGuidesRealmCounts()
        {
            var p = Bare();

            With(Chain(realm: 1), () =>
            {
                QuestStatusPlayerKit.AddRow(p, "Greeted", 1, 1_000_000);
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");

                p.Location = At(Dungeon, realm: 0);
                p.CheckQuestTrackerLeave();
                Assert.IsFalse(Has(p, "QuestTracker:G:enter"), "a realm-1 guide does not count retail");

                // the same landblock in another realm is no landblock change: the 5 s backstop is what notices it
                p.Location = At(Dungeon, realm: 1);
                BackstopAt(p) = 1;
                p.CheckQuestTrackerLeave();
                Assert.IsTrue(Has(p, "QuestTracker:G:enter"));
            });
        }

        [TestMethod]
        public void Place_TheBackstopRechecksWithoutALandblockChange_OnlyWhileTheGuideHasAnEnterStep()
        {
            var p = Bare();

            With(Chain(), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");
                p.Location = At(Dungeon);
                p.CheckQuestTrackerLeave();
                p.CheckQuestTrackerLeave(); // the landblock change asked for a latch pass: let it run before the greeting exists

                // the greeting lands with no stamp hook (a plain registry add): only the 5 s backstop can notice
                QuestStatusPlayerKit.AddRow(p, "Greeted", 1, 1_000_000);
                p.CheckQuestTrackerLeave();
                Assert.IsFalse(Has(p, "QuestTracker:G:enter"), "inside the backstop window nothing runs");

                BackstopAt(p) = 1;   // the window has passed
                p.CheckQuestTrackerLeave();
                Assert.IsTrue(Has(p, "QuestTracker:G:enter"));
            });
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "questEnterBackstopAtMs")]
        private static extern ref long BackstopAt(Player player);

        [TestMethod]
        public void Place_AGuideWithNoEnterStep_NeverArmsTheBackstop()
        {
            var p = Bare();
            var guide = Guide("K", new[] { Step("a", KillDet(2, 100)) });

            With(guide, () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|K");
                p.Location = At(Dungeon);
                p.CheckQuestTrackerLeave();

                Assert.AreEqual(0L, BackstopAt(p));
            });
        }

        [TestMethod]
        public void Place_PerTickCheck_AllocatesNothing_WhileTheGuideHasAnEnterStep()
        {
            var p = Bare();

            With(Chain(), () =>
            {
                QuestStatusPlayerKit.AddRow(p, "Greeted", 1, 1_000_000);
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");
                p.Location = At(Dungeon);

                // settle: the landblock change, the latch pass it asks for, and the re-check the latch row's stamp hook arms
                for (var i = 0; i < 6; i++)
                    p.CheckQuestTrackerLeave();

                var before = GC.GetAllocatedBytesForCurrentThread();

                for (var i = 0; i < 10_000; i++)
                    p.CheckQuestTrackerLeave();

                Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - before);
            });
        }

        // ------------------------------------------------------------------ re-track

        [TestMethod]
        public void RewritingThePrimary_OfAFinishedGuide_ErasesItsDetectorRows()
        {
            var p = Bare();

            // a stamp-complete guide: a retail hand-in erased the stamp, so only the latch says it was finished
            With(Chain(complete: Stamp("AllDone")), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G|done");
                QuestStatusPlayerKit.AddRow(p, "QuestTracker:G:enter", 1, 1_000_000);
                QuestStatusPlayerKit.AddRow(p, "QuestTracker:G:kill", 2, 1_000_000);
                QuestStatusPlayerKit.AddRow(p, "Greeted", 1, 1_000_000);

                WritePrimary(p, "v1|G");

                Assert.AreEqual("v1|G", Primary(p));
                Assert.IsFalse(Has(p, "QuestTracker:G:enter"));
                Assert.IsFalse(Has(p, "QuestTracker:G:kill"));
                Assert.IsTrue(Has(p, "Greeted"), "authored stamps belong to the quest, not the tracker");
            });
        }

        [TestMethod]
        public void RewritingThePrimary_OfAnUnfinishedGuide_KeepsItsRows()
        {
            var p = Bare();

            With(Chain(), () =>
            {
                QuestStatusPlayerKit.AddRow(p, "QuestTracker:G:enter", 1, 1_000_000);

                WritePrimary(p, "v1|G");

                Assert.IsTrue(Has(p, "QuestTracker:G:enter"));
            });
        }

        [TestMethod]
        public void RewritingThePrimary_WithTheKillSwitchOff_ErasesNothing()
        {
            var p = Bare();

            With(Chain(), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G|done");
                QuestStatusPlayerKit.AddRow(p, "QuestTracker:G:enter", 1, 1_000_000);
                PropertyManager.ModifyBool("quest_tracker_enabled", false);

                WritePrimary(p, null);

                Assert.IsTrue(Has(p, "QuestTracker:G:enter"));
            });
        }

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OnQuestTrackerHandIn")]
        private static extern void HandIn(Player player, int itemWcid, int npcWcid);

        [TestMethod]
        public void HandIn_WritesTheRow_OnlyForTheRightItemAndNpcInThatOrder_WhenReachable()
        {
            var p = Bare();

            With(Chain(), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");

                HandIn(p, 200, 300);
                Assert.IsFalse(Has(p, "QuestTracker:G:turnin"), "the earlier steps are not done: not reachable");

                QuestStatusPlayerKit.AddRow(p, "Greeted", 1, 1_000_000);
                QuestStatusPlayerKit.AddRow(p, "QuestTracker:G:enter", 1, 1_000_000);
                QuestStatusPlayerKit.AddRow(p, "QuestTracker:G:kill", 2, 1_000_000);

                HandIn(p, 300, 200);
                Assert.IsFalse(Has(p, "QuestTracker:G:turnin"), "item and npc swapped");

                HandIn(p, 200, 999);
                HandIn(p, 999, 300);
                Assert.IsFalse(Has(p, "QuestTracker:G:turnin"), "wrong npc, wrong item");

                HandIn(p, 200, 300);
                Assert.AreEqual(1, Solves(p, "QuestTracker:G:turnin"), "(item, npc) in the right order");
            });
        }

        [TestMethod]
        public void HandIn_IgnoresAGuideThatIsNotThePrimary_AndALatchedOne_AndTheKillSwitch()
        {
            var p = Bare();

            With(Chain(), () =>
            {
                QuestStatusPlayerKit.AddRow(p, "Greeted", 1, 1_000_000);
                QuestStatusPlayerKit.AddRow(p, "QuestTracker:G:enter", 1, 1_000_000);
                QuestStatusPlayerKit.AddRow(p, "QuestTracker:G:kill", 2, 1_000_000);

                HandIn(p, 200, 300);
                Assert.IsFalse(Has(p, "QuestTracker:G:turnin"), "no primary");

                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|Other");
                HandIn(p, 200, 300);
                Assert.IsFalse(Has(p, "QuestTracker:G:turnin"), "another primary");

                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G|done");
                HandIn(p, 200, 300);
                Assert.IsFalse(Has(p, "QuestTracker:G:turnin"), "latched");

                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");
                PropertyManager.ModifyBool("quest_tracker_enabled", false);
                HandIn(p, 200, 300);
                Assert.IsFalse(Has(p, "QuestTracker:G:turnin"), "kill switch off");
            });
        }

        [TestMethod]
        public void HandIn_QueueingAnItemNoGuideNames_IsANoOpOnAPlayerWithNoQueue()
        {
            var p = Bare();

            With(Chain(), () =>
            {
                p.QueueQuestTrackerHandIn(55555, 300);   // would throw on a bare player's missing action queue if it got past the filter
            });
        }
    }
}
