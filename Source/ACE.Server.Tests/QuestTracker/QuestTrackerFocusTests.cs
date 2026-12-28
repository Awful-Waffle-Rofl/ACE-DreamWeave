using System.Collections.Generic;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// QuestTrackerFocus: the one evaluation of a wrapper step's bound guide that the pin, Nav and wire all read. The resolver is pure over the
    /// facts and the catalog; it touches no PropertyManager key (the quest_tracker_enabled kill switch is read by the callers), so no seeding is needed.
    /// </summary>
    [TestClass]
    public class QuestTrackerFocusTests
    {
        private const string BoundA = "QuestTracker:W/item:a";
        private const string BoundB = "QuestTracker:W/item:b";
        private const string BoundC = "QuestTracker:W/item:c";
        private const long Future = 2_000_000;

        private static QuestGuideStep Wrap(string id, QuestCondition done, string inner, string through)
            => new(id, "Step " + id, done, null, new ByWcidLocation(1), System.Array.Empty<QuestLocation>(), false, Guide: new QuestGuideInnerRef(inner, through));

        // The inner guide: enter (a), kill (b), hasItem (c), then talk (d), cut off after c. Gates and a cooldown the bound guide must ignore.
        private static QuestGuide Inner(bool gated = false) => Guide("Inner", new[]
        {
            Step("a", EnterDet("room")),
            Step("b", KillDet(1, 100)),
            Step("c", Item(300)),
            Step("d", TalkDet(200)),
        }, complete: Stamp("InnerDone"), sets: new Dictionary<string, IReadOnlyList<ushort>> { ["room"] = new ushort[] { 0x1234 } },
            levelMin: gated ? 50 : 1, requires: gated ? new List<QuestCondition> { Stamp("InnerGate") } : null,
            cooldownStamp: gated ? "InnerCd" : null);

        private static QuestGuide Wrapper(string resetOn = null) => Guide("W", new[]
        {
            Step("first", Stamp("WStamp")),
            Wrap("item", Item(555), "Inner", "c"),
            Step("last", Stamp("WLast")),
        }, complete: Stamp("WDone"), resetOn: resetOn);

        private static (QuestGuideCatalog Cat, QuestGuide W, QuestGuideWrap Wrap) Build(QuestGuide inner = null, QuestGuide wrapper = null)
        {
            var w = wrapper ?? Wrapper();
            var cat = QuestGuideCatalog.FromGuides(new[] { w, inner ?? Inner() });
            return (cat, w, cat.WrapAt(w, 1));
        }

        private static QuestFocus Focus(QuestGuideCatalog cat, QuestGuide w, FakeTrackerFacts facts)
            => QuestTrackerFocus.Of(QuestTrackerEvaluator.Evaluate(w, facts), cat, facts, includeEarnsStamp: false);

        private static FakeTrackerFacts AtWrapStep() => new FakeTrackerFacts().Stamp("WStamp");

        [TestMethod]
        public void NoWrap_FocusIsTheWrapperCurrentStep()
        {
            var g = Guide("Plain", new[] { Step("a", Stamp("A")), Step("b", Stamp("B")) });
            var cat = Catalog(g);
            var facts = new FakeTrackerFacts().Stamp("A");
            var tracked = QuestTrackerEvaluator.Evaluate(g, facts);

            var focus = QuestTrackerFocus.Of(tracked, cat, facts, includeEarnsStamp: false);

            Assert.AreSame(g, focus.Guide);
            Assert.AreSame(g.Steps[1], focus.Step);
            Assert.AreEqual(1, focus.Index);
            Assert.IsNull(focus.Wrap);
            Assert.IsNull(focus.Sub);
        }

        [TestMethod]
        public void WrapStepCurrent_FocusIsTheCurrentSubStep_InTheBoundGuide()
        {
            var (cat, w, wrap) = Build();
            var facts = AtWrapStep();

            var first = Focus(cat, w, facts);
            Assert.AreSame(wrap.Bound, first.Guide);
            Assert.AreEqual(0, first.Index);
            Assert.AreSame(wrap.Bound.Steps[0], first.Step);

            var focus = Focus(cat, w, facts.Stamp(BoundA));

            Assert.AreSame(wrap.Bound, focus.Guide);
            Assert.AreEqual(1, focus.Index);
            Assert.AreSame(wrap.Bound.Steps[1], focus.Step);
            Assert.AreSame(wrap, focus.Wrap);
            Assert.IsNotNull(focus.Sub);
            Assert.AreEqual(1, focus.Sub.CurrentIndex);
        }

        [TestMethod]
        public void AllSubStepsDone_ButWrapperStepNot_FocusFallsBackToTheWrapperStep()
        {
            var (cat, w, wrap) = Build();
            // The item was dropped after pickup: the has-item sub-step is done by its latch row, but the wrapper's hasItem 555 is not met.
            var facts = AtWrapStep().Stamp(BoundA).Stamp(BoundB).Stamp(BoundC);

            var tracked = QuestTrackerEvaluator.Evaluate(w, facts);
            var focus = QuestTrackerFocus.Of(tracked, cat, facts, includeEarnsStamp: false);

            Assert.AreEqual(1, tracked.CurrentIndex);
            Assert.AreEqual(-1, focus.Sub.CurrentIndex);
            Assert.IsTrue(focus.Sub.Steps.All(s => s.State == QuestStepState.Done));
            Assert.AreSame(w, focus.Guide);
            Assert.AreSame(w.Steps[1], focus.Step);
            Assert.AreEqual(1, focus.Index);
            Assert.AreSame(wrap, focus.Wrap, "Wrap and Sub stay set on the fallback");
        }

        [TestMethod]
        public void WrapperStepDone_SubStepsAreNotEvaluated()
        {
            var (cat, w, _) = Build();
            var facts = AtWrapStep().Items(555, 1);

            var tracked = QuestTrackerEvaluator.Evaluate(w, facts);
            Assert.AreEqual(2, tracked.CurrentIndex);
            facts.HasQuestCalls.Clear();

            var focus = QuestTrackerFocus.Of(tracked, cat, facts, includeEarnsStamp: false);

            Assert.IsNull(focus.Sub);
            Assert.IsNull(focus.Wrap);
            Assert.AreSame(w, focus.Guide);
            Assert.AreEqual(2, focus.Index);
            Assert.AreEqual(0, facts.HasQuestCalls.Count, "no row was read at all");
        }

        [TestMethod]
        public void InnerHistory_DoesNotCount_UnderTheWrapper()
        {
            var inner = Inner();
            var (cat, w, wrap) = Build(inner);
            var facts = AtWrapStep().Stamp("QuestTracker:Inner:enter").Stamp("QuestTracker:Inner");

            foreach (var row in inner.DetectorStamps.Concat(inner.LatchStamps).Concat(inner.MarkStamps).Append(inner.CompletionStamp).Append("InnerDone"))
                facts.Stamp(row);

            Assert.IsTrue(QuestTrackerEvaluator.Evaluate(inner, facts).Complete, "control: the inner guide itself reads complete from that history");

            var focus = Focus(cat, w, facts);

            Assert.AreSame(wrap, focus.Wrap);
            Assert.IsTrue(focus.Sub.Steps.All(s => s.State != QuestStepState.Done));
            Assert.AreEqual(0, focus.Sub.CurrentIndex);
            Assert.AreEqual(0, focus.Index);
            Assert.IsFalse(focus.Sub.Complete);
        }

        [TestMethod]
        public void InnerCooldownAndGates_AreIgnored()
        {
            var inner = Inner(gated: true);
            var (cat, w, wrap) = Build(inner);
            var facts = AtWrapStep().Stamp("InnerCd").WorldQuest("InnerCd", Future);
            facts.Level = 10;

            // Control: the inner guide on its own is under cooldown.
            Assert.IsTrue(QuestTrackerEvaluator.Evaluate(inner, facts).Cooldown, "the inner cooldown is in the future");

            var focus = Focus(cat, w, facts);

            Assert.IsFalse(focus.Sub.Cooldown);
            Assert.AreEqual(0u, focus.Sub.AvailableAtUnix);
            Assert.AreEqual(0, focus.Sub.CurrentIndex);
            Assert.AreSame(wrap.Bound, focus.Guide);
            Assert.AreEqual(0, focus.Index);
        }

        [TestMethod]
        public void RunStart_IsTheWrappersResetOn()
        {
            var (cat, w, _) = Build(wrapper: Wrapper(resetOn: "R"));

            // R was last solved at 500; the bound row a was solved at 400 (an earlier run): not counted.
            var stale = AtWrapStep().Stamp("R", last: 500).Stamp(BoundA, last: 400);
            Assert.AreEqual(0, Focus(cat, w, stale).Index, "a row from before the wrapper's reset does not count");

            // The same row solved at 600 is in this run.
            var fresh = AtWrapStep().Stamp("R", last: 500).Stamp(BoundA, last: 600);
            Assert.AreEqual(1, Focus(cat, w, fresh).Index, "a row from after the reset counts");
        }

        [TestMethod]
        public void InnerStepsAfterThrough_AreNeverShown()
        {
            var (cat, w, wrap) = Build();
            var focus = Focus(cat, w, AtWrapStep());

            Assert.AreEqual(wrap.ThroughIndex + 1, focus.Sub.Steps.Count);
            Assert.AreEqual(3, focus.Sub.Steps.Count);
            Assert.IsFalse(focus.Sub.Steps.Any(s => s.Text.Contains("Step d")));
            Assert.AreEqual(3, focus.Sub.Guide.Steps.Count);
        }

        [TestMethod]
        public void WrapperCompletion_NeverComesFromTheInnerGuide()
        {
            var inner = Inner();
            var (cat, w, wrap) = Build(inner);
            var facts = AtWrapStep().Stamp("InnerDone").Stamp(inner.CompletionStamp);

            // Every sub-step's own row (not the bound guide's completion row, which nothing in the tracker writes), and the inner guide's.
            for (var i = 0; i < wrap.Bound.Steps.Count; i++)
                facts.Stamp(wrap.Bound.DetectorStamp(i));

            foreach (var row in inner.DetectorStamps)
                facts.Stamp(row);

            var tracked = QuestTrackerEvaluator.Evaluate(w, facts);
            var focus = QuestTrackerFocus.Of(tracked, cat, facts, includeEarnsStamp: false);

            Assert.IsFalse(tracked.Complete);
            Assert.AreEqual(1, tracked.CurrentIndex, "the wrapper step (hasItem 555) is not met, so it is still the current step");
            Assert.AreEqual(QuestStepState.Current, tracked.Steps[1].State);
            Assert.IsFalse(focus.Sub.Complete);
            Assert.AreEqual(-1, focus.Sub.CurrentIndex);
            Assert.AreSame(w, focus.Guide, "every sub-step is done, so the focus falls back to the wrapper step");
            Assert.AreEqual(1, focus.Index);
        }
    }
}
