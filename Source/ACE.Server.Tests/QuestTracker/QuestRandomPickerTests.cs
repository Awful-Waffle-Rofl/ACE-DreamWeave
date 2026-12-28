using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    [TestClass]
    public class QuestRandomPickerTests
    {
        private static QuestGuide G(string id, int? min = 1, int? max = null, int? rec = 5, bool exclusive = false, QuestGuideTier tier = QuestGuideTier.A,
            IReadOnlyList<QuestCondition> requires = null, int? recMax = null, bool group = false, bool random = true)
            => Guide(id, new[] { Step("a", Stamp(id + "A")) }, tier: tier, levelMin: min, levelMax: max, levelRec: rec, exclusive: exclusive, requires: requires,
                levelRecMax: recMax, needsGroup: group, offeredByRandom: random);

        private static string[] Pool(IReadOnlyList<QuestGuide> guides, FakeTrackerFacts f, IReadOnlyList<string> skip = null, Func<QuestGuide, bool> filter = null)
            => QuestRandomPicker.Candidates(guides, f, null, skip, filter: filter).Select(g => g.Id).ToArray();

        /// <summary>A character who can solve every named guide's complete stamp ("<id>Done").</summary>
        private static FakeTrackerFacts Facts(int level, params string[] solvable)
        {
            var f = new FakeTrackerFacts { Level = level };
            foreach (var id in solvable)
                f.WorldQuest(id + "Done");
            return f;
        }

        private static QuestGuide Pick(IReadOnlyList<QuestGuide> guides, FakeTrackerFacts f, double u = 0, string primary = null, IReadOnlyList<string> skip = null)
            => QuestRandomPicker.Pick(guides, f, primary, skip, () => u);

        [TestMethod]
        public void TierC_IsNeverPicked()
        {
            var guides = new[] { G("Stub", tier: QuestGuideTier.C), G("Real") };
            var f = Facts(5, "Stub", "Real");

            for (var i = 0; i < 10; i++)
                Assert.AreEqual("Real", Pick(guides, f, i / 10.0).Id);

            Assert.IsNull(Pick(new[] { guides[0] }, f));
        }

        [TestMethod]
        public void NoLevelMin_IsNotEligible() => Assert.IsNull(Pick(new[] { G("X", min: null) }, Facts(5, "X")));

        [TestMethod]
        public void LevelBelowMin_IsExcluded_ThereIsNoMaxGate()
        {
            // level.max never excludes a quest from random. Far above the recommended level it is still offered, as a quest never completed.
            var g = new[] { G("X", min: 10, max: 20) };

            Assert.IsNull(Pick(g, Facts(9, "X")), "below min");
            Assert.AreEqual("X", Pick(g, Facts(10, "X")).Id, "at min");
            Assert.AreEqual("X", Pick(g, Facts(20, "X")).Id, "at max");
            Assert.AreEqual("X", Pick(g, Facts(21, "X")).Id, "above max is still offered");
            Assert.AreEqual("X", Pick(g, Facts(275, "X")).Id, "far above max is still offered");
            Assert.AreEqual("Y", Pick(new[] { G("Y", min: 10, max: null) }, Facts(275, "Y")).Id);
        }

        [TestMethod]
        public void CompleteStampThatCannotBeSolved_OrIsAtMaxSolves_IsExcluded()
        {
            var g = new[] { G("X") };

            Assert.IsNull(Pick(g, Facts(5)), "no world quest row: CanSolve is false");
            Assert.IsNull(Pick(g, Facts(5).MaxedOut("XDone")), "at max solves");
            Assert.IsNull(Pick(g, new FakeTrackerFacts { Level = 5, NowUnix = 100 }.WorldQuest("XDone", 500)), "on cooldown");
            Assert.AreEqual("X", Pick(g, Facts(5, "X")).Id);
        }

        [TestMethod]
        public void LockedGuides_AreExcluded_AndWhenAllAreLockedThereIsNothing()
        {
            var open = G("Open");
            var locked1 = G("L1", requires: new QuestCondition[] { Stamp("Prereq") });
            var locked2 = G("L2", requires: new QuestCondition[] { Stamp("Prereq2") });
            var f = Facts(5, "Open", "L1", "L2");

            for (var i = 0; i < 10; i++)
                Assert.AreEqual("Open", Pick(new[] { locked1, open, locked2 }, f, i / 10.0).Id);

            Assert.IsNull(Pick(new[] { locked1, locked2 }, f), "all locked");
            Assert.AreEqual("L1", Pick(new[] { locked1, locked2 }, Facts(5, "L1", "L2").Stamp("Prereq")).Id, "unlocked by the prerequisite");
        }

        [TestMethod]
        public void ResetOnGuide_WithAPrerequisiteOlderThanItsRunStart_StaysEligible()
        {
            // The prerequisite (stamp 500) predates the guide's own run start (resetOn stamp 900). Prerequisites are about the past, so the guide
            // must not lock itself; evaluating them against the guide's run start would.
            var g = Guide("R", new[] { Step("a", Stamp("RA")) }, resetOn: "RunReset", requires: new QuestCondition[] { Stamp("Prereq") }, levelRec: 5);
            var f = Facts(5, "R").Stamp("Prereq", last: 500).Stamp("RunReset", last: 900);

            Assert.IsTrue(QuestTrackerLog.IsEligible(g, f));
            Assert.AreEqual("R", Pick(new[] { g }, f).Id);
        }

        [TestMethod]
        public void UnmetRequires_ExcludesTheGuide()
        {
            var g = new[] { G("X", requires: new QuestCondition[] { Stamp("Prereq") }) };

            Assert.IsNull(Pick(g, Facts(5, "X")));
            Assert.AreEqual("X", Pick(g, Facts(5, "X").Stamp("Prereq")).Id);
        }

        [TestMethod]
        public void CurrentPrimary_IsExcluded()
        {
            var g = new[] { G("A"), G("B") };

            for (var i = 0; i < 10; i++)
                Assert.AreEqual("B", Pick(g, Facts(5, "A", "B"), i / 10.0, primary: "a").Id);
        }

        [TestMethod]
        public void SkipList_ExcludesTheLastFiveRerolls_AndOnlyThose()
        {
            var ids = new[] { "G1", "G2", "G3", "G4", "G5", "G6", "G7" };
            var guides = ids.Select(i => G(i)).ToArray();
            var f = Facts(5, ids);
            var history = new QuestRerollHistory();

            foreach (var id in new[] { "G1", "G2", "G3", "G4", "G5", "G6" })
                history.Add(id);

            CollectionAssert.AreEqual(new[] { "G2", "G3", "G4", "G5", "G6" }, history.Snapshot().ToArray(), "capacity 5; the oldest drops");

            for (var i = 0; i < 20; i++)
            {
                var picked = Pick(guides, f, i / 20.0, skip: history.Snapshot()).Id;
                Assert.IsTrue(picked == "G1" || picked == "G7", picked);
            }

            history.Add("G1");
            history.Add("G1");
            Assert.AreEqual(5, history.Snapshot().Count, "a repeat does not take two slots");
        }

        [TestMethod]
        public void TwoFittingGuidesBothOfferedLately_TheOlderOneIsOffered()
        {
            var guides = new[] { G("A"), G("B") };
            var f = Facts(5, "A", "B");

            CollectionAssert.AreEqual(new[] { "A" }, Pool(guides, f, skip: new[] { "A", "B" }));
            CollectionAssert.AreEqual(new[] { "B" }, Pool(guides, f, skip: new[] { "B", "A" }));
        }

        [TestMethod]
        public void TheOnlyFittingGuide_IsOfferedAgain()
            => CollectionAssert.AreEqual(new[] { "A" }, Pool(new[] { G("A") }, Facts(5, "A"), skip: new[] { "A" }));

        [TestMethod]
        public void WhenAllWereOfferedLately_TheOneOfferedLongestAgoIsOffered()
        {
            var guides = new[] { G("A"), G("B"), G("C") };
            var f = Facts(5, "A", "B", "C");

            CollectionAssert.AreEqual(new[] { "C" }, Pool(guides, f, skip: new[] { "C", "A", "B" }));
            CollectionAssert.AreEqual(new[] { "C" }, Pool(guides, f, skip: new[] { "Gone", "C", "A", "B" }), "the oldest of those that fit");

            // The history decides, not exclusivity.
            var mixed = new[] { G("R"), G("X", exclusive: true) };
            CollectionAssert.AreEqual(new[] { "R" }, Pool(mixed, Facts(5, "R", "X"), skip: new[] { "R", "X" }));
            CollectionAssert.AreEqual(new[] { "X" }, Pool(mixed, Facts(5, "R", "X"), skip: new[] { "X", "R" }));
        }

        [TestMethod]
        public void EmptyPool_ReturnsNull()
        {
            Assert.IsNull(Pick(Array.Empty<QuestGuide>(), Facts(5)));
            Assert.IsNull(Pick(null, Facts(5)));
            Assert.IsNull(Pick(new[] { G("A") }, Facts(5, "A"), primary: "A"), "only quest is the primary");
        }

        [TestMethod]
        public void ExclusiveEligibleQuests_AreTheWholePool_WhenAnyExist()
        {
            var guides = new[] { G("Ord1"), G("Ord2"), G("Exc1", exclusive: true), G("Exc2", exclusive: true) };
            var f = Facts(5, "Ord1", "Ord2", "Exc1", "Exc2");

            for (var i = 0; i < 40; i++)
                StringAssert.StartsWith(Pick(guides, f, i / 40.0).Id, "Exc");
        }

        [TestMethod]
        public void ExclusivePool_FallsBackToTheRest_WhenNoExclusiveIsEligible()
        {
            // The exclusive guide is out of level; the ordinary ones are all that is left.
            var guides = new[] { G("Ord1"), G("Exc1", min: 50, exclusive: true) };
            var f = Facts(5, "Ord1", "Exc1");

            Assert.AreEqual("Ord1", Pick(guides, f).Id);
        }

        [TestMethod]
        public void Weight_IsOneOverOnePlusDistanceFromTheRecommendedRange()
        {
            Assert.AreEqual(1.0, QuestRandomPicker.Weight(G("X", rec: 10), 10), 1e-12);
            Assert.AreEqual(1.0 / 3, QuestRandomPicker.Weight(G("X", rec: 12), 10), 1e-12);
            Assert.AreEqual(1.0 / 3, QuestRandomPicker.Weight(G("X", rec: 8), 10), 1e-12);
            Assert.AreEqual(1.0 / 11, QuestRandomPicker.Weight(G("X", rec: 20), 10), 1e-12);

            var range = G("R", rec: 60, recMax: 100);
            Assert.AreEqual(1.0 / 3, QuestRandomPicker.Weight(range, 58), 1e-12, "below the range: distance to the bottom");
            Assert.AreEqual(1.0, QuestRandomPicker.Weight(range, 60), 1e-12);
            Assert.AreEqual(1.0, QuestRandomPicker.Weight(range, 80), 1e-12, "inside");
            Assert.AreEqual(1.0, QuestRandomPicker.Weight(range, 100), 1e-12);
            Assert.AreEqual(1.0 / 3, QuestRandomPicker.Weight(range, 102), 1e-12, "above the range: distance to the top");
        }

        [TestMethod]
        public void Draw_Boundaries_FollowTheFormulaWeights()
        {
            // Level 10; recommended 10, 12, 20 -> weights 1, 1/3, 1/11, total 47/33. Shares (in id order A, B, C):
            // A 33/47 = 0.70213, B up to 44/47 = 0.93617, C the rest.
            var guides = new[] { G("A", rec: 10), G("B", rec: 12), G("C", rec: 20) };
            var f = Facts(10, "A", "B", "C");

            Assert.AreEqual("A", Pick(guides, f, 0.0).Id);
            Assert.AreEqual("A", Pick(guides, f, 0.70).Id);
            Assert.AreEqual("B", Pick(guides, f, 0.71).Id);
            Assert.AreEqual("B", Pick(guides, f, 0.93).Id);
            Assert.AreEqual("C", Pick(guides, f, 0.94).Id);
            Assert.AreEqual("C", Pick(guides, f, 1.0).Id, "an out-of-range draw clamps to the last guide");
        }

        [TestMethod]
        public void Distribution_OverEvenlySpacedDraws_IsTheFormulaShares()
        {
            // 470 draws at (i + 0.5) / 470: the counts are the shares 33 : 11 : 3 of the 47/33 total, times 10, from the formula alone.
            var guides = new[] { G("A", rec: 10), G("B", rec: 12), G("C", rec: 20) };
            var f = Facts(10, "A", "B", "C");
            var counts = new Dictionary<string, int> { ["A"] = 0, ["B"] = 0, ["C"] = 0 };

            for (var i = 0; i < 470; i++)
                counts[Pick(guides, f, (i + 0.5) / 470).Id]++;

            Assert.AreEqual(330, counts["A"]);
            Assert.AreEqual(110, counts["B"]);
            Assert.AreEqual(30, counts["C"]);
        }

        // ------------------------------------------------------------------ the level fit rules

        [TestMethod]
        public void Fits_FromSevenTenthsOfTheLevel_ToTenLevelsAbove()
        {
            Assert.IsTrue(QuestRandomPicker.Fits(G("X", rec: 70), 100));
            Assert.IsFalse(QuestRandomPicker.Fits(G("X", rec: 69), 100));
            Assert.IsTrue(QuestRandomPicker.Fits(G("X", rec: 110), 100));
            Assert.IsFalse(QuestRandomPicker.Fits(G("X", rec: 111), 100));

            Assert.IsTrue(QuestRandomPicker.Fits(G("X", rec: 14), 20));
            Assert.IsFalse(QuestRandomPicker.Fits(G("X", rec: 13), 20));
            Assert.IsTrue(QuestRandomPicker.Fits(G("X", rec: 30), 20));
            Assert.IsFalse(QuestRandomPicker.Fits(G("X", rec: 31), 20));

            // 0.7 x 90 is 63 exactly; a float comparison of 0.7 * 90 would not be.
            Assert.IsTrue(QuestRandomPicker.Fits(G("X", rec: 63), 90));
            Assert.IsFalse(QuestRandomPicker.Fits(G("X", rec: 62), 90));

            Assert.IsFalse(QuestRandomPicker.Fits(G("X", rec: null), 1), "no recommended level: never");
            Assert.IsTrue(QuestRandomPicker.Fits(G("X", rec: 1), 275, 0), "lower bound 0");
        }

        [TestMethod]
        public void Fits_ARange_WhenItOverlapsTheWindow_AtBothEnds()
        {
            // The window at level 100 is 70..110.
            Assert.IsTrue(QuestRandomPicker.Fits(G("X", rec: 50, recMax: 70), 100), "the top touches the lower bound");
            Assert.IsFalse(QuestRandomPicker.Fits(G("X", rec: 50, recMax: 69), 100));
            Assert.IsTrue(QuestRandomPicker.Fits(G("X", rec: 110, recMax: 200), 100), "the bottom touches the upper bound");
            Assert.IsFalse(QuestRandomPicker.Fits(G("X", rec: 111, recMax: 200), 100));
            Assert.IsTrue(QuestRandomPicker.Fits(G("X", rec: 10, recMax: 275), 100), "the range spans the window");
        }

        [TestMethod]
        public void AQuestMoreThanTenLevelsAbove_IsNeverOffered_EvenWhenNothingElseIsThere()
        {
            var f = Facts(100, "Hard", "Range", "Edge");

            Assert.IsNull(Pick(new[] { G("Hard", rec: 111), G("Range", rec: 200, recMax: 250, exclusive: true) }, f));
            Assert.AreEqual("Edge", Pick(new[] { G("Hard", rec: 111, exclusive: true), G("Edge", rec: 110) }, f).Id);
        }

        [TestMethod]
        public void AFarTooEasyExclusive_GivesWayToAnInRangeRetailQuest()
        {
            var guides = new[] { G("Exc1", rec: 1, exclusive: true), G("Exc2", rec: 5, exclusive: true), G("Retail", rec: 20) };
            var f = Facts(20, "Exc1", "Exc2", "Retail");

            for (var i = 0; i < 20; i++)
                Assert.AreEqual("Retail", Pick(guides, f, i / 20.0).Id);
        }

        [TestMethod]
        public void TheFallback_LowersTheLowerBoundByTenths_AndStopsAtTheFirstStepWithAQuest()
        {
            var f = Facts(100, "A75", "A70", "X70", "A69", "A60", "A59", "E50", "A1");

            // Every quest completed before and ready again: with no new quest left, the bound drops (rule 4).
            foreach (var id in new[] { "A75", "A70", "X70", "A69", "A60", "A59", "E50", "A1" })
                f.Stamp(id + "Done");

            CollectionAssert.AreEqual(new[] { "A70" }, Pool(new[] { G("A70", rec: 70), G("A69", rec: 69, exclusive: true) }, f), "0.7 holds: no step down");
            CollectionAssert.AreEqual(new[] { "A60", "A69" }, Pool(new[] { G("A69", rec: 69), G("A60", rec: 60), G("A59", rec: 59) }, f), "the 0.6 step");
            CollectionAssert.AreEqual(new[] { "A60" }, Pool(new[] { G("A60", rec: 60), G("E50", rec: 50, exclusive: true) }, f), "a retail quest at 0.6 is before an exclusive at 0.5");
            CollectionAssert.AreEqual(new[] { "A59" }, Pool(new[] { G("A59", rec: 59, exclusive: true), G("E50", rec: 50) }, f), "exclusive first inside a step");
            CollectionAssert.AreEqual(new[] { "A1" }, Pool(new[] { G("A1", rec: 1) }, f), "down to 0");
            CollectionAssert.AreEqual(new[] { "A70" }, Pool(new[] { G("A70", rec: 70), G("A60", rec: 60) }, f, skip: new[] { "A70" }), "a quest that fits is offered again before an easier one");
            CollectionAssert.AreEqual(new[] { "A75" }, Pool(new[] { G("A70", rec: 70), G("A75", rec: 75), G("A60", rec: 60) }, f, skip: new[] { "A70" }), "one not offered lately goes first");
            CollectionAssert.AreEqual(new[] { "A75" }, Pool(new[] { G("X70", rec: 70, exclusive: true), G("A75", rec: 75) }, f, skip: new[] { "X70" }), "a retail quest not offered lately goes before an exclusive one that was");
            Assert.AreEqual("A60", Pick(new[] { G("A70", rec: 70), G("A60", rec: 60) }, f, primary: "A70", skip: new[] { "A70" }).Id, "the current quest is never offered again, so the bound drops");
        }

        [TestMethod]
        public void ARandomFalseQuest_AndOneWithNoRecommendedLevel_AreNeverOffered()
        {
            var guides = new[] { G("Off", rec: 100, random: false, exclusive: true), G("NoRec", rec: null, exclusive: true), G("Easy", rec: 1) };
            var f = Facts(100, "Off", "NoRec", "Easy");

            for (var i = 0; i < 10; i++)
                Assert.AreEqual("Easy", Pick(guides, f, i / 10.0).Id);

            Assert.IsNull(Pick(new[] { guides[0], guides[1] }, f), "not at any step");
            Assert.IsTrue(QuestTrackerLog.IsEligible(guides[0], f), "eligibility itself is unchanged");
            Assert.IsTrue(QuestTrackerLog.IsEligible(guides[1], f));
        }

        [TestMethod]
        public void AGroupQuest_IsOfferedOnlyInAFellowship()
        {
            var guides = new[] { G("Group", rec: 100, group: true), G("Solo", rec: 50) };
            var f = Facts(100, "Group", "Solo");

            CollectionAssert.AreEqual(new[] { "Solo" }, Pool(guides, f), "alone: the fallback goes past the group quest");
            Assert.IsNull(Pick(new[] { guides[0] }, f));
            Assert.IsTrue(QuestTrackerLog.IsEligible(guides[0], f), "eligibility itself is unchanged");

            f.InFellowship = true;
            CollectionAssert.AreEqual(new[] { "Group" }, Pool(guides, f));
        }

        [TestMethod]
        public void TheFilter_AppliesBeforeTheSteps_SoTheFallbackWorksOnFilteredQuests()
        {
            var guides = new[] { G("Near", rec: 100), G("Far", rec: 30) };
            var f = Facts(100, "Near", "Far");

            CollectionAssert.AreEqual(new[] { "Far" }, Pool(guides, f, filter: g => g.Id == "Far"));
            CollectionAssert.AreEqual(Array.Empty<string>(), Pool(guides, f, filter: g => false));
        }

        [TestMethod]
        public void FeedRandomOp_PicksTheOnlyEligibleQuest_AndWritesThePrimary()
        {
            var rig = new FeedRig();
            rig.Catalog = Catalog(G("Only"), G("Stub", tier: QuestGuideTier.C));
            rig.Facts.Level = 5;
            rig.Facts.WorldQuest("OnlyDone").WorldQuest("StubDone");
            rig.Tick();

            rig.Feed.HandleRequest(new ACE.Server.QuestTracker.QuestTrackerRequest(QuestTrackerOp.Random, 0, ""));
            rig.Tick(1000);

            Assert.AreEqual("v1|Only", rig.Primary);
            Assert.AreEqual("Only", rig.Decode().QuestId);

            // Rerolling: Only is now primary and in the skip list, so nothing is eligible and the primary stays.
            rig.Feed.HandleRequest(new ACE.Server.QuestTracker.QuestTrackerRequest(QuestTrackerOp.Random, 0, ""));
            rig.Tick(1000);
            Assert.AreEqual("v1|Only", rig.Primary);
        }

        [TestMethod]
        public void FeedRandomOp_WhileRowsLoad_PicksOnceTheyAreIn()
        {
            var rig = new FeedRig();
            rig.Catalog = Catalog(G("Only"));
            rig.Facts.Level = 5;
            rig.Facts.WorldQuest("OnlyDone");
            rig.WarmReady = false;
            rig.Tick();

            rig.Feed.HandleRequest(new ACE.Server.QuestTracker.QuestTrackerRequest(QuestTrackerOp.Random, 0, ""));
            rig.Tick(100);
            Assert.IsNull(rig.Primary, "rows still loading: nothing picked yet");

            rig.Tick(1000);
            Assert.IsNull(rig.Primary, "still loading after the first retry");

            rig.WarmReady = true;
            rig.Tick(1000);
            rig.Tick(1000);

            Assert.AreEqual("v1|Only", rig.Primary);
            Assert.AreEqual("Only", rig.Decode().QuestId);

            // The pending flag is spent: another tick does not pick again (Only is primary and skipped).
            rig.Primary = null;
            rig.Tick(5000);
            Assert.IsNull(rig.Primary);
        }

        [TestMethod]
        public void FeedRandomOp_PendingPick_IsCancelledByUntrack()
        {
            var rig = new FeedRig();
            rig.Catalog = Catalog(G("Only"));
            rig.Facts.Level = 5;
            rig.Facts.WorldQuest("OnlyDone");
            rig.WarmReady = false;
            rig.Tick();

            rig.Feed.HandleRequest(new ACE.Server.QuestTracker.QuestTrackerRequest(QuestTrackerOp.Random, 0, ""));
            rig.Feed.HandleRequest(new ACE.Server.QuestTracker.QuestTrackerRequest(QuestTrackerOp.Untrack, 0, ""));
            rig.WarmReady = true;
            rig.Tick(1000);
            rig.Tick(1000);

            Assert.IsNull(rig.Primary);
        }

        [TestMethod]
        public void FeedRandomOp_GivesUpAfterTheLogWarmWindow_AndDropsTheClick()
        {
            var rig = new FeedRig();
            rig.Catalog = Catalog(G("Only"));
            rig.Facts.Level = 5;
            rig.Facts.WorldQuest("OnlyDone");
            rig.WarmReady = false;
            rig.Tick();

            rig.Feed.HandleRequest(new ACE.Server.QuestTracker.QuestTrackerRequest(QuestTrackerOp.Random, 0, ""));

            for (var i = 0; i < 14; i++)
                rig.Tick(500);

            rig.WarmReady = true;
            rig.Tick(1000);
            rig.Tick(1000);

            Assert.IsNull(rig.Primary, "past the give-up the pending pick is dropped, not applied late");
        }

        [TestMethod]
        public void FeedRandomOp_TellsThePlayer_WhenNothingIsEligible_OrTheRowsNeverLoad()
        {
            var said = new List<string>();

            // Empty pool: the only quest is the player's own primary.
            var rig = new FeedRig(say: said.Add);
            rig.Catalog = Catalog(G("Only"));
            rig.Facts.Level = 5;
            rig.Facts.WorldQuest("OnlyDone");
            rig.Primary = "v1|Only";
            rig.Tick();
            rig.Feed.HandleRequest(new ACE.Server.QuestTracker.QuestTrackerRequest(QuestTrackerOp.Random, 0, ""));
            CollectionAssert.AreEqual(new[] { QuestTrackerCommandService.NoEligibleLine }, said);

            // Give-up after the warm window: the same loading line /quest random sends.
            said.Clear();
            var cold = new FeedRig(say: said.Add);
            cold.Catalog = Catalog(G("Only"));
            cold.Facts.Level = 5;
            cold.Facts.WorldQuest("OnlyDone");
            cold.WarmReady = false;
            cold.Tick();
            cold.Feed.HandleRequest(new ACE.Server.QuestTracker.QuestTrackerRequest(QuestTrackerOp.Random, 0, ""));
            Assert.AreEqual(0, said.Count, "still inside the warm window: nothing said yet");

            for (var i = 0; i < 14; i++)
                cold.Tick(500);

            CollectionAssert.AreEqual(new[] { QuestTrackerCommandService.StillLoadingLine }, said);
        }
    }
}
