using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using ACE.Entity.Enum.Properties;
using ACE.Server.Managers;
using ACE.Server.QuestStatus;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The Player half of the step marks, on a bare Player with the real QuestManager: the shared mark rule, wired the way RunQuestCommand
    /// and the feed wire it (Player facts, Player.ApplyQuestTrackerDetectorWrites), writes the real registry row (Erase then Update, never
    /// SetQuestCompletions), and a re-track of a finished guide drops it. A bare Player has no session to chat to, so the two environments'
    /// wiring is pinned by a source scan. The catalog and the kill switch are process statics: each test restores them.
    /// </summary>
    [TestClass]
    public class QuestTrackerMarkPlayerTests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private static readonly string[] DerivedRows = { "QuestTracker:G:keys:mark", "QuestTracker:G:bonus:mark" };

        // QuestManager.Update on an existing row reads the world quest row (IsMaxSolves), a database query on a miss. A test has no database,
        // so it seeds a no-limit row for the derived names, as the detector player tests do.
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

        private static QuestGuide Aviator()
            => Guide("G", new[]
            {
                Bypass("keys", Item(500, 4)),
                Step("gate", Stamp("GateOpened")),
                Step("bonus", Stamp("BonusDone"), optional: true),
                Step("boss", Stamp("BossDead")),
            }, complete: Stamp("BossDead"), title: "Drudge Aviator");

        private static string Mark(Player p, int step, bool unmark = false)
        {
            var facts = new PlayerQuestStatusFacts(p, WorldQuestStatusQuestCache.Instance);
            string reply;

            if (unmark)
                QuestTrackerCommandService.TryUnmarkStep(facts, QuestGuideCatalog.Current, () => p.GetProperty(PropertyString.QuestTrackerPrimary), p.ApplyQuestTrackerDetectorWrites, step, null, out reply);
            else
                QuestTrackerCommandService.TryMarkStep(facts, QuestGuideCatalog.Current, () => p.GetProperty(PropertyString.QuestTrackerPrimary), p.ApplyQuestTrackerDetectorWrites, step, null, out reply);

            return reply;
        }

        private static bool Has(Player p, string quest) => p.QuestManager.GetQuest(quest) != null;

        private static int Solves(Player p, string quest) => p.QuestManager.GetQuest(quest)?.NumTimesCompleted ?? 0;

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

        [TestMethod]
        public void Mark_WritesTheRealRow_AndUnmarkErasesIt()
        {
            var p = Bare();

            With(Aviator(), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");

                Mark(p, 0);
                Assert.AreEqual(1, Solves(p, "QuestTracker:G:keys:mark"), "one Update, no quest stamp ledger");

                Mark(p, 0);
                Assert.AreEqual(1, Solves(p, "QuestTracker:G:keys:mark"), "a marked step is done: the second mark is refused, not counted");

                Mark(p, 0, unmark: true);
                Assert.IsFalse(Has(p, "QuestTracker:G:keys:mark"));
            });
        }

        [TestMethod]
        public void BothEnvironments_WireTheOneWriter()
        {
            var dir = AppContext.BaseDirectory;
            const string rel = "Source/ACE.Server/WorldObjects/Player_QuestTracker.cs";

            while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir, rel)))
                dir = System.IO.Path.GetDirectoryName(dir);

            Assert.IsNotNull(dir, rel + " not found walking up from the test directory");
            var src = System.IO.File.ReadAllText(System.IO.Path.Combine(dir, rel));

            // the web feed environment (OnQuestTrackerSubscribe) and the chat command environment (RunQuestCommand): a missing one refuses every mark
            Assert.AreEqual(2, System.Text.RegularExpressions.Regex.Matches(src, @"ApplyWrites = ApplyQuestTrackerDetectorWrites,").Count);
        }

        [TestMethod]
        public void Mark_IsRefusedForAStepThatIsNotMarkable_AndWritesNoRow()
        {
            var p = Bare();

            With(Aviator(), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");

                Mark(p, 1);
                Mark(p, 2);

                Assert.IsFalse(Has(p, "QuestTracker:G:gate:mark"));
                Assert.IsFalse(Has(p, "QuestTracker:G:bonus:mark"), "behind an undone required step");
            });
        }

        [TestMethod]
        public void Mark_IsGatedOnTheKillSwitch()
        {
            var p = Bare();

            With(Aviator(), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");
                PropertyManager.ModifyBool("quest_tracker_enabled", false);

                Mark(p, 0);

                Assert.IsFalse(Has(p, "QuestTracker:G:keys:mark"));
            });
        }

        [TestMethod]
        public void TrackingAFinishedGuideAgain_DropsItsMarkRows()
        {
            var p = Bare();

            With(Aviator(), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");
                Mark(p, 0);
                QuestStatusPlayerKit.AddRow(p, "BossDead", 1, (uint)ACE.Common.Time.GetUnixTime());
                Assert.IsTrue(Has(p, "QuestTracker:G:keys:mark"));

                WritePrimary(p, "v1|G");

                Assert.IsFalse(Has(p, "QuestTracker:G:keys:mark"), "a clean run");
            });
        }
    }
}
