using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Common;
using ACE.Server.Managers;
using ACE.Server.QuestStatus;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The Beacon can be run again after 20 hours: the shipped guide against the shipped BeaconComplete quest row, read through a
    /// real Player. Without the row Elena Du Furza's InqQuest of BeaconComplete never expires, so a character could run it once.
    /// </summary>
    [TestClass]
    public class BeaconRepeatGuideTests
    {
        private const string Finish = "BeaconComplete";
        private const string Start = "beacongemobtained";
        private const uint Cooldown = 72_000;

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        // A test has no world database: the finish row is what the shipped SQL unit inserts, the start row is the retail one.
        [TestInitialize]
        public void SeedWorldQuests()
        {
            var sql = File.ReadAllText(Path.Combine(ShippedGuides.RepoRoot(), "Content", "sql", "quests", Finish + ".sql"));
            var row = Regex.Match(sql, @"VALUES\s*\(\s*'" + Finish + @"'\s*,\s*(\d+)\s*,\s*(-?\d+)\s*,");
            Assert.IsTrue(row.Success, "the unit inserts no BeaconComplete row");

            Seed(Finish, uint.Parse(row.Groups[1].Value), int.Parse(row.Groups[2].Value));
            Seed(Start, Cooldown, -1);
        }

        [TestCleanup]
        public void ClearWorldQuests()
        {
            ACE.Database.DatabaseManager.World.ClearCachedQuest(Finish);
            ACE.Database.DatabaseManager.World.ClearCachedQuest(Start);
        }

        private static void Seed(string name, uint minDelta, int maxSolves)
            => ACE.Database.DatabaseManager.World.AddCachedQuest(new ACE.Database.Models.World.Quest { Name = name, MinDelta = minDelta, MaxSolves = maxSolves });

        private static QuestGuide Beacon()
            => QuestGuideCatalog.Load(ShippedGuides.Folder()).Guides.Single(g => g.Id == "TheBeacon");

        private static PlayerQuestStatusFacts Facts(Player p) => new PlayerQuestStatusFacts(p, WorldQuestStatusQuestCache.Instance);

        private static uint Ago(uint seconds) => (uint)(Time.GetUnixTime() - seconds);

        [TestMethod]
        public void TheShippedGuide_IsRepeatable()
        {
            var guide = Beacon();

            Assert.AreEqual(Finish, guide.RepeatFinishStamp);
            CollectionAssert.Contains(guide.RepeatSignStamps.ToArray(), Start);
            Assert.AreEqual(QuestKind.Daily, QuestKindResolver.Resolve(guide, Facts(QuestStatusPlayerKit.BarePlayer())));
        }

        [TestMethod]
        public void RightAfterTheFinishStamp_ItIsComplete_AndOnCooldownFor20Hours()
        {
            var player = QuestStatusPlayerKit.BarePlayer();
            var finished = Ago(0);
            QuestStatusPlayerKit.AddRow(player, Finish, 1, finished);

            var now = QuestTrackerEvaluator.Evaluate(Beacon(), Facts(player));

            Assert.IsTrue(now.Complete);
            Assert.IsTrue(now.Cooldown);
            Assert.AreEqual(finished + Cooldown, now.AvailableAtUnix);
        }

        [TestMethod]
        public void AfterTheCooldown_AFreshBeaconGemStamp_StartsANewRun()
        {
            var guide = Beacon();
            var player = QuestStatusPlayerKit.BarePlayer();
            QuestStatusPlayerKit.AddRow(player, Finish, 1, Ago(Cooldown + 60));

            var over = QuestTrackerEvaluator.Evaluate(guide, Facts(player));
            Assert.IsTrue(over.Complete, "no new run yet");
            Assert.IsFalse(over.Cooldown);

            QuestStatusPlayerKit.AddRow(player, Start, 1, Ago(0));

            var again = QuestTrackerEvaluator.Evaluate(guide, Facts(player));
            Assert.IsFalse(again.Complete);
            Assert.IsTrue(again.Started);
            Assert.AreEqual("beacon", again.CurrentStep?.Id);
        }
    }
}
