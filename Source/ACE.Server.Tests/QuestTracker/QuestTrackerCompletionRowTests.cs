using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The per-guide completion row <c>QuestTracker:&lt;guideId&gt;</c>: the evaluator reads it, the pure planners (CompletionWrites,
    /// RetrackErase) decide when it is written and erased. It is what keeps a finished guide reading Complete after it stops being the primary.
    /// </summary>
    [TestClass]
    public class QuestTrackerCompletionRowTests
    {
        private const string Row = "QuestTracker:G";

        /// <summary>A guide whose complete stamp a retail hand-in erases (Done), with a latchable step (a) and a detector step (b).</summary>
        private static QuestGuide G(string resetOn = null)
            => Guide("G", new[] { Step("a", Stamp("A")), Step("b", HandInDet(new[] { 7 }, new[] { 8 })) }, complete: Stamp("GDone"), resetOn: resetOn);

        private static QuestGuideCatalog Cat(params QuestGuide[] extra) => Catalog(new[] { G() }.Concat(extra).ToArray());

        // ---------------------------------------------------------------- the evaluator

        [TestMethod]
        public void TheRow_MakesTheGuideComplete_WithoutThePrimaryLatch()
        {
            var g = G();

            Assert.IsFalse(QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts()).Complete, "no row: as before");

            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp(Row));

            Assert.IsTrue(ev.Complete, "the retail stamp is gone, the row says it was finished");
            Assert.IsTrue(ev.Started);
            Assert.IsTrue(ev.Steps.All(s => s.State == QuestStepState.Done), "a complete guide shows every step done");
            Assert.AreEqual(-1, ev.CurrentIndex);
        }

        [TestMethod]
        public void ARowFromBeforeTheRunStart_DoesNotCount()
        {
            var g = G(resetOn: "Reset");
            var f = new FakeTrackerFacts().Stamp("Reset", 1, 2000).Stamp(Row, 1, 1000);

            Assert.IsFalse(QuestTrackerEvaluator.Evaluate(g, f).Complete, "the row predates the repeat run");

            f.Stamp(Row, 1, 2000);
            Assert.IsTrue(QuestTrackerEvaluator.Evaluate(g, f).Complete, "a row at the run start counts");
        }

        [TestMethod]
        public void TheRow_IsNotAStepRow_AndNotInTheReferencedStamps()
        {
            var g = G();

            Assert.AreEqual(Row, g.CompletionStamp);
            Assert.IsFalse(g.DetectorStamps.Contains(Row));
            Assert.IsFalse(g.LatchStamps.Contains(Row));
            Assert.IsFalse(g.MarkStamps.Contains(Row));
            Assert.IsFalse(g.ReferencedStamps.Contains(Row), "the CI lint checks that set against the quest registry");
            Assert.IsFalse(g.WatchesStamp(Row));
        }

        // ---------------------------------------------------------------- CompletionWrites

        [TestMethod]
        public void TheLatchTransition_WritesTheRow()
        {
            var w = QuestTrackerDetectors.CompletionWrites("v1|G", "v1|G|done", Cat(), new FakeTrackerFacts());

            CollectionAssert.AreEqual(new[] { new DetectorWrite(Row, false) }, w.ToArray());
        }

        [TestMethod]
        public void TheLatchTransition_WithAHeldRow_ErasesItFirst_SoItsTimeIsFresh()
        {
            var w = QuestTrackerDetectors.CompletionWrites("v1|G", "v1|G|done", Cat(), new FakeTrackerFacts().Stamp(Row));

            CollectionAssert.AreEqual(new[] { new DetectorWrite(Row, true) }, w.ToArray());
        }

        [TestMethod]
        public void ReplacingALatchedGuide_WritesTheRowOnlyWhenAbsent()
        {
            var absent = new FakeTrackerFacts();
            var held = new FakeTrackerFacts().Stamp(Row);

            foreach (var next in new[] { null, "v1|Other", "v1|Other|done", "garbage" })
            {
                CollectionAssert.AreEqual(new[] { new DetectorWrite(Row, false) }, QuestTrackerDetectors.CompletionWrites("v1|G|done", next, Cat(), absent).ToArray(), $"replaced by {next ?? "null"}, row absent");
                Assert.AreEqual(0, QuestTrackerDetectors.CompletionWrites("v1|G|done", next, Cat(), held).Count, $"replaced by {next ?? "null"}, row held");
            }
        }

        [TestMethod]
        public void ALatchedGuide_WithAStaleRow_GetsAFreshOne()
        {
            var g = G(resetOn: "Reset");
            var f = new FakeTrackerFacts().Stamp("Reset", 1, 2000).Stamp(Row, 1, 1000);

            CollectionAssert.AreEqual(new[] { new DetectorWrite(Row, true) }, QuestTrackerDetectors.CompletionWrites("v1|G|done", null, Catalog(g), f).ToArray());
        }

        [TestMethod]
        public void NoRowIsWritten_ForAnythingElse()
        {
            var f = new FakeTrackerFacts();

            Assert.AreEqual(0, QuestTrackerDetectors.CompletionWrites("v1|G", null, Cat(), f).Count, "an unfinished guide is untracked");
            Assert.AreEqual(0, QuestTrackerDetectors.CompletionWrites("v1|G", "v1|Other", Cat(), f).Count, "an unfinished guide is replaced");
            Assert.AreEqual(0, QuestTrackerDetectors.CompletionWrites("v1|G|done", "v1|G|done", Cat(), f).Count, "the same latch");
            Assert.AreEqual(0, QuestTrackerDetectors.CompletionWrites("v1|G|done", "v1|G", Cat(), f).Count, "a re-track: RetrackErase starts a clean run");
            Assert.AreEqual(0, QuestTrackerDetectors.CompletionWrites(null, "v1|G|done", Cat(), f).Count, "no old primary");
            Assert.AreEqual(0, QuestTrackerDetectors.CompletionWrites("v1|Missing|done", null, Cat(), f).Count, "a guide the catalog no longer holds");
            Assert.AreEqual(0, QuestTrackerDetectors.CompletionWrites("garbage", null, Cat(), f).Count);
            Assert.AreEqual(0, QuestTrackerDetectors.CompletionWrites("v1|G|done", null, null, f).Count);
            Assert.AreEqual(0, QuestTrackerDetectors.CompletionWrites("v1|G|done", null, Cat(), null).Count);
        }

        // ---------------------------------------------------------------- RetrackErase

        [TestMethod]
        public void LeavingAFinishedGuide_ErasesItsStepRows_ButKeepsTheCompletionRow()
        {
            var f = new FakeTrackerFacts().Stamp("QuestTracker:G:a").Stamp("QuestTracker:G:b").Stamp(Row);

            var rows = QuestTrackerDetectors.RetrackErase("v1|G|done", null, Cat(), f);

            CollectionAssert.AreEquivalent(new[] { "QuestTracker:G:a", "QuestTracker:G:b" }, rows.Select(r => r.Stamp).ToArray());
            Assert.IsFalse(rows.Any(r => r.Stamp == Row), "rule 1 must not erase the completion row");

            var replaced = QuestTrackerDetectors.RetrackErase("v1|G|done", "v1|Other", Cat(), f);
            Assert.IsFalse(replaced.Any(r => r.Stamp == Row), "nor when the guide is replaced by another");
        }

        [TestMethod]
        public void ReTrackingAFinishedGuide_ErasesTheCompletionRowToo_SoTheRunStartsClean()
        {
            var f = new FakeTrackerFacts().Stamp("QuestTracker:G:a").Stamp(Row);

            var rows = QuestTrackerDetectors.RetrackErase("v1|Other", "v1|G", Cat(), f);

            CollectionAssert.AreEquivalent(new[] { "QuestTracker:G:a", Row }, rows.Select(r => r.Stamp).ToArray());
            Assert.IsTrue(rows.All(r => r.EraseFirst && !r.Update), "erase only");

            // the same guide, latched then tracked again: rule 1 and rule 2 both name the step row once, and the completion row goes
            var again = QuestTrackerDetectors.RetrackErase("v1|G|done", "v1|G", Cat(), f);
            CollectionAssert.AreEquivalent(new[] { "QuestTracker:G:a", Row }, again.Select(r => r.Stamp).ToArray());
        }

        [TestMethod]
        public void ReTracking_ACompleteGuideThatHoldsOnlyTheRow_StillErasesIt()
        {
            // no detector, latch or mark rows at all: only stamps. Before the completion row, nothing here was ever erased.
            var plain = Guide("P", new[] { Step("only", Manual()) }, complete: Manual());
            var f = new FakeTrackerFacts().Stamp("QuestTracker:P");

            var rows = QuestTrackerDetectors.RetrackErase(null, "v1|P", Catalog(plain), f);

            CollectionAssert.AreEqual(new[] { "QuestTracker:P" }, rows.Select(r => r.Stamp).ToArray());
        }

        [TestMethod]
        public void ReTracking_AnUnfinishedGuide_ErasesNothing()
        {
            Assert.AreEqual(0, QuestTrackerDetectors.RetrackErase(null, "v1|G", Cat(), new FakeTrackerFacts().Stamp("QuestTracker:G:a")).Count);
        }
    }
}
