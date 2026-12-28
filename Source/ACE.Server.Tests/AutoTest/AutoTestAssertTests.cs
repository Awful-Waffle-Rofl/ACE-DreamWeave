using System.Linq;
using ACE.Server.AutoTest;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.AutoTest
{
    [TestClass]
    public class AutoTestAssertTests
    {
        private static QuestGuide G() => Guide("G", new[]
        {
            Step("first", Stamp("S1")),
            Step("second", Stamp("S2")),
            Step("third", Stamp("S3")),
        }, complete: Stamp("S3"));

        [DataTestMethod]
        [DataRow(5, AutoTestCmp.AtLeast, 5, true)]
        [DataRow(6, AutoTestCmp.AtLeast, 5, true)]
        [DataRow(4, AutoTestCmp.AtLeast, 5, false)]
        [DataRow(5, AutoTestCmp.Equal, 5, true)]
        [DataRow(6, AutoTestCmp.Equal, 5, false)]
        [DataRow(4, AutoTestCmp.Equal, 5, false)]
        [DataRow(0, AutoTestCmp.Equal, 0, true)]
        public void Compare(int have, AutoTestCmp cmp, int n, bool expected)
            => Assert.AreEqual(expected, AutoTestAssert.Compare(have, cmp, n));

        [TestMethod]
        public void ResolveStep_ByIdFirst_ThenIndex()
        {
            var g = G();

            Assert.IsTrue(AutoTestAssert.TryResolveStep(g, "second", out var i));
            Assert.AreEqual(1, i);
            Assert.IsTrue(AutoTestAssert.TryResolveStep(g, "SECOND", out i));
            Assert.AreEqual(1, i);
            Assert.IsTrue(AutoTestAssert.TryResolveStep(g, "2", out i));
            Assert.AreEqual(2, i);
            Assert.IsFalse(AutoTestAssert.TryResolveStep(g, "3", out _), "index past the end");
            Assert.IsFalse(AutoTestAssert.TryResolveStep(g, "-1", out _));
            Assert.IsFalse(AutoTestAssert.TryResolveStep(g, "nope", out _));
            Assert.IsFalse(AutoTestAssert.TryResolveStep(null, "0", out _));
        }

        [TestMethod]
        public void ResolveStep_ANumericStepId_WinsOverTheIndex()
        {
            var g = Guide("N", new[] { Step("1", Stamp("A")), Step("0", Stamp("B")) }, complete: Stamp("B"));

            Assert.IsTrue(AutoTestAssert.TryResolveStep(g, "1", out var i));
            Assert.AreEqual(0, i, "the step whose id is '1' is index 0");
        }

        [TestMethod]
        public void Step_DoneAndNotDone_FollowTheEvaluator()
        {
            var g = G();
            var none = new FakeTrackerFacts();

            var r = AutoTestAssert.Step(g, "first", wantDone: true, none);
            Assert.IsTrue(r.Found);
            Assert.IsFalse(r.Pass, "nothing stamped: not done");
            Assert.AreEqual(QuestStepState.Current, r.State, "the first required step not done is the current one");

            Assert.IsTrue(AutoTestAssert.Step(g, "first", wantDone: false, none).Pass);

            var some = new FakeTrackerFacts().Stamp("S1");
            Assert.IsTrue(AutoTestAssert.Step(g, "first", true, some).Pass);
            Assert.AreEqual(QuestStepState.Done, AutoTestAssert.Step(g, "first", true, some).State);
            Assert.IsFalse(AutoTestAssert.Step(g, "first", false, some).Pass);
            Assert.IsFalse(AutoTestAssert.Step(g, "second", true, some).Pass);
            Assert.IsTrue(AutoTestAssert.Step(g, "second", false, some).Pass);
        }

        [TestMethod]
        public void Step_ANotDoneStep_PassesNotDoneInEveryNonDoneState()
        {
            var g = G();
            var none = new FakeTrackerFacts();

            // third is Todo (not current), first is Current: both are "not done".
            Assert.AreEqual(QuestStepState.Todo, AutoTestAssert.Step(g, "third", false, none).State);
            Assert.IsTrue(AutoTestAssert.Step(g, "third", false, none).Pass);
            Assert.IsTrue(AutoTestAssert.Step(g, "0", false, none).Pass);
        }

        [TestMethod]
        public void Step_UnknownStep_IsNotFound()
        {
            var r = AutoTestAssert.Step(G(), "nope", true, new FakeTrackerFacts());

            Assert.IsFalse(r.Found);
            Assert.IsFalse(r.Pass);
        }

        [TestMethod]
        public void GuideComplete_ReadsTheCompleteCondition_AndTheLatch()
        {
            var g = G();

            Assert.IsFalse(AutoTestAssert.GuideComplete(g, new FakeTrackerFacts()).Value);
            Assert.IsTrue(AutoTestAssert.GuideComplete(g, new FakeTrackerFacts().Stamp("S3")).Value);
            Assert.IsTrue(AutoTestAssert.GuideComplete(g, new FakeTrackerFacts(), latchedComplete: true).Value);
        }

        // ---- cold world-quest cache: PEND, never a false FAIL ---------------------------------------------------------------

        /// <summary>Facts that fail the test if the evaluator touches them.</summary>
        private sealed class TrippedFacts : FakeTrackerFacts
        {
            public int Touched;
            public override bool HasQuest(string questName) { Touched++; return base.HasQuest(questName); }
            public override int GetQuestSolves(string questName) { Touched++; return base.GetQuestSolves(questName); }
        }

        [TestMethod]
        public void Step_ColdCache_IsPending_AndNeverEvaluates()
        {
            var facts = new TrippedFacts();
            var r = AutoTestAssert.Step(G(), "first", true, facts, ensureCached: _ => false);

            Assert.IsTrue(r.Pending);
            Assert.IsFalse(r.Pass);
            Assert.AreEqual(0, facts.Touched, "the evaluator never ran against a cold cache");
        }

        [TestMethod]
        public void Step_WarmCache_Evaluates()
        {
            var facts = new TrippedFacts().Stamp("S1") as TrippedFacts;
            var r = AutoTestAssert.Step(G(), "first", true, facts, ensureCached: _ => true);

            Assert.IsFalse(r.Pending);
            Assert.IsTrue(r.Pass);
            Assert.IsTrue(facts.Touched > 0);
        }

        [TestMethod]
        public void Guide_ColdCache_IsNull_AndWarmCacheAnswers()
        {
            var facts = new TrippedFacts();

            Assert.IsNull(AutoTestAssert.GuideComplete(G(), facts, false, _ => false));
            Assert.AreEqual(0, facts.Touched);
            Assert.AreEqual(false, AutoTestAssert.GuideComplete(G(), facts, false, _ => true));
        }

        [TestMethod]
        public void UnknownStep_IsNotFound_BeforeAnyCacheAsk()
        {
            var asked = false;
            var r = AutoTestAssert.Step(G(), "nope", true, new FakeTrackerFacts(), ensureCached: _ => { asked = true; return false; });

            Assert.IsFalse(r.Found);
            Assert.IsFalse(asked);
        }

        [TestMethod]
        public void WarmStamps_AreTheReferencedStamps_PlusTheCooldownStamp_WithoutDuplicates()
        {
            var g = Guide("W", new[] { Step("a", Stamp("S1")) }, complete: Stamp("S1"), cooldownStamp: "Cool_W");
            var warm = AutoTestAssert.WarmStamps(g);

            CollectionAssert.IsSubsetOf(g.ReferencedStamps.ToList(), warm.ToList());
            Assert.IsTrue(warm.Contains(QuestTrackerEvaluator.CooldownStamp(g)));
            Assert.AreEqual(warm.Count, warm.Distinct(System.StringComparer.OrdinalIgnoreCase).Count());

            var noCooldown = AutoTestAssert.WarmStamps(G());
            Assert.IsTrue(noCooldown.Contains(QuestTrackerEvaluator.CooldownStamp(G())) || QuestTrackerEvaluator.CooldownStamp(G()) == null);
        }

        // ---- stamp set outcome -----------------------------------------------------------------------------------------------

        [DataTestMethod]
        [DataRow(3, 3, null, null)]
        [DataRow(3, 3, 3, null)]
        [DataRow(2, 5, 2, "capped")]
        [DataRow(2, 5, 1, "capped")]
        [DataRow(0, 5, null, "blocked")]
        [DataRow(0, 5, -1, "blocked")]
        [DataRow(0, 5, 0, "capped")]
        [DataRow(1, 5, 4, "blocked")]
        public void StampSetReason(int have, int want, int? worldMax, string expected)
            => Assert.AreEqual(expected, AutoTestAssert.StampSetReason(have, want, worldMax));

        // ---- item count includes equipped items -------------------------------------------------------------------------------

        [TestMethod]
        public void ItemCount_IsPackPlusSidePacksPlusEquipped()
        {
            const uint wcid = 7_100_001;
            var pack = ACE.Server.Tests.QuestStatus.FakeQuestFacts.MakePack(102, 7);
            var side = ACE.Server.Tests.QuestStatus.FakeQuestFacts.MakePack(24, 0);

            Assert.IsTrue(pack.TryAddToInventory(ACE.Server.Tests.FakeVaultWorld.MakeStack(wcid, 3, 100)));
            Assert.IsTrue(pack.TryAddToInventory(side));
            Assert.IsTrue(side.TryAddToInventory(ACE.Server.Tests.FakeVaultWorld.MakeStack(wcid, 2, 100)));

            var equipped = new System.Collections.Generic.List<ACE.Server.WorldObjects.WorldObject> { ACE.Server.Tests.FakeVaultWorld.MakeStack(wcid, 1, 100) };

            Assert.AreEqual(6, AutoTestAssert.ItemCount(pack, equipped, wcid), "pack 3 + side pack 2 + equipped 1");
            Assert.AreEqual(5, AutoTestAssert.ItemCount(pack, null, wcid));
            Assert.AreEqual(1, AutoTestAssert.ItemCount(null, equipped, wcid));
        }
    }
}
