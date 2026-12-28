using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>The evaluator over detector conditions: each reads the guide's own derived row, with the run-start filter.</summary>
    [TestClass]
    public class QuestTrackerDetectorEvaluatorTests
    {
        private static readonly QuestStepState Todo = QuestStepState.Todo, Cur = QuestStepState.Current, Done = QuestStepState.Done;

        private static QuestStepState[] States(QuestEvaluation ev) => ev.Steps.Select(s => s.State).ToArray();

        private static QuestGuide G(string resetOn = null, QuestCondition complete = null)
            => Guide("G", new[]
            {
                Step("enter", EnterDet("dungeon")),
                Step("kill", KillDet(3, 100, 101)),
                Step("turnin", HandInDet(new[] { 200 }, new[] { 300 })),
            }, complete: complete, resetOn: resetOn, sets: new() { ["dungeon"] = new ushort[] { 0x1234 } });

        [TestMethod]
        public void Kill_ShowsHaveOverNeedFromTheDerivedRow_AndFlagsCounter()
        {
            var g = G();
            var facts = new FakeTrackerFacts().Stamp("QuestTracker:G:enter").Stamp("QuestTracker:G:kill", solves: 2);
            var ev = QuestTrackerEvaluator.Evaluate(g, facts);

            var s = ev.Steps[1];
            Assert.AreEqual(Cur, s.State);
            Assert.AreEqual(QuestStepFlags.Counter, s.Flags);
            Assert.AreEqual((ushort)2, s.Have);
            Assert.AreEqual((ushort)3, s.Need);
        }

        [TestMethod]
        public void Kill_IsDoneAtNeed_AndAFewerCountIsNot()
        {
            var g = G();

            CollectionAssert.AreEqual(new[] { Done, Cur, Todo }, States(QuestTrackerEvaluator.Evaluate(g,
                new FakeTrackerFacts().Stamp("QuestTracker:G:enter").Stamp("QuestTracker:G:kill", solves: 2))));
            CollectionAssert.AreEqual(new[] { Done, Done, Cur }, States(QuestTrackerEvaluator.Evaluate(g,
                new FakeTrackerFacts().Stamp("QuestTracker:G:enter").Stamp("QuestTracker:G:kill", solves: 3))));
        }

        [TestMethod]
        public void Kill_WithNoRow_IsZeroOfNeed()
        {
            var ev = QuestTrackerEvaluator.Evaluate(G(), new FakeTrackerFacts());

            Assert.AreEqual((ushort)0, ev.Steps[1].Have);
            Assert.AreEqual((ushort)3, ev.Steps[1].Need);
        }

        [TestMethod]
        public void EnterAndHandIn_AreDoneByTheirOwnRowOnly()
        {
            var g = G();

            CollectionAssert.AreEqual(new[] { Cur, Todo, Todo }, States(QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts())));
            CollectionAssert.AreEqual(new[] { Done, Cur, Todo }, States(QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("QuestTracker:G:enter"))));

            // a row for another guide's step of the same id is a different name
            CollectionAssert.AreEqual(new[] { Cur, Todo, Todo }, States(QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("QuestTracker:Other:enter"))));
        }

        [TestMethod]
        public void HandIn_RowMakesItsStepDone_AndCarriesEarlierStepsForward()
        {
            var ev = QuestTrackerEvaluator.Evaluate(G(), new FakeTrackerFacts().Stamp("QuestTracker:G:turnin"));

            CollectionAssert.AreEqual(new[] { Done, Done, Done }, States(ev));
            Assert.IsFalse(ev.Complete, "complete is the guide's own stamp here, not allSteps");
        }

        [TestMethod]
        public void ARowFromBeforeTheRunStart_ReadsAsNone()
        {
            var g = G(resetOn: "RunStart");
            var facts = new FakeTrackerFacts()
                .Stamp("RunStart", last: 2_000)
                .Stamp("QuestTracker:G:enter", last: 1_000)
                .Stamp("QuestTracker:G:kill", solves: 5, last: 1_000);
            var ev = QuestTrackerEvaluator.Evaluate(g, facts);

            CollectionAssert.AreEqual(new[] { Cur, Todo, Todo }, States(ev));
            Assert.AreEqual((ushort)0, ev.Steps[1].Have, "a stale counter is zero");

            facts.Stamp("QuestTracker:G:enter", last: 2_000);
            Assert.AreEqual(Done, QuestTrackerEvaluator.Evaluate(g, facts).Steps[0].State, "a row at the run start counts");
        }

        [TestMethod]
        public void AllSteps_HoldsWhenTheLastRequiredStepsOwnConditionHolds()
        {
            var g = G(complete: AllSteps());

            Assert.IsFalse(QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("QuestTracker:G:enter")).Complete);

            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("QuestTracker:G:turnin"));
            Assert.IsTrue(ev.Complete);
            Assert.AreEqual(-1, ev.CurrentIndex);
            Assert.IsFalse((ev.Flags & QuestBlockFlags.ManualFinish) != 0);
        }

        [TestMethod]
        public void AllSteps_IgnoresAnOptionalLastStep()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")), Step("b", Stamp("B")), Step("c", Stamp("C"), optional: true) }, complete: AllSteps());

            Assert.IsTrue(QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("B")).Complete, "the last REQUIRED step is b");
            Assert.IsFalse(QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("C")).Complete, "an optional step finishes nothing");
        }

        [TestMethod]
        public void AllSteps_UsesTheStepsOwnConditionNotACarry()
        {
            // step b is "done" by carry once c is, but the last required step is c itself
            var g = Guide("G", new[] { Step("b", Stamp("B")), Step("c", Stamp("C")) }, complete: AllSteps());

            Assert.IsFalse(QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("B")).Complete);
            Assert.IsTrue(QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("C")).Complete, "C alone completes it, and carries B");
        }

        [TestMethod]
        public void ADetectorLeaf_InsideAnyOf_IsReadThroughTheStepsRow()
        {
            var g = Guide("G", new[] { Step("a", Any(KillDet(2, 5), Stamp("Shortcut"))) });

            Assert.AreEqual(Done, QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("QuestTracker:G:a", solves: 2)).Steps[0].State);
            Assert.AreEqual(Done, QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("Shortcut")).Steps[0].State);
            Assert.AreEqual(Cur, QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("QuestTracker:G:a", solves: 1)).Steps[0].State);
        }

        [TestMethod]
        public void ADetectorOutsideAStep_NeverHolds()
        {
            Assert.IsFalse(QuestTrackerEvaluator.Holds(KillDet(1, 5), new FakeTrackerFacts().Stamp("QuestTracker:G:a", solves: 9), 0));
            Assert.IsFalse(QuestTrackerEvaluator.Holds(EnterDet("x"), new FakeTrackerFacts().Stamp("QuestTracker:G:a"), 0));
        }
    }
}
