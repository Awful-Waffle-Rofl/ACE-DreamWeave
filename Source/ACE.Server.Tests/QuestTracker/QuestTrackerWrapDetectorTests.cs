using System.Collections.Generic;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// QuestTrackerDetectors.PlanTracked and the re-track erase over a wrapped guide step: kills, places, talks, hand-ins and latches on the
    /// sub-steps of the wrapper's current step are recorded under the BOUND guide's rows (QuestTracker:W/item:*), never under the inner
    /// guide's own. Pure over the facts and the catalog: no PropertyManager key is read, so no seeding is needed.
    /// </summary>
    [TestClass]
    public class QuestTrackerWrapDetectorTests
    {
        private const ushort Room = 0x1234;
        private const int InnerRealm = 3;

        private static string Row(string step) => "QuestTracker:W/item:" + step;

        private static QuestGuideStep Wrap(string id, QuestCondition done, string inner, string through)
            => new(id, "Step " + id, done, null, new ByWcidLocation(1), System.Array.Empty<QuestLocation>(), false, Guide: new QuestGuideInnerRef(inner, through));

        // The inner guide: a bypassable key (hasItem), then enter, kill, talk, hand in; cut off after the hand-in. "warden" past the cut-off must never be written.
        private static QuestGuide Inner(bool optionalSteps = false)
        {
            QuestGuideStep S(string id, QuestCondition c) => optionalSteps ? Step(id, c, optional: true) : Step(id, c);

            return Guide("Inner", new[]
            {
                optionalSteps ? Step("key", Item(300), optional: true) : Bypass("key", Item(300)),
                S("enter", EnterDet("room")),
                S("ogre", KillDet(1, 100)),
                S("talk", TalkDet(200)),
                S("hand", HandInDet(new[] { 400 }, new[] { 200 })),
                S("warden", KillDet(1, 100)),
            }, complete: Stamp("InnerDone"), sets: new Dictionary<string, IReadOnlyList<ushort>> { ["room"] = new[] { Room } }, realm: InnerRealm);
        }

        private static QuestGuide Wrapper() => Guide("W", new[]
        {
            Step("first", Stamp("WStamp")),
            Wrap("item", Item(555), "Inner", "hand"),
            Step("last", Stamp("WLast")),
        }, complete: Stamp("WDone"));

        private static (QuestGuideCatalog Cat, QuestGuide W) Build(QuestGuide inner = null)
        {
            var w = Wrapper();
            var cat = QuestGuideCatalog.FromGuides(new[] { w, inner ?? Inner() });
            return (cat, w);
        }

        private static FakeTrackerFacts AtWrapStep() => new FakeTrackerFacts().Stamp("WStamp");

        private static string[] Stamps(IReadOnlyList<DetectorWrite> writes) => writes.Select(x => x.Stamp).ToArray();

        // ------------------------------------------------------------------ sub-step writes

        [TestMethod]
        public void Kill_OfAnInnerKillStep_WritesTheBoundRow_WhileTheWrapStepIsReachable()
        {
            var (cat, w) = Build();
            var facts = AtWrapStep().Stamp(Row("enter"));

            var plan = QuestTrackerDetectors.PlanTracked(w, cat, facts, false, new DetectorTrigger.Kill(100));

            CollectionAssert.AreEqual(new[] { "QuestTracker:W/item:ogre" }, Stamps(plan));
            Assert.IsFalse(plan[0].EraseFirst);
            Assert.IsTrue(plan[0].Update);
        }

        [TestMethod]
        public void Kill_BeforeTheWrapStepIsReachable_WritesNothing()
        {
            var (cat, w) = Build();

            // "first" is not done, so the wrapper step is not reachable (control: the same kill earns a write once it is).
            Assert.AreEqual(0, QuestTrackerDetectors.PlanTracked(w, cat, new FakeTrackerFacts().Stamp(Row("enter")), false, new DetectorTrigger.Kill(100)).Count);
            Assert.AreEqual(1, QuestTrackerDetectors.PlanTracked(w, cat, AtWrapStep().Stamp(Row("enter")), false, new DetectorTrigger.Kill(100)).Count);

            // Past the wrapper step (its own condition holds) it is done, so no longer reachable either.
            Assert.AreEqual(0, QuestTrackerDetectors.PlanTracked(w, cat, AtWrapStep().Items(555, 1).Stamp(Row("enter")), false, new DetectorTrigger.Kill(100)).Count);
        }

        [TestMethod]
        public void Kill_WritesNeverTheInnerGuidesOwnRow()
        {
            // Every inner step optional so that every trigger reaches its step at once: the plan for each trigger is then non-empty (positive control).
            var (cat, w) = Build(Inner(optionalSteps: true));
            var facts = AtWrapStep().Items(300, 1);

            var triggers = new DetectorTrigger[]
            {
                new DetectorTrigger.Kill(100),
                new DetectorTrigger.Enter(Room, InnerRealm),
                new DetectorTrigger.Talk(200, InnerRealm),
                new DetectorTrigger.HandIn(400, 200),
                new DetectorTrigger.Observe(),
            };

            foreach (var t in triggers)
            {
                var plan = QuestTrackerDetectors.PlanTracked(w, cat, facts, false, t);

                Assert.IsTrue(plan.Any(x => x.Stamp.StartsWith("QuestTracker:W/item:")), "control: " + t + " writes a bound row: " + string.Join(",", Stamps(plan)));
                Assert.IsTrue(plan.All(x => x.Stamp.StartsWith("QuestTracker:W/item:") || x.Stamp.StartsWith("QuestTracker:W:")), t + " writes only the wrapper's or the bound rows: " + string.Join(",", Stamps(plan)));
                Assert.IsFalse(plan.Any(x => x.Stamp.StartsWith("QuestTracker:Inner:")), t + " never writes the inner guide's own row");
            }

            // And never a step past the cut-off.
            Assert.IsFalse(QuestTrackerDetectors.PlanTracked(w, cat, facts, false, new DetectorTrigger.Kill(100)).Any(x => x.Stamp.EndsWith(":warden")));
        }

        [TestMethod]
        public void Observe_LatchesAnInnerHasItemStep_IntoTheBoundRow()
        {
            var (cat, w) = Build();
            var facts = AtWrapStep().Items(300, 1);

            var plan = QuestTrackerDetectors.PlanTracked(w, cat, facts, false, new DetectorTrigger.Observe());

            // The wrapper's own latch ("first", held in this run) is planned too, and first; the sub-step latch follows.
            CollectionAssert.AreEqual(new[] { "QuestTracker:W:first", "QuestTracker:W/item:key" }, Stamps(plan));
            Assert.IsFalse(plan[1].EraseFirst);

            // Before the wrap step is reachable the key is not latched.
            Assert.AreEqual(0, QuestTrackerDetectors.PlanTracked(w, cat, new FakeTrackerFacts().Items(300, 1), false, new DetectorTrigger.Observe()).Count);
        }

        [TestMethod]
        public void Enter_InTheInnerSetsLandblock_WritesTheBoundEnterRow_InTheInnerRealm()
        {
            var (cat, w) = Build();
            var facts = AtWrapStep();

            var plan = QuestTrackerDetectors.PlanTracked(w, cat, facts, false, new DetectorTrigger.Enter(Room, InnerRealm));

            CollectionAssert.AreEqual(new[] { "QuestTracker:W/item:enter" }, Stamps(plan));

            // The wrapper's realm (0) is not the inner guide's: the same landblock in the wrong realm writes nothing.
            Assert.AreEqual(0, QuestTrackerDetectors.PlanTracked(w, cat, facts, false, new DetectorTrigger.Enter(Room, 0)).Count);
        }

        [TestMethod]
        public void Latched_Wrapper_WritesNothingForSubSteps()
        {
            var (cat, w) = Build();
            var facts = AtWrapStep().Stamp(Row("enter"));

            Assert.AreEqual(1, QuestTrackerDetectors.PlanTracked(w, cat, facts, false, new DetectorTrigger.Kill(100)).Count, "control");
            Assert.AreEqual(0, QuestTrackerDetectors.PlanTracked(w, cat, facts, true, new DetectorTrigger.Kill(100)).Count);
            Assert.IsTrue(QuestTrackerDetectors.PlanTracked(w, cat, AtWrapStep().Items(300, 1), false, new DetectorTrigger.Observe()).Any(x => x.Stamp == Row("key")), "control");
            Assert.AreEqual(0, QuestTrackerDetectors.PlanTracked(w, cat, AtWrapStep().Items(300, 1), true, new DetectorTrigger.Observe()).Count);
        }

        [TestMethod]
        public void AWrapperThatIsComplete_WritesNothingForSubSteps()
        {
            var (cat, w) = Build();

            Assert.AreEqual(0, QuestTrackerDetectors.PlanTracked(w, cat, AtWrapStep().Stamp(Row("enter")).Stamp("WDone"), false, new DetectorTrigger.Kill(100)).Count);
        }

        [TestMethod]
        public void AGuideWithNoWrap_PlansExactlyAsPlanDoes_WithNoExtraRead()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")), Step("k", KillDet(1, 100)) });
            var cat = Catalog(g);
            var plain = new FakeTrackerFacts().Stamp("A");
            var tracked = new FakeTrackerFacts().Stamp("A");

            var expect = QuestTrackerDetectors.Plan(g, plain, false, new DetectorTrigger.Kill(100));
            var got = QuestTrackerDetectors.PlanTracked(g, cat, tracked, false, new DetectorTrigger.Kill(100));

            CollectionAssert.AreEqual(Stamps(expect), Stamps(got));
            CollectionAssert.AreEqual(plain.HasQuestCalls, tracked.HasQuestCalls, "no wrapper evaluation is paid when there is no wrap");
        }

        [TestMethod]
        public void TheWrappersOwnWrites_ComeBeforeTheSubStepWrites()
        {
            // The wrapper itself has an optional kill step before the wrap step, for the same wcid.
            var w = Guide("W", new[]
            {
                Step("first", Stamp("WStamp")),
                Step("own", KillDet(1, 100), optional: true),
                Wrap("item", Item(555), "Inner", "hand"),
            }, complete: Stamp("WDone"));
            var cat = QuestGuideCatalog.FromGuides(new[] { w, Inner() });
            var facts = AtWrapStep().Stamp(Row("enter"));

            var plan = QuestTrackerDetectors.PlanTracked(w, cat, facts, false, new DetectorTrigger.Kill(100));

            CollectionAssert.AreEqual(new[] { "QuestTracker:W:own", "QuestTracker:W/item:ogre" }, Stamps(plan));
        }

        // ------------------------------------------------------------------ re-track

        private static string[] AllBoundRows(QuestGuideWrap wrap)
            => wrap.Bound.DetectorStamps.Concat(wrap.Bound.LatchStamps).Concat(wrap.Bound.MarkStamps).Distinct().OrderBy(s => s).ToArray();

        private static string[] ErasedBy(string oldPrimary, string newPrimary, QuestGuideCatalog cat, FakeTrackerFacts facts)
        {
            var writes = QuestTrackerDetectors.RetrackErase(oldPrimary, newPrimary, cat, facts);

            Assert.IsTrue(writes.All(x => x.EraseFirst && !x.Update), "a re-track only erases");
            return writes.Select(x => x.Stamp).OrderBy(s => s).ToArray();
        }

        [TestMethod]
        public void RetrackErase_OfACompletedWrapper_ErasesItsBoundRowsToo()
        {
            var (cat, w) = Build();
            var wrap = cat.WrapAt(w, 1);
            var facts = new FakeTrackerFacts().Stamp("WDone").Stamp("QuestTracker:W:last");

            foreach (var row in AllBoundRows(wrap))
                facts.Stamp(row);

            Assert.IsTrue(AllBoundRows(wrap).Length >= 6, "control: the bound guide has detector, latch and mark rows");
            Assert.IsTrue(AllBoundRows(wrap).All(r => r.StartsWith("QuestTracker:W/item:")));

            var erased = ErasedBy(null, "v1|W", cat, facts);

            foreach (var row in AllBoundRows(wrap))
                CollectionAssert.Contains(erased, row);

            Assert.IsFalse(erased.Any(r => r.StartsWith("QuestTracker:Inner:")), "the inner guide's own rows are never listed");
            Assert.IsFalse(erased.Contains(wrap.Bound.CompletionStamp), "the bound completion row is never written, so never listed");
        }

        [TestMethod]
        public void RetrackErase_CountsTheBoundRowsInTheGuard_ForAWrapperWithNoRowsOfItsOwn()
        {
            // Manual steps own no detector, latch or mark rows, so only the bound guide's rows can open the rule-2 guard.
            var w = Guide("W", new[]
            {
                Step("first", Manual()),
                Wrap("item", Manual(), "Inner", "hand"),
            }, complete: Stamp("WDone"));
            var cat = QuestGuideCatalog.FromGuides(new[] { w, Inner() });
            var facts = new FakeTrackerFacts().Stamp("WDone").Stamp(Row("ogre")).Stamp(Row("key" + QuestGuide.MarkSuffix));

            Assert.AreEqual(0, w.DetectorStamps.Count + w.LatchStamps.Count + w.MarkStamps.Count, "control: the wrapper has no rows of its own");
            Assert.IsNotNull(cat.WrapAt(w, 1));
            Assert.IsTrue(cat.WrapAt(w, 1).Bound.MarkStamps.Contains(Row("key" + QuestGuide.MarkSuffix)), "control: the key's mark row is the bound guide's");

            CollectionAssert.AreEqual(new[] { Row("key" + QuestGuide.MarkSuffix), Row("ogre") }.OrderBy(s => s).ToArray(), ErasedBy(null, "v1|W", cat, facts));
        }

        [TestMethod]
        public void RetrackErase_OfAnUnfinishedWrapper_ErasesNothing()
        {
            var (cat, _) = Build();
            var facts = AtWrapStep().Stamp(Row("enter"));

            Assert.AreEqual(0, ErasedBy(null, "v1|W", cat, facts).Length);
        }

        [TestMethod]
        public void LeavingAFinishedWrapper_ErasesItsBoundRows()
        {
            var w = Wrapper();
            var other = Guide("Other", new[] { Step("x", Stamp("X")) });
            var cat = QuestGuideCatalog.FromGuides(new[] { w, Inner(), other });
            var facts = new FakeTrackerFacts().Stamp("WDone").Stamp(w.CompletionStamp).Stamp(Row("ogre"));

            CollectionAssert.AreEqual(new[] { Row("ogre") }, ErasedBy("v1|W|done", "v1|Other", cat, facts), "the completion row stays: it is what keeps the wrapper reading Complete");
        }

        // ------------------------------------------------------------------ the inner guide alone

        [TestMethod]
        public void TrackingTheInnerGuideAlone_AfterAWrapperRun_StartsClean()
        {
            var inner = Inner();
            var (cat, w) = Build(inner);
            var wrap = cat.WrapAt(w, 1);
            var facts = AtWrapStep();

            foreach (var row in AllBoundRows(wrap))
                facts.Stamp(row);

            // Control: the wrapper run is real, so the bound guide reads it.
            Assert.IsTrue(QuestTrackerEvaluator.Evaluate(wrap.Bound, facts).Steps.Any(s => s.State == QuestStepState.Done));

            var ev = QuestTrackerEvaluator.Evaluate(inner, facts);

            Assert.IsFalse(ev.Steps.Any(s => s.State == QuestStepState.Done), "no inner step is done from the wrapper's rows");
            Assert.IsFalse(ev.Complete);
            Assert.IsTrue(AllBoundRows(wrap).All(r => !inner.DetectorStamps.Contains(r) && !inner.LatchStamps.Contains(r) && !inner.MarkStamps.Contains(r)));
        }
    }
}
