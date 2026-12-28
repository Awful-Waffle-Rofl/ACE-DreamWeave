using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.Tests.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Wrapped guide steps: the tracker feed's quest pin and the Nav target follow the focus (the current sub-step of a wrapped step) instead of
    /// the wrapper step. Pure fixtures: FeedRig and FakePlacements from TrackerKit, no PropertyManager key beyond the defaults the feed tests load.
    /// </summary>
    [TestClass]
    public class QuestTrackerWrapPinTests
    {
        private const string BoundA = "QuestTracker:W/item:a";

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private static AbsoluteLocation At(uint cell, double x = 10, double y = 20, double z = 0) => new(cell, x, y, z, null);

        // The inner guide's sets: "dungeon" (the first sub-step) and "keep" (the second). Landblocks the player can be in or cross to.
        private static Dictionary<string, IReadOnlyList<ushort>> InnerSets() => new()
        {
            ["dungeon"] = new ushort[] { Fx.Shoushi },
            ["keep"] = new ushort[] { Fx.Holtburg },
        };

        // Enter (a) then kill (b); both with a pin relative to an INNER set the wrapper does not declare.
        private static QuestGuide Inner() => Guide("Inner", new[]
        {
            Step("a", EnterDet("dungeon"), pin: new RelativeLocation("dungeon", 0x0021, 1, 2, 3)),
            Step("b", KillDet(1, 100), pin: new RelativeLocation("keep", 0x0021, 4, 5, 6)),
            Step("c", TalkDet(200)),
        }, sets: InnerSets());

        private static QuestGuideStep WrapStep(QuestLocation pin) =>
            new("item", "Step item", Item(555), null, pin, Array.Empty<QuestLocation>(), false, Guide: new QuestGuideInnerRef("Inner", "b"));

        private static QuestGuide Wrapper(QuestLocation wrapperPin = null) => Guide("W", new[]
        {
            Step("first", Stamp("WStamp")),
            WrapStep(wrapperPin ?? At(Fx.OutCell(Fx.Shoushi), 7, 8)),
            Step("last", Stamp("WLast")),
        });

        private static FeedRig Rig(QuestGuide w = null, Position where = null, uint? version = null)
        {
            w ??= Wrapper();
            var rig = new FeedRig(where) { Catalog = QuestGuideCatalog.FromGuides(new[] { w, Inner() }), Primary = "v1|W" };
            rig.Facts.Stamp("WStamp");

            if (version != null)
                rig.Feed.SetClientVersion(version.Value);

            return rig;
        }

        /// <summary>The last Tracker update (kind 0): a resubscribed session also gets catalog and stamp messages after it.</summary>
        private static Decoded Tracker(FeedRig rig) => Decoded.Parse(rig.Sent.Last(b => b[4] == 0));

        [TestMethod]
        public void Feed_PinFollowsTheCurrentSubStep_ResolvedAgainstTheInnerSets()
        {
            var rig = Rig();
            rig.Tick();

            Assert.AreEqual(1, Tracker(rig).Current, "control: the tracked guide's current step is the wrapper step");
            Assert.AreEqual(1, rig.Feed.PinResolveCount);
            Assert.AreEqual(Fx.Shoushi, (ushort)(Tracker(rig).PinCell >> 16), "the relative pin of sub-step a is placed in the inner set 'dungeon'");
            Assert.AreEqual(1f, Tracker(rig).PinX, "sub-step a's pin (x = 1), not the wrapper step's own (x = 7)");
        }

        [TestMethod]
        public void Feed_PinMovesWhenTheSubStepAdvances()
        {
            var rig = Rig();
            rig.Tick();
            Assert.AreEqual(1, rig.Feed.PinResolveCount);
            var before = Tracker(rig).PinCell;
            Assert.AreEqual(Fx.Shoushi, (ushort)(before >> 16));

            // The bound enter row is written (sub-step a done): the real stamp hook reaches the feed through the bound guide's rows.
            rig.Facts.Stamp(BoundA);
            Assert.IsTrue(rig.Feed.OnQuestChanged(BoundA), "the feed's stamp hook watches the bound guide's rows");
            rig.Tick(QuestTrackerFeed.CoalesceMs);

            Assert.AreEqual(1, Tracker(rig).Current, "the wrapper step is still the current step");
            Assert.AreEqual(2, rig.Feed.PinResolveCount, "the sub-step changed, so the pin is resolved once more");
            Assert.AreNotEqual(before, Tracker(rig).PinCell, "the pin cell changed");
            Assert.AreEqual(Fx.Holtburg, (ushort)(Tracker(rig).PinCell >> 16), "now in the inner set 'keep'");
        }

        [TestMethod]
        public void Feed_V5Session_GetsTheSubStepPinToo()
        {
            var rig = Rig(version: QuestTrackerWire.V5);
            rig.Tick();

            Assert.AreEqual(QuestTrackerWire.V5, rig.Feed.WireVersion);
            Assert.AreEqual(Fx.Shoushi, (ushort)(Tracker(rig).PinCell >> 16), "D6: every version's pin follows the current sub-step");
            Assert.AreEqual(1f, Tracker(rig).PinX, "sub-step a's relative pin (x = 1), not the wrapper step's (x = 7)");
        }

        [TestMethod]
        public void Feed_V1Session_GetsTheSubStepPinToo()
        {
            var rig = Rig(version: 1);
            rig.Tick();

            Assert.AreEqual(1u, rig.Feed.WireVersion);
            Assert.AreEqual(Fx.Shoushi, (ushort)(Tracker(rig).PinCell >> 16));
            Assert.AreEqual(1f, Tracker(rig).PinX, "sub-step a's relative pin (x = 1), not the wrapper step's (x = 7)");
        }

        [TestMethod]
        public void Feed_NoCurrentSubStep_UsesTheWrapperStepFallbackPin()
        {
            var rig = Rig();
            // Every sub-step is done by its bound row, but the wrapper's has-item 555 is not met: no current sub-step.
            rig.Facts.Stamp(BoundA).Stamp("QuestTracker:W/item:b");
            rig.Tick();

            Assert.AreEqual(1, Tracker(rig).Current);
            Assert.AreEqual(Fx.Shoushi, (ushort)(Tracker(rig).PinCell >> 16));
            Assert.AreEqual(7f, Tracker(rig).PinX, "the wrapper step's own pin (the only place with x = 7)");
        }

        [TestMethod]
        public void Feed_PlainGuide_PinIsUnchanged()
        {
            var g = Guide("Plain", new[] { Step("a", Stamp("A"), pin: At(Fx.OutCell(Fx.Shoushi), 7, 8)) });
            var rig = new FeedRig { Catalog = Catalog(g), Primary = "v1|Plain" };
            rig.Tick();

            Assert.AreEqual(1, rig.Feed.PinResolveCount);
            Assert.AreEqual(7f, Tracker(rig).PinX);
        }

        // ------------------------------------------------------------------ Nav

        private static QuestGuide NavInner() => Guide("Inner", new[]
        {
            Step("a", EnterDet("dungeon"), pin: At(Fx.OutCell(Fx.Shoushi), 11, 12)),
            Step("b", KillDet(1, 100), pin: At(Fx.OutCell(Fx.Holtburg), 21, 22)),
            Step("c", TalkDet(200)),
        }, sets: InnerSets());

        private static QuestPinPlanner NavPlanner() => new QuestPinPlanner(new QuestPinResolver(() => null), Fx.IsDungeon);

        [TestMethod]
        public void NavTargets_ForQuest_TargetsTheCurrentSubStep_KeyNamesTheBoundGuideAndSubIndex()
        {
            var w = Wrapper();
            var cat = QuestGuideCatalog.FromGuides(new[] { w, NavInner() });
            var facts = new FakeTrackerFacts().Stamp("WStamp");
            var here = Fx.Pos(Fx.OutCell(Fx.Holtburg));

            var first = NavTargets.ForQuest(w, false, facts, here, NavPlanner(), cat);
            Assert.AreEqual(NavLookupState.Found, first.State);
            Assert.AreEqual((uint)Fx.Shoushi, first.Target.Position.Cell >> 16);
            Assert.AreEqual(11f, first.Target.Position.PositionX, "sub-step a's pin (x = 11), not the wrapper step's (x = 7)");
            StringAssert.Contains(first.Target.Label, "Step a", "the sub-step's label");

            facts.Stamp(BoundA);
            var second = NavTargets.ForQuest(w, false, facts, here, NavPlanner(), cat);
            Assert.AreEqual(21f, second.Target.Position.PositionX, "advancing the sub-step points the next request at the next pin");
        }

        [TestMethod]
        public void NavTargets_ForQuest_NoCurrentSubStep_FallsBackToTheWrapperStep()
        {
            var w = Wrapper();
            var cat = QuestGuideCatalog.FromGuides(new[] { w, NavInner() });
            var facts = new FakeTrackerFacts().Stamp("WStamp").Stamp(BoundA).Stamp("QuestTracker:W/item:b");

            var t = NavTargets.ForQuest(w, false, facts, Fx.Pos(Fx.OutCell(Fx.Holtburg)), NavPlanner(), cat);

            Assert.AreEqual(NavLookupState.Found, t.State);
            Assert.AreEqual(7f, t.Target.Position.PositionX);
        }

        [TestMethod]
        public void NavTargets_ForQuest_PlainGuide_PointsAtItsStepsPin()
        {
            var g = Guide("Plain", new[] { Step("a", Stamp("A"), pin: At(Fx.OutCell(Fx.Shoushi), 7, 8)) });
            var t = NavTargets.ForQuest(g, false, new FakeTrackerFacts(), Fx.Pos(Fx.OutCell(Fx.Holtburg)), NavPlanner(), Catalog(g));

            Assert.AreEqual(7f, t.Target.Position.PositionX);
            Assert.AreEqual(8f, t.Target.Position.PositionY);
        }

        // ------------------------------------------------------------------ parked review item (Task 2.1): one evaluation per look

        [TestMethod]
        public void WrapPath_EvaluatesTheBoundGuideExactlyOnce_AndPassesIncludeEarnsStampThrough()
        {
            // An inner guide whose sub-steps are stamp leaves, so includeEarnsStamp makes the evaluation ask QuestStampWouldPay.
            var inner = Guide("Inner", new[] { Step("a", Stamp("InnerX")), Step("b", Stamp("InnerY")), Step("c", Stamp("InnerZ")) });
            var w = Wrapper();
            var cat = QuestGuideCatalog.FromGuides(new[] { w, inner });
            var bound = cat.WrapAt(w, 1).Bound;

            foreach (var earns in new[] { false, true })
            {
                var facts = new FakeTrackerFacts().Stamp("WStamp");
                var tracked = QuestTrackerEvaluator.Evaluate(w, facts, latchedComplete: false, includeEarnsStamp: earns);
                facts.HasQuestCalls.Clear();
                var payBefore = facts.WouldPayCalls;
                var focus = QuestTrackerFocus.Of(tracked, cat, facts, earns);

                var direct = new FakeTrackerFacts().Stamp("WStamp");
                var expected = QuestTrackerEvaluator.Evaluate(bound, direct, latchedComplete: false, earns);

                Assert.AreEqual(direct.HasQuestCalls.Count, facts.HasQuestCalls.Count, $"one Evaluate of the bound guide (includeEarnsStamp={earns}), not two");
                CollectionAssert.AreEqual(direct.HasQuestCalls, facts.HasQuestCalls);
                Assert.AreEqual(direct.WouldPayCalls, facts.WouldPayCalls - payBefore, $"includeEarnsStamp={earns} reaches the bound evaluation");
                Assert.AreEqual(expected.CurrentIndex, focus.Sub.CurrentIndex);
                Assert.AreEqual(expected.Steps.Count, focus.Sub.Steps.Count);

                if (earns)
                    Assert.IsTrue(direct.WouldPayCalls > 0, "control: with the flag the evaluation does ask QuestStampWouldPay");
                else
                    Assert.AreEqual(0, direct.WouldPayCalls, "control: without the flag it never does");
            }
        }
    }
}
