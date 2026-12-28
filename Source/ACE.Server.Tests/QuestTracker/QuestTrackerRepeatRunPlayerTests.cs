using System;
using System.Collections.Generic;

using ACE.Common;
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
    /// The repeat-run marker and latch test through a real Player with no web feed (a retail session): the QuestManager stamp hook, the
    /// player's tick and the one derived-row writer.
    /// </summary>
    [TestClass]
    public class QuestTrackerRepeatRunPlayerTests
    {
        private const string Finish = "RepeatRunDone";
        private const string Start = "RepeatRunStart";
        private const string Kills = "RepeatRunKills";
        private const string Marker = "QuestTracker:RepeatRun::again";

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        // A test has no world database, so every name the QuestManager or the facts read gets a cached row.
        [TestInitialize]
        public void SeedWorldQuests()
        {
            foreach (var (name, minDelta) in new[] { (Finish, 72_000u), (Start, 0u), (Kills, 0u), (Marker, 0u) })
                ACE.Database.DatabaseManager.World.AddCachedQuest(new ACE.Database.Models.World.Quest { Name = name, MaxSolves = -1, MinDelta = minDelta });
        }

        [TestCleanup]
        public void ClearWorldQuests()
        {
            foreach (var name in new[] { Finish, Start, Kills, Marker })
                ACE.Database.DatabaseManager.World.ClearCachedQuest(name);
        }

        private static QuestGuide Task()
            => Guide("RepeatRun", new[] { Step("a", Stamp(Start)), Step("k", Count(Kills, 5)), Step("w", KillDet(3, 7777)), Step("fin", Stamp(Finish)) }, complete: Stamp(Finish));

        private static void With(Action<QuestGuide, Player> body)
        {
            var prior = QuestGuideCatalog.Current;

            try
            {
                var guide = Task();
                QuestGuideCatalog.SetCurrent(Catalog(guide));
                body(guide, QuestStatusPlayerKit.BarePlayer());
            }
            finally
            {
                QuestGuideCatalog.SetCurrent(prior);
            }
        }

        private static uint Ago(int seconds) => (uint)(Time.GetUnixTime() - seconds);

        private static bool Complete(QuestGuide g, Player p)
            => QuestTrackerEvaluator.Evaluate(g, new PlayerQuestStatusFacts(p, WorldQuestStatusQuestCache.Instance)).Complete;

        [TestMethod]
        public void ARetailPlayersSignStamp_WritesTheMarkerOnTheTick_Once_AndTheRunSurvivesTheErase()
        {
            With((g, p) =>
            {
                QuestStatusPlayerKit.AddRow(p, Finish, 1, Ago(200_000));
                Assert.IsTrue(Complete(g, p), "control");

                p.QuestManager.Update(Kills);
                Assert.IsNull(p.QuestManager.GetQuest(Marker), "written on the tick, not inside the hook");
                p.CheckQuestTrackerLeave();
                Assert.AreEqual(1, p.QuestManager.GetQuest(Marker)?.NumTimesCompleted);

                p.QuestManager.Update(Kills);
                p.CheckQuestTrackerLeave();
                p.CheckQuestTrackerLeave();
                Assert.AreEqual(1, p.QuestManager.GetQuest(Marker).NumTimesCompleted, "one write per run, and its own write does not come back");

                p.QuestManager.Erase(Kills);
                p.CheckQuestTrackerLeave();
                Assert.IsFalse(Complete(g, p));
            });
        }

        [TestMethod]
        public void APlayerWhoNeverFinished_GetsNoMarker()
        {
            With((g, p) =>
            {
                p.QuestManager.Update(Kills);
                p.CheckQuestTrackerLeave();

                Assert.IsNull(p.QuestManager.GetQuest(Marker));
            });
        }

        [TestMethod]
        public void ALatchedPlayer_WatchesTheKillAgain_OnceANewRunHasBegun()
        {
            With((g, p) =>
            {
                QuestStatusPlayerKit.AddRow(p, Finish, 1, Ago(200_000));
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|RepeatRun|done");
                Assert.IsFalse(p.QuestTrackerWatchesKill(7777), "the latch stands");

                QuestStatusPlayerKit.AddRow(p, Start, 2, Ago(10));
                Assert.IsTrue(p.QuestTrackerWatchesKill(7777));
            });
        }
    }
}
