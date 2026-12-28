using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Server.QuestTracker;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The random picker over the shipped guides, for a new character at every level: what the design promises
    /// (Docs/superpowers/specs/2026-12-26-quest-random-level-fit-design.md) holds on the real data, not only on hand-built guides.
    /// </summary>
    [TestClass]
    public class QuestRandomShippedGuidesTests
    {
        /// <summary>The level range the shipped content covers without the fallback.</summary>
        private const int CoveredLevel = 275;

        private static IReadOnlyList<QuestGuide> guides;

        [ClassInitialize]
        public static void Load(TestContext _) => guides = QuestGuideCatalog.Load(ShippedGuides.Folder()).Guides;

        /// <summary>No quest done and every cooldown free, so only the prerequisites and the level decide.</summary>
        private static FakeTrackerFacts NewCharacter(int level, bool fellowship = false)
        {
            var f = new FakeTrackerFacts { Level = level, InFellowship = fellowship };

            foreach (var stamp in guides.Select(QuestTrackerEvaluator.CooldownStamp).Where(s => s != null))
                f.WorldQuest(stamp);

            return f;
        }

        private static List<QuestGuide> Pool(int level, bool fellowship = false, IReadOnlyList<string> skip = null)
            => QuestRandomPicker.Candidates(guides, NewCharacter(level, fellowship), null, skip);

        [TestMethod]
        public void EveryLevelUpTo275_IsOfferedOnlyQuestsInItsRange()
        {
            for (var level = 1; level <= CoveredLevel; level++)
            {
                var pool = Pool(level);
                Assert.IsTrue(pool.Count > 0, $"level {level}: nothing to offer");

                foreach (var g in pool)
                    Assert.IsTrue(QuestRandomPicker.Fits(g, level), $"level {level}: {g.Id} (recommended {g.Level.Recommended}-{g.Level.RecommendedMax}) is out of range");
            }
        }

        [TestMethod]
        public void EveryLevelUpTo275_HasTwentyQuestsInRange_BeforeTheExclusiveFirstRule()
        {
            for (var level = 1; level <= CoveredLevel; level++)
            {
                var facts = NewCharacter(level);
                var inRange = guides.Count(g => g.OfferedByRandom && !g.NeedsGroup && QuestRandomPicker.Fits(g, level) && QuestTrackerLog.IsEligible(g, facts));
                Assert.IsTrue(inRange >= 20, $"level {level}: only {inRange} quests in range");
            }
        }

        [TestMethod]
        public void AboveTheCoveredLevels_ThereIsStillAPick_AndNeverOneMoreThanTenLevelsAbove()
        {
            for (var level = CoveredLevel + 1; level <= 600; level += 5)
            {
                var pool = Pool(level);
                Assert.IsTrue(pool.Count > 0, $"level {level}: nothing to offer");
                Assert.IsTrue(pool.All(g => g.Level.Recommended <= level + QuestRandomPicker.LevelsAbove), $"level {level}");
            }
        }

        [TestMethod]
        public void ANewCharacterTheContentHasNothingFor_IsOfferedTheHighestQuests()
        {
            // 2000: the highest shipped range (PlatinumGolemMountainKingKillTask, 740) is far below 0.7 of it, so nothing fits.
            const int level = 2000;
            var facts = NewCharacter(level);
            var tops = guides.Where(g => g.OfferedByRandom && !g.NeedsGroup && g.Level?.Recommended != null && QuestTrackerLog.IsEligible(g, facts))
                .Select(g => (g.Id, Top: g.Level.RecommendedMax ?? g.Level.Recommended.Value)).OrderByDescending(g => g.Top).ToList();
            var tenth = tops[9].Top;

            Assert.IsFalse(tops.Any(g => QuestRandomPicker.Fits(guides.Single(x => x.Id == g.Id), level)), "control: nothing fits");
            CollectionAssert.AreEquivalent(tops.Where(g => g.Top >= tenth).Select(g => g.Id).ToList(), Pool(level).Select(g => g.Id).ToList());
        }

        [TestMethod]
        public void ALevel999Character_IsOfferedThePlatinumGolem_ThenTheHighestNewQuests()
        {
            var facts = NewCharacter(999);
            CollectionAssert.AreEqual(new[] { "PlatinumGolemMountainKingKillTask" }, Pool(999).Select(g => g.Id).ToArray());

            var tops = guides.Where(g => g.Id != "PlatinumGolemMountainKingKillTask" && g.OfferedByRandom && !g.NeedsGroup && g.Level?.Recommended != null
                    && QuestTrackerLog.IsEligible(g, facts))
                .Select(g => (g.Id, Top: g.Level.RecommendedMax ?? g.Level.Recommended.Value)).OrderByDescending(g => g.Top).ToList();
            var tenth = tops[9].Top;

            CollectionAssert.AreEquivalent(tops.Where(g => g.Top >= tenth).Select(g => g.Id).ToList(),
                Pool(999, skip: new[] { "PlatinumGolemMountainKingKillTask" }).Select(g => g.Id).ToList());
        }

        [TestMethod]
        [DataRow("StrangeCrystal", "ShadowInvasion", 1, 2)]
        [DataRow("FateOfBaelZharon", "ShadowInvasion", 2, 3)]
        [DataRow("DarkRecordings", "ShadowInvasion", 3, 4)]
        [DataRow("DerethExploration", "ExplorationMarkersGroups", 511, 512)]
        public void AQuestThatNeedsItsStampSeveralTimes_IsStillNewShortOfTheCount(string id, string stamp, int before, int done)
        {
            // Level 999: neither guide fits, so only the never completed step can offer both; a finished one leaves the control.
            var control = Gd.Guide("Control", new[] { Gd.Step("a", Gd.Stamp("ControlA")) }, levelRec: 30);
            var pair = new[] { guides.Single(g => g.Id == id), control };

            string[] PoolAt(int solves)
            {
                var f = new FakeTrackerFacts { Level = 999 }.WorldQuest(stamp).WorldQuest("ControlDone").Stamp(stamp, solves);
                return QuestRandomPicker.Candidates(pair, f, null, null).Select(g => g.Id).ToArray();
            }

            CollectionAssert.AreEquivalent(new[] { id, "Control" }, PoolAt(before), $"{id} at {before} of {done}");
            CollectionAssert.AreEquivalent(new[] { "Control" }, PoolAt(done), $"{id} finished");
        }

        [TestMethod]
        public void PvpDailies_ProvingGrounds_AndTheStampMilestones_AreNeverOffered_AtAnyLevel_EvenWhenTheyAreAllThereIs()
        {
            var off = guides.Where(g => g.Id.StartsWith("PvpDaily", StringComparison.Ordinal) || g.Id.StartsWith("ProvingGrounds", StringComparison.Ordinal)
                || g.Id == "QuestStampMilestones").ToList();
            Assert.AreEqual(24, off.Count, "19 PvP dailies, 4 Proving Grounds and Watari's milestones");

            foreach (var level in new[] { 1, 10, 50, 100, 200, 275, 400 })
                Assert.AreEqual(0, QuestRandomPicker.Candidates(off, NewCharacter(level, fellowship: true), null, null).Count, $"level {level}");
        }

        [TestMethod]
        public void TheLivePlayersFacts_ReadTheFellowship()
        {
            // Every other test here uses a fake character, so the one line that reads the real one is pinned in the source.
            var facts = PooledLootSourceText.Read("Source/ACE.Server/QuestStatus/PlayerQuestStatusFacts.cs");
            StringAssert.Matches(facts, new Regex(@"bool\s+InFellowship\s*=>\s*player\.Fellowship\s*!=\s*null\s*;"));
        }

        [TestMethod]
        public void GroupQuests_AreOfferedOnlyInAFellowship()
        {
            // The exclusive quests come first and none of them is a group quest, so they are skipped to reach the retail pool.
            var exclusive = guides.Where(g => g.Exclusive).Select(g => g.Id).ToHashSet();

            foreach (var level in new[] { 40, 80, 100, 150, 200 })
            {
                Assert.IsFalse(Pool(level, skip: exclusive.ToList()).Any(g => g.NeedsGroup), $"level {level}, alone");
                Assert.IsTrue(Pool(level, fellowship: true, skip: exclusive.ToList()).Any(g => g.NeedsGroup), $"level {level}, in a fellowship");
            }
        }
    }
}
