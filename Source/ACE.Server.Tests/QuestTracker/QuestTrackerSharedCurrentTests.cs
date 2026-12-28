using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// A required manual step has no way to tick on its own, so the step after it shows as Current together with it, up to and including the
    /// first step that has a condition of its own. CurrentIndex stays the first of them; the wire shape is unchanged.
    /// </summary>
    [TestClass]
    public class QuestTrackerSharedCurrentTests
    {
        private static QuestStepState[] States(QuestEvaluation ev) => ev.Steps.Select(s => s.State).ToArray();

        [TestMethod]
        public void AManualCurrentStep_ShowsTheNextStepAsCurrentToo()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")), Step("m", Manual()), Step("n", Stamp("N")), Step("z", Stamp("Z")) });
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("A"));

            CollectionAssert.AreEqual(new[] { QuestStepState.Done, QuestStepState.Current, QuestStepState.Current, QuestStepState.Todo }, States(ev));
            Assert.AreEqual(1, ev.CurrentIndex, "CurrentIndex is the first of the Current steps");
        }

        [TestMethod]
        public void ARunOfManualSteps_ShowsEveryOneAndTheFirstStepWithItsOwnCondition()
        {
            var g = Guide("G", new[] { Step("m1", Manual()), Step("m2", Manual()), Step("m3", Manual()), Step("n", Stamp("N")), Step("z", Stamp("Z")) });
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts());

            CollectionAssert.AreEqual(new[] { QuestStepState.Current, QuestStepState.Current, QuestStepState.Current, QuestStepState.Current, QuestStepState.Todo }, States(ev));
            Assert.AreEqual(0, ev.CurrentIndex);
        }

        [TestMethod]
        public void ACurrentStepWithItsOwnCondition_IsTheOnlyCurrentStep()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")), Step("b", Stamp("B")), Step("c", Stamp("C")) });
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts());

            CollectionAssert.AreEqual(new[] { QuestStepState.Current, QuestStepState.Todo, QuestStepState.Todo }, States(ev));
        }

        [TestMethod]
        public void TheExtraStep_SkipsAnOptionalStepBetween_AndTheOptionalStepIsNotCurrent()
        {
            var g = Guide("G", new[] { Step("m", Manual()), Step("o", Stamp("O"), optional: true), Step("n", Stamp("N")), Step("z", Stamp("Z")) });
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts());

            CollectionAssert.AreEqual(new[] { QuestStepState.Current, QuestStepState.Todo, QuestStepState.Current, QuestStepState.Todo }, States(ev));
        }

        [TestMethod]
        public void AnOptionalManualStep_IsNeverCurrent_SoItSharesNothing()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")), Step("m", Manual(), optional: true), Step("z", Stamp("Z")) });
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts());

            CollectionAssert.AreEqual(new[] { QuestStepState.Current, QuestStepState.Todo, QuestStepState.Todo }, States(ev));
        }

        [TestMethod]
        public void AManualLastStep_HasNoStepToShare()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")), Step("m", Manual()) }, complete: Manual());
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("A"));

            CollectionAssert.AreEqual(new[] { QuestStepState.Done, QuestStepState.Current }, States(ev));
        }

        [TestMethod]
        public void OnceALaterStepIsDone_TheManualStepIsPassed_AndTheSharingStops()
        {
            var g = Guide("G", new[] { Step("m", Manual()), Step("n", Stamp("N")), Step("z", Stamp("Z")) });
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("N"));

            CollectionAssert.AreEqual(new[] { QuestStepState.Done, QuestStepState.Done, QuestStepState.Current }, States(ev));
            Assert.AreEqual(2, ev.CurrentIndex);
        }

        [TestMethod]
        public void UnderHideFuture_TheExtraStepIsRevealed_AndTheRestStaysHidden()
        {
            var g = Guide("G", new[] { Step("m", Manual()), Step("n", Stamp("N")), Step("z", Stamp("Z")) }, spoilers: QuestGuideSpoilers.HideFuture);
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts());

            CollectionAssert.AreEqual(new[] { QuestStepState.Current, QuestStepState.Current, QuestStepState.Hidden }, States(ev));
            Assert.AreEqual("Step n", ev.Steps[1].Text, "the revealed step carries its text");
        }

        [TestMethod]
        public void ACompleteGuide_HasNoCurrentStep_AtAll()
        {
            var g = Guide("G", new[] { Step("m", Manual()), Step("n", Stamp("N")) }, complete: Stamp("Done"));
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("Done"));

            Assert.IsTrue(ev.Steps.All(s => s.State != QuestStepState.Current));
            Assert.AreEqual(-1, ev.CurrentIndex);
        }

        [TestMethod]
        public void TheWireShape_IsUnchanged_EachStepKeepsItsOwnStateByte()
        {
            var g = Guide("G", new[] { Step("m", Manual()), Step("n", Stamp("N")), Step("z", Stamp("Z")) });
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts());
            var view = ev.ToView(null);

            Assert.AreEqual((byte)0, view.CurrentStep, "one currentStep byte: the first");
            Assert.AreEqual(3, view.Steps.Count);
            Assert.AreEqual(2, view.Steps.Count(s => s.State == QuestStepState.Current));
        }
    }
}
