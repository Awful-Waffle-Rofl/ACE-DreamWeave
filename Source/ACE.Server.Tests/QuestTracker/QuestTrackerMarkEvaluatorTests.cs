using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>The evaluator half of the player's step marks: a markable step's own condition is "its condition OR a mark row in this run".</summary>
    [TestClass]
    public class QuestTrackerMarkEvaluatorTests
    {
        /// <summary>keys (bypassable, needs 4 of item 500) -> gate (required) -> bonus (optional) -> boss (required). Completes on BossDead.</summary>
        private static QuestGuide Aviator(string resetOn = null, QuestGuideSpoilers spoilers = QuestGuideSpoilers.All)
            => Guide("G", new[]
            {
                Bypass("keys", Item(500, 4)),
                Step("gate", Stamp("GateOpened")),
                Step("bonus", Stamp("BonusDone"), optional: true),
                Step("boss", Stamp("BossDead")),
            }, complete: Stamp("BossDead"), resetOn: resetOn, spoilers: spoilers);

        /// <summary>shortcut (optional, FIRST) -> a (required) -> b (bypassable).</summary>
        private static QuestGuide OptionalFirst()
            => Guide("O", new[]
            {
                Step("shortcut", Stamp("Short"), optional: true),
                Step("a", Stamp("A")),
                Bypass("b", Item(7)),
            }, complete: Stamp("Done"));

        private static FakeTrackerFacts WithMark(QuestGuide g, int step, FakeTrackerFacts facts = null, long? last = null)
            => (facts ?? new FakeTrackerFacts()).Stamp(g.MarkStamp(step), 1, last);

        private static QuestStepFlags Flags(QuestEvaluation ev, int i) => ev.Steps[i].Flags;

        // ------------------------------------------------------------------ the row

        [TestMethod]
        public void MarkStamp_IsBuiltFromTheGuideAndStepIds_AndIsWatched()
        {
            var g = Aviator();

            Assert.AreEqual("QuestTracker:G:keys:mark", g.MarkStamp(0));
            Assert.AreEqual("QuestTracker:G:bonus:mark", g.MarkStamp(2));
            Assert.IsTrue(g.WatchesStamp("QuestTracker:G:keys:mark"), "a bypassable step's mark refreshes the feed");
            Assert.IsTrue(g.WatchesStamp("QuestTracker:G:bonus:mark"), "so does an optional step's");
            Assert.IsFalse(g.WatchesStamp("QuestTracker:G:gate:mark"), "a required step has no mark row to watch");
            CollectionAssert.AreEquivalent(new[] { "QuestTracker:G:keys:mark", "QuestTracker:G:bonus:mark" }, g.MarkStamps.ToArray());
            Assert.IsFalse(g.ReferencedStamps.Contains("QuestTracker:G:keys:mark"), "derived rows are not authored stamps (the CI lint checks that set)");
        }

        [TestMethod]
        public void AMarkRow_IsNotWorthAQuestStamp()
        {
            Assert.IsFalse(ACE.Server.Entity.QuestStamps.IsEligible(Aviator().MarkStamp(0)));
            Assert.IsFalse(ACE.Server.Entity.QuestStamps.IsEligible(Aviator().MarkStamp(2)));
        }

        // ------------------------------------------------------------------ the OR

        [TestMethod]
        public void ABypassableStep_IsDoneByItsMark_AndTheStepsAfterItAdvance()
        {
            var g = Aviator();
            var ev = QuestTrackerEvaluator.Evaluate(g, WithMark(g, 0));

            Assert.AreEqual(QuestStepState.Done, ev.Steps[0].State);
            Assert.AreEqual(1, ev.CurrentIndex, "the gate is current now");
            Assert.AreEqual(QuestStepState.Current, ev.Steps[1].State);
            Assert.IsTrue(ev.Started);
        }

        [TestMethod]
        public void AnOptionalStep_IsDoneByItsMark_AndReadsDone()
        {
            var g = Aviator();
            var facts = WithMark(g, 2, new FakeTrackerFacts().Stamp("GateOpened"));
            var ev = QuestTrackerEvaluator.Evaluate(g, facts);

            Assert.AreEqual(QuestStepState.Done, ev.Steps[2].State);
            Assert.AreEqual(QuestStepFlags.Optional | QuestStepFlags.Marked, Flags(ev, 2));
        }

        [TestMethod]
        public void AMarkedStep_CarriesForwardLikeAnyDoneStep()
        {
            // a required marked step makes every earlier required step done...
            var g = Guide("C", new[]
            {
                Step("a", Stamp("A")),
                Step("b", Stamp("B")),
                Bypass("c", Item(9)),
                Step("d", Stamp("D")),
            });
            var ev = QuestTrackerEvaluator.Evaluate(g, WithMark(g, 2));

            CollectionAssert.AreEqual(new[] { QuestStepState.Done, QuestStepState.Done, QuestStepState.Done, QuestStepState.Current }, ev.States());
            Assert.AreEqual(QuestStepFlags.Marked, Flags(ev, 2), "the marked step is Marked");
            Assert.AreEqual((QuestStepFlags)0, Flags(ev, 0), "a and b are done by carry, not by a mark");
            Assert.AreEqual((QuestStepFlags)0, Flags(ev, 1));

            // ...and a marked optional step passes an earlier required manual step, as an optional step done by itself does.
            var m = Guide("M", new[] { Step("m", Manual()), Step("o", Stamp("O"), optional: true), Step("z", Stamp("Z")) });
            var evm = QuestTrackerEvaluator.Evaluate(m, WithMark(m, 1));

            Assert.AreEqual(QuestStepState.Done, evm.Steps[0].State, "the manual step is passed");
            Assert.AreEqual(QuestStepState.Done, evm.Steps[1].State);
            Assert.AreEqual(2, evm.CurrentIndex);
        }

        [TestMethod]
        public void ABypassableMark_CountsAsTheLastRequiredStep_ForAllSteps()
        {
            var g = Guide("S", new[] { Step("a", Stamp("A")), Bypass("b", Item(9)) }, complete: AllSteps());

            Assert.IsFalse(QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("A")).Complete);
            Assert.IsTrue(QuestTrackerEvaluator.Evaluate(g, WithMark(g, 1)).Complete, "the mark is the step's own condition");
        }

        [TestMethod]
        public void AMarkRow_OnANonMarkableStep_IsIgnored()
        {
            var g = Aviator();
            // not a MarkStamp name the guide can make (the gate is required and not bypassable), but the row a careless writer could leave behind
            var facts = new FakeTrackerFacts().Stamp("QuestTracker:G:gate:mark").Stamp("QuestTracker:G:boss:mark");
            var ev = QuestTrackerEvaluator.Evaluate(g, facts);

            Assert.AreEqual(QuestStepState.Current, ev.Steps[0].State);
            Assert.IsTrue(ev.States().Skip(1).All(s => s == QuestStepState.Todo), "no later step moved");
            Assert.IsTrue(ev.Steps.All(s => (s.Flags & QuestStepFlags.Marked) == 0));

            // the same through a guide whose required step has no flag, asked by index
            Assert.IsFalse(QuestTrackerMarks.Held(g, facts, 0, 1), "required, not bypassable");
            Assert.IsFalse(QuestTrackerMarks.Held(g, facts, 0, 3));
        }

        // ------------------------------------------------------------------ runs

        [TestMethod]
        public void AMarkFromBeforeTheRunStart_DoesNotCount()
        {
            var g = Aviator(resetOn: "Reset");
            var facts = WithMark(g, 0, new FakeTrackerFacts().Stamp("Reset", 1, 2000), last: 1000);

            var ev = QuestTrackerEvaluator.Evaluate(g, facts);
            Assert.AreEqual(QuestStepState.Current, ev.Steps[0].State, "a stale mark is not read");
            Assert.AreEqual(QuestStepFlags.Markable, Flags(ev, 0), "and the step can be marked again");

            var fresh = WithMark(g, 0, new FakeTrackerFacts().Stamp("Reset", 1, 2000), last: 2000);
            Assert.AreEqual(QuestStepState.Done, QuestTrackerEvaluator.Evaluate(g, fresh).Steps[0].State, "a mark at the run start counts");
        }

        // ------------------------------------------------------------------ the wire bits

        [TestMethod]
        public void Markable_IsSetOnlyWhereAMarkWouldSucceed()
        {
            var g = Aviator();
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts());

            Assert.AreEqual(QuestStepFlags.Markable, Flags(ev, 0), "the current bypassable step");
            Assert.AreEqual((QuestStepFlags)0, Flags(ev, 1), "a plain required step");
            Assert.AreEqual(QuestStepFlags.Optional, Flags(ev, 2), "an optional step behind an undone required step is not reachable");
            Assert.AreEqual((QuestStepFlags)0, Flags(ev, 3));

            var later = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("GateOpened"));
            Assert.AreEqual(QuestStepFlags.Optional | QuestStepFlags.Markable, Flags(later, 2), "reachable once the gate is done");
            Assert.AreEqual((QuestStepFlags)0, Flags(later, 0), "the keys step is done by carry (the gate is done), so it is no longer markable");
        }

        [TestMethod]
        public void Markable_IsClear_OnADoneStep_AndOnACompleteGuide()
        {
            var g = Aviator();
            var done = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Items(500, 4));
            Assert.AreEqual(QuestStepState.Done, done.Steps[0].State);
            Assert.AreEqual((QuestStepFlags)0, Flags(done, 0), "done by its own condition: nothing to mark");

            var complete = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("BossDead"));
            Assert.IsTrue(complete.Complete);
            Assert.IsTrue(complete.Steps.All(s => (s.Flags & (QuestStepFlags.Markable | QuestStepFlags.Marked)) == 0));

            var latched = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts(), latchedComplete: true);
            Assert.IsTrue(latched.Steps.All(s => (s.Flags & (QuestStepFlags.Markable | QuestStepFlags.Marked)) == 0), "a latched guide offers no marks");
        }

        [TestMethod]
        public void Marked_IsSetOnlyWhenTheMarkAloneMakesTheStepDone()
        {
            var g = Aviator();

            var byMark = QuestTrackerEvaluator.Evaluate(g, WithMark(g, 0));
            Assert.AreEqual(QuestStepFlags.Marked, Flags(byMark, 0));

            var both = QuestTrackerEvaluator.Evaluate(g, WithMark(g, 0, new FakeTrackerFacts().Items(500, 4)));
            Assert.AreEqual(QuestStepState.Done, both.Steps[0].State);
            Assert.AreEqual((QuestStepFlags)0, Flags(both, 0), "done on its own too: not Marked, so the client does not offer an Unmark that would be refused");
        }

        [TestMethod]
        public void Marked_IsClear_WhenALaterRequiredStepNowCarriesTheStep()
        {
            var g = Guide("C", new[] { Bypass("keys", Item(9)), Step("door", Stamp("DoorOpen")), Step("boss", Stamp("Boss")) });
            var marked = WithMark(g, 0);
            Assert.AreEqual(QuestStepFlags.Marked, Flags(QuestTrackerEvaluator.Evaluate(g, marked), 0));

            var carried = QuestTrackerEvaluator.Evaluate(g, marked.Stamp("DoorOpen"));

            Assert.AreEqual(QuestStepState.Done, carried.Steps[0].State);
            Assert.AreEqual((QuestStepFlags)0, Flags(carried, 0), "it would be done without the mark");

            // an optional step is never carried, so its mark stays the only reason
            var o = Guide("O", new[] { Step("o", Stamp("O"), optional: true), Step("door", Stamp("DoorOpen")) });
            Assert.AreEqual(QuestStepFlags.Optional | QuestStepFlags.Marked, Flags(QuestTrackerEvaluator.Evaluate(o, WithMark(o, 0).Stamp("DoorOpen")), 0));
        }

        [TestMethod]
        public void NoMarkBit_IsEverSet_OnAHiddenStep()
        {
            // a required manual step is current; the optional step behind it is reachable (a manual step does not block) but hidden
            var g = Guide("H", new[] { Step("m", Manual()), Step("o", Stamp("O"), optional: true), Step("z", Stamp("Z")) },
                spoilers: QuestGuideSpoilers.HideFuture);
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts());

            Assert.AreEqual(QuestStepState.Hidden, ev.Steps[1].State);
            Assert.AreEqual(QuestStepFlags.Optional, Flags(ev, 1), "Hidden: no Markable");
            Assert.AreEqual(MarkVerdict.Hidden, QuestTrackerMarks.CanMark(g, ev, 1), "and a request for it is refused the same way");
        }

        [TestMethod]
        public void AnOptionalStepBeforeTheCurrentOne_IsMarkable_WhileTheCurrentStepIsNot()
        {
            var g = OptionalFirst();
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts());

            Assert.AreEqual(1, ev.CurrentIndex);
            Assert.AreEqual(QuestStepFlags.Optional | QuestStepFlags.Markable, Flags(ev, 0));
            Assert.AreEqual((QuestStepFlags)0, Flags(ev, 1));
            Assert.AreEqual((QuestStepFlags)0, Flags(ev, 2), "a bypassable step behind the plain current step is not reachable yet");
        }

        // ------------------------------------------------------------------ re-track

        [TestMethod]
        public void RetrackErase_DropsTheMarkRowsToo()
        {
            var g = Guide("R", new[] { Step("a", Stamp("A")), Bypass("b", Item(9)), Step("c", Stamp("C"), optional: true) }, complete: Stamp("RDone"));
            var facts = new FakeTrackerFacts().Stamp("RDone").Stamp(g.MarkStamp(1)).Stamp(g.MarkStamp(2));

            var erased = QuestTrackerDetectors.RetrackErase("v1|R", "v1|R", Catalog(g), facts);

            CollectionAssert.AreEquivalent(new[] { g.MarkStamp(1), g.MarkStamp(2) }, erased.Select(w => w.Stamp).ToArray(), "a finished guide with no detectors still drops its marks");
            Assert.IsTrue(erased.All(w => w.EraseFirst && !w.Update));
        }

        [TestMethod]
        public void RetrackErase_LeavingALatchedGuide_DropsItsMarks_ButNotForAnAllStepsGuide()
        {
            var plain = Guide("P", new[] { Step("a", Stamp("A"), optional: true) }, complete: Manual());
            var facts = new FakeTrackerFacts().Stamp(plain.MarkStamp(0));
            CollectionAssert.AreEqual(new[] { plain.MarkStamp(0) },
                QuestTrackerDetectors.RetrackErase("v1|P|done", null, Catalog(plain), facts).Select(w => w.Stamp).ToArray());

            var all = Guide("A", new[] { Bypass("a", Item(9)) }, complete: AllSteps());
            var allFacts = new FakeTrackerFacts().Stamp(all.MarkStamp(0));
            Assert.AreEqual(0, QuestTrackerDetectors.RetrackErase("v1|A|done", null, Catalog(all), allFacts).Count, "its marks are the only evidence it was finished");
        }
    }

    internal static class EvalExtensions
    {
        public static QuestStepState[] States(this QuestEvaluation ev) => ev.Steps.Select(s => s.State).ToArray();
    }
}
