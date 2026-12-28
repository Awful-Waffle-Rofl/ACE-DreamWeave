using System;
using System.Collections.Generic;
using System.Linq;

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
    /// Steps with <c>parts</c>: each part is ticked on its own, in any order; the pin, Nav, /quest next and the v6 sub-steps block follow the first
    /// open part; the step is done when its own done holds or every part is done. Pure fixtures (FakeTrackerFacts, FeedRig); the only
    /// PropertyManager use is the shared default load the feed tests make.
    /// </summary>
    [TestClass]
    public class QuestTrackerPartsTests
    {
        private const string Mine = "QuestTracker:P/pages:mine";
        private const string Vendor = "QuestTracker:P/pages:vendor";
        private const string Camp = "QuestTracker:P/pages:camp";
        private const string Tower = "QuestTracker:P/pages:tower";
        private const string StepRow = "QuestTracker:P:pages";
        private const uint Page2 = 500;

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private static AbsoluteLocation At(uint cell, double x = 10, double y = 20, double z = 0) => new(cell, x, y, z, null);

        private static QuestGuidePart Part(string id, QuestLocation pin = null, int? npc = null)
            => new(id, "Part " + id, npc, pin, Array.Empty<QuestLocation>());

        // Four parts, each with its own pin (x = 11, 21, 31, 41); the step's own fallback pin is x = 7.
        private static QuestGuideStep Pages(bool optional = false, bool? guided = null)
            => new("pages", "Step pages", All(Stamp("Page1"), Item((int)Page2), Stamp("Page3"), Stamp("Page4")), null, At(Fx.OutCell(Fx.Shoushi), 7, 8),
                Array.Empty<QuestLocation>(), optional, Guided: guided, Parts: new[]
                {
                    Part("mine", At(Fx.OutCell(Fx.Shoushi), 11, 12)),
                    Part("vendor", At(Fx.OutCell(Fx.Holtburg), 21, 22)),
                    Part("camp", At(Fx.OutCell(Fx.Shoushi), 31, 32)),
                    Part("tower", At(Fx.OutCell(Fx.Holtburg), 41, 42)),
                });

        private static QuestGuide PartsGuide(QuestGuideSpoilers spoilers = QuestGuideSpoilers.All, string resetOn = null, bool optional = false, bool? guided = null)
            => Guide("P", new[]
            {
                Step("first", Stamp("Start")),
                Pages(optional, guided),
                Step("turnin", Stamp("TurnIn")),
            }, spoilers: spoilers, resetOn: resetOn);

        private static (QuestGuide Guide, QuestGuideCatalog Catalog) Build(QuestGuide guide = null)
        {
            guide ??= PartsGuide();
            return (guide, QuestGuideCatalog.FromGuides(new[] { guide }));
        }

        private static FakeTrackerFacts Started() => new FakeTrackerFacts().Stamp("Start");

        private static QuestEvaluation Eval(QuestGuide g, FakeTrackerFacts facts) => QuestTrackerEvaluator.Evaluate(g, facts);

        private static QuestFocus Focus(QuestGuideCatalog cat, QuestGuide g, FakeTrackerFacts facts)
            => QuestTrackerFocus.Of(Eval(g, facts), cat, facts, includeEarnsStamp: false);

        private static QuestStepState[] States(QuestEvaluation ev) => ev.Steps.Select(s => s.State).ToArray();

        private static void Apply(FakeTrackerFacts facts, IReadOnlyList<DetectorWrite> writes)
        {
            foreach (var w in writes)
            {
                if (w.EraseFirst)
                    facts.Erase(w.Stamp);

                if (w.Update)
                    facts.Stamp(w.Stamp);
            }
        }

        /// <summary>The planner's answer to "something changed", applied to the facts as the player applies it to the registry.</summary>
        private static string[] Observe(QuestGuideCatalog cat, QuestGuide g, FakeTrackerFacts facts)
        {
            var writes = QuestTrackerDetectors.PlanTracked(g, cat, facts, false, new DetectorTrigger.Observe());
            Apply(facts, writes);
            return writes.Select(w => w.Stamp).ToArray();
        }

        // ------------------------------------------------------------------ any order

        [TestMethod]
        public void LastPartFirst_TicksOnlyItself()
        {
            var (g, cat) = Build();
            var facts = Started().Stamp("Page4");

            var focus = Focus(cat, g, facts);

            Assert.AreEqual(1, Eval(g, facts).CurrentIndex, "the step is still the current one");
            CollectionAssert.AreEqual(new[] { QuestStepState.Current, QuestStepState.Todo, QuestStepState.Todo, QuestStepState.Done }, States(focus.Sub),
                "the last part carries no earlier one to done");
            Assert.AreEqual(0, focus.Index);
            Assert.AreSame(cat.WrapAt(g, 1).Bound, focus.Guide);
        }

        [TestMethod]
        public void CurrentPart_IsTheFirstOpenOne_AndMovesOn_UntilTheGuideDoes()
        {
            var (g, cat) = Build();
            var facts = Started();

            Assert.AreEqual(0, Focus(cat, g, facts).Index);

            facts.Stamp("Page1");
            Assert.AreEqual(1, Focus(cat, g, facts).Index);

            facts.Stamp("Page4");
            Assert.AreEqual(1, Focus(cat, g, facts).Index, "a later part does not move the current one");

            facts.Items(Page2, 1);
            var focus = Focus(cat, g, facts);
            Assert.AreEqual(2, focus.Index);
            Assert.AreEqual(1, focus.Sub.Steps.Count(s => s.State == QuestStepState.Current), "exactly one part is Current");

            facts.Stamp("Page3");
            var done = Eval(g, facts);
            Assert.AreEqual(QuestStepState.Done, done.Steps[1].State);
            Assert.AreEqual(2, done.CurrentIndex, "the guide moves on");
            Assert.IsNull(Focus(cat, g, facts).Wrap);
        }

        [TestMethod]
        public void HideFuture_HidesNoPart_ButStillHidesTheLaterStep()
        {
            var (g, cat) = Build(PartsGuide(QuestGuideSpoilers.HideFuture));
            var facts = Started();

            Assert.AreEqual(QuestStepState.Hidden, Eval(g, facts).Steps[2].State, "control: the guide does hide its future steps");
            CollectionAssert.AreEqual(new[] { QuestStepState.Current, QuestStepState.Todo, QuestStepState.Todo, QuestStepState.Todo }, States(Focus(cat, g, facts).Sub));
        }

        // ------------------------------------------------------------------ latches

        [TestMethod]
        public void LatchedItemPart_ItemRemoved_ThenTheOthers_CompletesTheStep()
        {
            var (g, cat) = Build();
            // The last part is done first, so the item part has an open part before it and a done one after it.
            var facts = Started().Stamp("Page4").Items(Page2, 1);

            var written = Observe(cat, g, facts);
            CollectionAssert.Contains(written, Vendor, "the item part latches although the part before it is open");
            CollectionAssert.Contains(written, Tower);

            facts.Items(Page2, 0);
            Assert.AreEqual(QuestStepState.Done, Focus(cat, g, facts).Sub.Steps[1].State, "the latch row keeps the part ticked");

            facts.Stamp("Page1");
            Observe(cat, g, facts);
            facts.Stamp("Page3");
            Observe(cat, g, facts);

            var ev = Eval(g, facts);
            Assert.AreEqual(QuestStepState.Done, ev.Steps[1].State, "every part ticked: the step is done, though the allOf does not hold without the item");
            Assert.AreEqual(2, ev.CurrentIndex);
            Assert.IsTrue(facts.HasQuest(StepRow), "the step's own latch row is written once every part is done");
            Assert.IsTrue(QuestTrackerEvaluator.OwnConditionHolds(g, facts, 1), "done by itself, for the unmark rule");

            // A later hand-in erases a part's stamp: the step stays done on its own row.
            facts.Erase("Page3");
            Assert.AreEqual(QuestStepState.Done, Eval(g, facts).Steps[1].State);
        }

        [TestMethod]
        public void EveryPartRowHeld_WithNothingElse_TheStepIsDone()
        {
            var (g, _) = Build();
            var three = Started().Stamp(Mine).Stamp(Vendor).Stamp(Camp);

            Assert.AreEqual(1, Eval(g, three).CurrentIndex, "control: three of four");

            var ev = Eval(g, three.Stamp(Tower));
            Assert.AreEqual(QuestStepState.Done, ev.Steps[1].State);
            Assert.AreEqual(2, ev.CurrentIndex);
        }

        [TestMethod]
        public void TheStepsOwnDone_StillCompletesIt_WithNoPartRow()
        {
            var (g, _) = Build();
            var facts = Started().Stamp("Page1").Items(Page2, 1).Stamp("Page3").Stamp("Page4");

            Assert.AreEqual(2, Eval(g, facts).CurrentIndex);
        }

        [TestMethod]
        public void PartRows_AreNamedForTheBoundGuide_AndRetrackEraseListsThem()
        {
            var (g, cat) = Build();
            var bound = cat.WrapAt(g, 1).Bound;
            CollectionAssert.AreEqual(new[] { Mine, Vendor, Camp, Tower }, Enumerable.Range(0, 4).Select(bound.LatchStamp).ToArray());
            Assert.IsTrue(cat.TrackedWatchesStamp(g, Vendor));
            Assert.IsTrue(cat.TrackedReadsItem(g, (int)Page2));

            var facts = Started().Stamp("PDone").Stamp(Mine).Stamp(Vendor).Stamp(Camp).Stamp(Tower);

            // Tracking a finished guide again, and leaving its done latch: both drop the parts' rows.
            foreach (var (from, to) in new[] { ((string)null, "v1|P"), (QuestTrackerPrimary.Format("P", done: true), null) })
            {
                var erased = QuestTrackerDetectors.RetrackErase(from, to, cat, facts);

                foreach (var row in new[] { Mine, Vendor, Camp, Tower })
                    Assert.IsTrue(erased.Any(w => w.Stamp == row && w.EraseFirst && !w.Update), $"{row} is erased ({from} to {to})");
            }
        }

        [TestMethod]
        public void RepeatRun_ResetOn_OpensThePartsAgain()
        {
            var (g, cat) = Build(PartsGuide(resetOn: "Reset"));
            var facts = new FakeTrackerFacts().Stamp("Reset", last: 5000).Stamp("Start", last: 6000).Stamp(Vendor, last: 4000);

            Assert.AreEqual(QuestStepState.Todo, Focus(cat, g, facts).Sub.Steps[1].State, "a row from before the reset does not count");

            facts.Stamp(Vendor, last: 6000);
            Assert.AreEqual(QuestStepState.Done, Focus(cat, g, facts).Sub.Steps[1].State);

            facts.Stamp(Mine, last: 4000).Stamp(Camp, last: 4000).Stamp(Tower, last: 4000);
            Assert.AreEqual(1, Eval(g, facts).CurrentIndex, "the last run's parts do not finish this run's step");
        }

        [TestMethod]
        public void RepeatRun_WithoutResetOn_OpensThePartsAgain()
        {
            var (g, cat) = Build();
            var facts = new FakeTrackerFacts().Stamp("PDone", last: 1000).WorldRow("PDone", -1, 0).WorldQuest("PDone")
                .Stamp(g.RunMarkerStamp, last: 2000).Stamp("Start", last: 1500).Stamp(Vendor, last: 500);

            Assert.IsTrue(QuestTrackerEvaluator.RunStart(g, facts) > 1000, "control: a new run is on");
            Assert.AreEqual(QuestStepState.Todo, Focus(cat, g, facts).Sub.Steps[1].State, "the last run's part row does not count");

            facts.Stamp(Vendor, last: 1500);
            Assert.AreEqual(QuestStepState.Done, Focus(cat, g, facts).Sub.Steps[1].State);
        }

        // ------------------------------------------------------------------ pin and Nav

        private static Decoded Tracker(FeedRig rig) => Decoded.Parse(LastTracker(rig));

        private static byte[] LastTracker(FeedRig rig) => rig.Sent.Last(b => b[4] == (byte)QuestTrackerKind.Tracker);

        private static FeedRig Rig(uint version, QuestGuide g = null)
        {
            var (guide, cat) = Build(g);
            var rig = new FeedRig { Catalog = cat, Primary = "v1|" + guide.Id };
            rig.Facts.Stamp("Start");
            rig.Feed.SetClientVersion(version);
            rig.Tick();
            return rig;
        }

        [TestMethod]
        public void Feed_PinFollowsTheCurrentPart()
        {
            var rig = Rig(QuestTrackerWire.V6);
            Assert.AreEqual(11f, Tracker(rig).PinX, "part mine's pin, not the step's own (x = 7)");

            rig.Facts.Stamp("Page1");
            Assert.IsTrue(rig.Feed.OnQuestChanged("Page1"));
            rig.Tick(QuestTrackerFeed.CoalesceMs);

            Assert.AreEqual(21f, Tracker(rig).PinX);
        }

        [TestMethod]
        public void NavTarget_FollowsTheCurrentPart()
        {
            var (g, cat) = Build();
            var facts = Started();
            var planner = new QuestPinPlanner(new QuestPinResolver(() => null), Fx.IsDungeon);
            var here = Fx.Pos(Fx.OutCell(Fx.Holtburg));

            var first = NavTargets.ForQuest(g, false, facts, here, planner, cat);
            Assert.AreEqual(NavLookupState.Found, first.State);
            Assert.AreEqual(11f, first.Target.Position.PositionX);
            StringAssert.Contains(first.Target.Label, "Part mine");

            facts.Stamp("Page1");
            Assert.AreEqual(21f, NavTargets.ForQuest(g, false, facts, here, planner, cat).Target.Position.PositionX);
        }

        [TestMethod]
        public void APartsPlace_IsItsPinThenNpcThenTheCoordinatesInItsText()
        {
            var step = new QuestGuideStep("s", "s", All(Stamp("A"), Stamp("B")), 9, null, Array.Empty<QuestLocation>(), false, Parts: new[]
            {
                Part("npc", npc: 31731),
                new QuestGuidePart("text", "Camp (72.3N, 17.0W): take it.", null, null, Array.Empty<QuestLocation>()),
            });
            var bound = Guide("Q", new[] { step }).PartsGuide(0);

            Assert.AreEqual(new ByWcidLocation(31731), bound.Steps[0].EffectivePin);
            Assert.IsInstanceOfType(bound.Steps[1].EffectivePin, typeof(MapLocation));
        }

        // ------------------------------------------------------------------ the wire

        [TestMethod]
        public void V6Session_SendsThePartsAsTheSubStepsBlock()
        {
            var rig = Rig(QuestTrackerWire.V6);
            var sub = QuestTrackerWireV6Tests.ReadSubBlock(LastTracker(rig));

            Assert.IsNotNull(sub);
            Assert.AreEqual(1, sub.Parent);
            Assert.AreEqual(0, sub.CurrentSub);
            Assert.AreEqual("P", sub.InnerId, "the guide's own id");
            Assert.AreEqual("In any order", sub.InnerTitle);
            CollectionAssert.AreEqual(new[] { "Part mine", "Part vendor", "Part camp", "Part tower" }, sub.Steps.Select(s => s.Text).ToArray());
            CollectionAssert.AreEqual(new[] { QuestStepState.Current, QuestStepState.Todo, QuestStepState.Todo, QuestStepState.Todo }, sub.Steps.Select(s => s.State).ToArray());

            rig.Facts.Stamp("Page4");
            Assert.IsTrue(rig.Feed.OnQuestChanged("Page4"));
            rig.Tick(QuestTrackerFeed.CoalesceMs);

            sub = QuestTrackerWireV6Tests.ReadSubBlock(LastTracker(rig));
            Assert.AreEqual(0, sub.CurrentSub);
            Assert.AreEqual(QuestStepState.Done, sub.Steps[3].State);
        }

        [TestMethod]
        public void V5Session_GetsNoBlock_OnlyThePinOfTheCurrentPart()
        {
            var rig = Rig(QuestTrackerWire.V5);
            var b = LastTracker(rig);

            Assert.AreEqual(5u, BitConverter.ToUInt32(b, 0));
            Assert.IsFalse(b.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes("In any order")) >= 0, "no block title anywhere in the bytes");
            Assert.AreEqual(3, Decoded.Parse(b).Steps.Count);
            Assert.AreEqual(11f, Decoded.Parse(b).PinX);
        }

        // ------------------------------------------------------------------ chat, marks, optional and wrapped steps

        private static QuestTrackerCommandEnvironment Env(QuestGuideCatalog cat, FakeTrackerFacts facts, List<string> said, string id = "P") => new()
        {
            Facts = facts,
            ReadPrimary = () => "v1|" + id,
            WritePrimary = _ => { },
            Say = said.Add,
            Enabled = () => true,
            Catalog = () => cat,
            NowUnix = () => (uint)facts.NowUnix,
            ApplyWrites = w => Apply(facts, w),
        };

        [TestMethod]
        public void QuestNext_ListsTheParts_AndAPartIsNeverMarkable()
        {
            var (g, cat) = Build();
            var facts = Started().Stamp("Page4");
            var said = new List<string>();

            QuestTrackerCommandService.Run(Env(cat, facts, said), "next", "");

            CollectionAssert.IsSubsetOf(new[] { "    [>] 2a Part mine", "    [ ] 2b Part vendor", "    [ ] 2c Part camp", "    [x] 2d Part tower" }, said);

            said.Clear();
            QuestTrackerCommandService.Run(Env(cat, facts, said), "mark", "2b");

            CollectionAssert.Contains(said, "Step 2b cannot be marked by hand. It is ticked when you do it.");
            Assert.IsFalse(facts.HasQuest(Vendor + ":mark"));
            Assert.IsTrue(Focus(cat, g, facts).Sub.Steps.All(s => (s.Flags & QuestStepFlags.Markable) == 0));
        }

        [TestMethod]
        public void OptionalGuidedPartsStep_ShowsItsPartsInItsTurn_AndAMarkSkipsTheWholeStep()
        {
            var (g, cat) = Build(PartsGuide(optional: true, guided: true));
            var facts = Started();

            var focus = Focus(cat, g, facts);
            Assert.AreEqual(1, Eval(g, facts).CurrentIndex);
            Assert.IsNotNull(focus.Wrap);
            Assert.AreEqual(0, focus.Index);

            Assert.IsTrue(QuestTrackerCommandService.TryMarkStep(facts, cat, () => "v1|P", w => Apply(facts, w), 1, null, out var reply), reply);

            var ev = Eval(g, facts);
            Assert.AreEqual(2, ev.CurrentIndex, "skipped: the pointer moves past it");
            Assert.AreNotEqual(QuestStepState.Done, ev.Steps[1].State);
        }

        private static QuestGuide Wrapper(string through) => Guide("W", new[]
        {
            Step("first", Stamp("WStamp")),
            new QuestGuideStep("item", "Step item", Item(555), null, At(Fx.OutCell(Fx.Shoushi)), Array.Empty<QuestLocation>(), false, Guide: new QuestGuideInnerRef("P", through)),
        });

        [TestMethod]
        public void WrappedInnerPartsStep_IsOneOrdinarySubStep()
        {
            var inner = PartsGuide();
            var w = Wrapper("turnin");
            var cat = QuestGuideCatalog.FromGuides(new[] { w, inner });
            var facts = new FakeTrackerFacts().Stamp("WStamp").Stamp("Start").Stamp("Page4");

            var focus = Focus(cat, w, facts);
            var bound = focus.Wrap.Bound;

            Assert.IsFalse(focus.Wrap.AnyOrder);
            Assert.AreEqual("P", focus.Wrap.InnerQuestId);
            Assert.AreEqual(3, focus.Sub.Steps.Count, "parts are not expanded inside a wrapped step");
            Assert.AreEqual("Step pages", focus.Step.Text);
            Assert.IsNull(bound.Steps[1].Parts);
            Assert.IsNull(bound.PartsGuide(1));
            Assert.AreEqual(inner.Steps[1].Done, bound.Steps[1].Done);
            Assert.AreEqual(1, cat.WrapsOf(inner).Count, "control: tracked on its own the inner guide still has its parts");
        }

        [TestMethod]
        public void OrderedWrappedStep_StillCarries()
        {
            var inner = Guide("P", new[] { Step("a", Stamp("A")), Step("b", Stamp("B")), Step("c", Stamp("C")) });
            var w = Wrapper("c");
            var cat = QuestGuideCatalog.FromGuides(new[] { w, inner });

            var focus = Focus(cat, w, new FakeTrackerFacts().Stamp("WStamp").Stamp("B"));

            CollectionAssert.AreEqual(new[] { QuestStepState.Done, QuestStepState.Done, QuestStepState.Current }, States(focus.Sub),
                "a later sub-step done still carries the earlier one");
        }
    }
}
