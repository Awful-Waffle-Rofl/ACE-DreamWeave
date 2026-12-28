using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.Managers;
using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Wrapped guide steps, task 2.5: marks on the sub-steps of a wrapped step (decision D7: page = stepIndex | ((subIndex + 1) &lt;&lt; 8), and
    /// /quest mark 3b), and the sub-lines /quest next prints under the wrapped step. The marks write the BOUND guide's mark row, never the inner
    /// guide's own. Pure fixtures (FakeTrackerFacts, FeedRig); the only PropertyManager use is the shared default load the feed tests make.
    /// </summary>
    [TestClass]
    public class QuestTrackerWrapMarkTests
    {
        private const string BoundMarkB = "QuestTracker:W/item:b:mark";

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        // The inner guide: a (a stamp), b (bypassable key step), c (a kill), d (cut off).
        private static QuestGuide Inner() => Guide("Inner", new[]
        {
            Step("a", Stamp("InnerA")),
            Bypass("b", Item(500)),
            Step("c", KillDet(1, 100)),
            Step("d", TalkDet(200)),
        }, title: "Inner Sample");

        // Step 0 and 1 plain, step 2 wrapped (cut off after c), step 3 plain: the player marks "3b" = step index 2, sub-step index 1.
        private static QuestGuide Wrapper() => Guide("W", new[]
        {
            Step("first", Stamp("WStamp")),
            Step("second", Stamp("WSecond")),
            new QuestGuideStep("item", "Step item", Item(555), null, null, Array.Empty<QuestLocation>(), false, Guide: new QuestGuideInnerRef("Inner", "c")),
            Step("last", Stamp("WLast")),
        }, title: "Wrapper Sample");

        private static QuestGuideCatalog Cat() => QuestGuideCatalog.FromGuides(new[] { Wrapper(), Inner() });

        private sealed class Rig
        {
            public readonly List<string> Said = new();
            public readonly List<DetectorWrite> Writes = new();
            public readonly FakeTrackerFacts Facts = new() { Level = 10, NowUnix = 1_000_000 };
            public readonly QuestGuideCatalog Catalog = Cat();
            public string Primary = "v1|W";

            /// <summary>The player is on the wrapped step, with its first sub-step done.</summary>
            public Rig(bool atWrapStep = true, bool subADone = true)
            {
                if (atWrapStep)
                    Facts.Stamp("WStamp").Stamp("WSecond");

                if (subADone)
                    Facts.Stamp("InnerA");
            }

            private void Apply(IReadOnlyList<DetectorWrite> writes)
            {
                foreach (var w in writes)
                {
                    Writes.Add(w);

                    if (w.EraseFirst)
                        Facts.Erase(w.Stamp);

                    if (w.Update)
                        Facts.Stamp(w.Stamp, 1, Facts.NowUnix);
                }
            }

            public bool Mark(int step, int sub, out string reply, string questId = null)
                => QuestTrackerCommandService.TryMarkStep(Facts, Catalog, () => Primary, Apply, step, questId, out reply, sub);

            public bool Unmark(int step, int sub, out string reply, string questId = null)
                => QuestTrackerCommandService.TryUnmarkStep(Facts, Catalog, () => Primary, Apply, step, questId, out reply, sub);

            public void Run(string sub, string arg = "") => QuestTrackerCommandService.Run(Env(), sub, arg);

            public QuestTrackerCommandEnvironment Env() => new QuestTrackerCommandEnvironment
            {
                Facts = Facts,
                ReadPrimary = () => Primary,
                WritePrimary = v => Primary = v,
                Say = Said.Add,
                Enabled = () => true,
                Catalog = () => Catalog,
                NowUnix = () => (uint)Facts.NowUnix,
                ApplyWrites = Apply,
            };

            public QuestFocus Focus() => QuestTrackerFocus.Of(QuestTrackerEvaluator.Evaluate(Catalog.Get("W"), Facts), Catalog, Facts, includeEarnsStamp: true);
        }

        // ------------------------------------------------------------------ the mark rule

        [TestMethod]
        public void MarkSubStep_BypassableKeyStep_WritesTheBoundMarkRow_AndTheSubStepReadsDone()
        {
            var r = new Rig();
            var before = r.Focus();
            Assert.AreEqual(1, before.Sub.CurrentIndex, "control: sub-step b (the key) is the current one");
            Assert.AreNotEqual(0, (int)(before.Sub.Steps[1].Flags & QuestStepFlags.Markable), "control: the bound sub-step is markable");

            Assert.IsTrue(r.Mark(2, 1, out var reply, "W"), reply);

            Assert.AreEqual(BoundMarkB, r.Writes.Single().Stamp, "the BOUND guide's mark row, named under the wrapper");
            Assert.IsFalse(r.Facts.HasQuest("QuestTracker:Inner:b:mark"), "the inner guide's own row is never written");
            StringAssert.StartsWith(reply, "Marked step 3b done: Step b");

            var after = r.Focus();
            Assert.AreEqual(QuestStepState.Done, after.Sub.Steps[1].State, "the sub-step reads done");
            Assert.AreNotEqual(0, (int)(after.Sub.Steps[1].Flags & QuestStepFlags.Marked));
            Assert.AreEqual(2, after.Sub.CurrentIndex, "the pointer moved to sub-step c");
        }

        [TestMethod]
        public void UnmarkSubStep_MirrorsTheMark_AndErasesTheBoundRow()
        {
            var r = new Rig();
            Assert.IsTrue(r.Mark(2, 1, out _));

            Assert.IsTrue(r.Unmark(2, 1, out var reply, "W"), reply);

            StringAssert.StartsWith(reply, "Unmarked step 3b");
            Assert.IsFalse(r.Facts.HasQuest(BoundMarkB));
            Assert.AreEqual(1, r.Focus().Sub.CurrentIndex, "back on sub-step b");

            Assert.IsFalse(r.Unmark(2, 1, out reply), "nothing left to unmark");
            StringAssert.Contains(reply, "not marked");
        }

        [TestMethod]
        public void MarkSubStep_WhenTheWrapStepIsNotCurrent_IsRefused()
        {
            var r = new Rig(atWrapStep: false);
            Assert.AreEqual(0, QuestTrackerEvaluator.Evaluate(r.Catalog.Get("W"), r.Facts).CurrentIndex, "control: step 1 is current, not the wrapped step");

            Assert.IsFalse(r.Mark(2, 1, out var reply));
            Assert.AreEqual("Wrapper Sample has no step 3b.", reply);
            Assert.IsFalse(r.Unmark(2, 1, out reply));
            Assert.AreEqual("Wrapper Sample has no step 3b.", reply);
            Assert.AreEqual(0, r.Writes.Count);
        }

        [TestMethod]
        public void MarkSubStep_RefusesAStepWithNoWrap_ASubIndexPastTheBlock_AndASubStepThatIsNotMarkable()
        {
            var r = new Rig();

            Assert.IsFalse(r.Mark(0, 0, out var reply), "step 1 carries no wrap");
            Assert.AreEqual("Wrapper Sample has no step 1a.", reply);

            Assert.IsFalse(r.Mark(2, 9, out reply), "the bound guide stops after c");
            Assert.AreEqual("Wrapper Sample has no step 3j.", reply);

            Assert.IsFalse(r.Mark(2, 3, out reply), "sub-step d is past the cut-off");
            Assert.IsFalse(r.Mark(2, 2, out reply), "sub-step c is a kill: required, not bypassable");
            StringAssert.Contains(reply, "cannot be marked by hand");
            Assert.IsFalse(r.Mark(2, 0, out reply), "sub-step a is required and not bypassable, done or not");
            StringAssert.Contains(reply, "cannot be marked by hand");
            Assert.AreEqual(0, r.Writes.Count);

            Assert.IsTrue(r.Mark(2, 1, out _));
            Assert.IsFalse(r.Mark(2, 1, out reply), "a second mark of the same sub-step");
            StringAssert.Contains(reply, "Step 3b is already done");
            Assert.AreEqual(1, r.Writes.Count);
        }

        [TestMethod]
        public void MarkSubStep_BehindAnUnfinishedRequiredSubStep_IsNotReachable()
        {
            var r = new Rig(subADone: false);
            Assert.AreEqual(0, r.Focus().Sub.CurrentIndex, "control: required sub-step a is still current, so the bypassable b is behind it");

            Assert.IsFalse(r.Mark(2, 1, out var reply));
            Assert.AreEqual("Step 3b is not available yet. Finish the steps before it first.", reply);
            Assert.AreEqual(0, r.Writes.Count);
        }

        [TestMethod]
        public void MarkSubStep_ANonCurrentQuestId_IsAStaleClick()
        {
            var r = new Rig();

            Assert.IsFalse(r.Mark(2, 1, out var reply, "Inner"), "the sub-step belongs to the tracked wrapper; the inner id is another quest");
            StringAssert.Contains(reply, "different quest");
            Assert.AreEqual(0, r.Writes.Count);
        }

        // ------------------------------------------------------------------ /quest mark 3b

        [TestMethod]
        public void QuestMark_3b_ParsesStepAndLetter()
        {
            var r = new Rig();

            r.Run("mark", "3b");

            Assert.AreEqual(BoundMarkB, r.Writes.Single().Stamp);
            StringAssert.StartsWith(r.Said.Single(), "Marked step 3b done");

            r.Said.Clear();
            r.Run("unmark", " 3B ");
            Assert.IsFalse(r.Facts.HasQuest(BoundMarkB), "the letter is case-insensitive and the argument is trimmed");
            StringAssert.StartsWith(r.Said.Single(), "Unmarked step 3b");
        }

        [TestMethod]
        public void QuestMark_PlainNumbersAndBadArguments_KeepTheirOldMeaning()
        {
            var r = new Rig();

            r.Run("mark", "3");
            StringAssert.Contains(r.Said.Last(), "Step 3 cannot be marked by hand", "a plain number is the wrapper step's own step, as before");

            foreach (var bad in new[] { "", "b", "0b", "3!", "3b4", "-3b", "b3" })
            {
                r.Said.Clear();
                r.Run("mark", bad);
                StringAssert.StartsWith(r.Said.Single(), "Usage: /quest mark", $"'{bad}'");
                StringAssert.Contains(r.Said.Single(), "or 3b for a sub-step", $"'{bad}'");
            }

            Assert.AreEqual(0, r.Writes.Count);
        }

        // ------------------------------------------------------------------ /quest next

        [TestMethod]
        public void QuestNext_ListsSubStepsUnderTheWrapStep_WithLetters()
        {
            var r = new Rig();
            r.Run("next");

            var lines = r.Said.ToArray();
            var wrapAt = Array.FindIndex(lines, l => l.StartsWith("[>] Step item"));
            Assert.IsTrue(wrapAt >= 0, string.Join(" | ", lines));
            Assert.AreEqual("    [x] 3a Step a", lines[wrapAt + 1]);
            Assert.AreEqual("    [>] 3b Step b (mark with /quest mark 3b)", lines[wrapAt + 2]);
            StringAssert.StartsWith(lines[wrapAt + 3], "    [ ] 3c Step c");
            Assert.IsFalse(lines[wrapAt + 3].Contains("/quest mark"), "a required kill step is not markable");
            Assert.AreEqual("[ ] Step last", lines[wrapAt + 4], "the sub-lines sit under the wrapped step only, and stop at the cut-off");
            Assert.AreEqual(wrapAt + 5, lines.Length);
        }

        [TestMethod]
        public void QuestNext_AfterTheMark_ShowsTheMarkedSubStepWithItsUndoHint()
        {
            var r = new Rig();
            Assert.IsTrue(r.Mark(2, 1, out _));
            r.Said.Clear();

            r.Run("next");

            Assert.IsTrue(r.Said.Contains("    [x] 3b Step b (marked; undo with /quest unmark 3b)"), string.Join(" | ", r.Said));
            Assert.IsTrue(r.Said.Any(l => l.StartsWith("    [>] 3c Step c")), string.Join(" | ", r.Said));
        }

        [TestMethod]
        public void QuestNext_WhenTheWrapStepIsNotCurrent_PrintsNoSubLines()
        {
            var r = new Rig(atWrapStep: false);
            r.Run("next");

            Assert.IsFalse(r.Said.Any(l => l.StartsWith("    ")), string.Join(" | ", r.Said));
        }

        // ------------------------------------------------------------------ the web page split

        private static FeedRig FeedRigFor(uint version, List<string> said)
        {
            var rig = new FeedRig(say: said.Add) { Catalog = Cat(), Primary = "v1|W" };
            rig.Facts.Stamp("WStamp").Stamp("WSecond").Stamp("InnerA");
            rig.Feed.SetClientVersion(version);
            rig.Tick();
            return rig;
        }

        private static QuestTrackerRequest Mark(int page, string id = "W") => new(QuestTrackerOp.MarkStep, (ushort)page, id);

        private static QuestTrackerRequest Unmark(int page, string id = "W") => new(QuestTrackerOp.UnmarkStep, (ushort)page, id);

        [TestMethod]
        public void Feed_V5Session_Page0x0202_IsNoSuchStep_V6Session_MarksSubStep1OfStep3()
        {
            // 0x0202 = step index 2 | ((sub-step index 1 + 1) << 8): sub-step b of the wrapped step.
            var said5 = new List<string>();
            var v5 = FeedRigFor(QuestTrackerWire.V5, said5);

            v5.Feed.HandleRequest(Mark(0x0202));
            v5.Tick(10);

            Assert.AreEqual(0, v5.Writes.Count, "a v5 session never accepts a sub-step page");
            StringAssert.Contains(said5.Single(), "has no step 515");

            var said6 = new List<string>();
            var v6 = FeedRigFor(QuestTrackerWire.V6, said6);
            var beforeSub = QuestTrackerWireV6Tests.ReadSubBlock(v6.Sent.Last(b => b[4] == (byte)QuestTrackerKind.Tracker));
            Assert.AreEqual(1, beforeSub.CurrentSub, "control: sub-step b is current");
            Assert.AreNotEqual(0, (int)(beforeSub.Steps[1].Flags & QuestStepFlags.Markable), "control: and it is markable on the wire");

            v6.Feed.HandleRequest(Mark(0x0202));
            v6.Tick(10);

            Assert.AreEqual(BoundMarkB, v6.Writes.Single().Stamp);
            StringAssert.StartsWith(said6.Single(), "Marked step 3b done");

            var afterSub = QuestTrackerWireV6Tests.ReadSubBlock(v6.Sent.Last(b => b[4] == (byte)QuestTrackerKind.Tracker));
            Assert.AreEqual(2, afterSub.CurrentSub, "the update advances the sub-step to c");
            Assert.AreEqual(QuestStepState.Done, afterSub.Steps[1].State);

            v6.Feed.HandleRequest(Unmark(0x0202));
            v6.Tick(10);

            Assert.IsFalse(v6.Facts.HasQuest(BoundMarkB), "op 7 mirrors op 6");
            Assert.AreEqual(1, QuestTrackerWireV6Tests.ReadSubBlock(v6.Sent.Last(b => b[4] == (byte)QuestTrackerKind.Tracker)).CurrentSub);
        }

        [TestMethod]
        public void Feed_V6Session_PagesBelow256_KeepTheV1Rule()
        {
            var said = new List<string>();
            var rig = FeedRigFor(QuestTrackerWire.V6, said);

            foreach (var page in new[] { 32, 40, 255 })
                rig.Feed.HandleRequest(Mark(page));

            rig.Feed.HandleRequest(Mark(0x0100)); // sub-step 0 of step 1: the step has no wrap
            rig.Feed.HandleRequest(Mark(0x0302)); // sub-step 2 of step 3: not markable
            rig.Feed.HandleRequest(Mark(0x0402)); // sub-step 3: past the cut-off
            rig.Feed.HandleRequest(Mark(0x0122)); // low byte 34: no such step

            Assert.AreEqual(0, rig.Writes.Count);
            Assert.AreEqual(7, said.Count, string.Join(" | ", said));
            Assert.IsTrue(said.Take(3).All(s => s.Contains("has no step")), "pages 32-255 stay NoSuchStep");

            // A page below 32 is the plain step index: step 4 is a plain required step, so the old not-markable refusal answers.
            said.Clear();
            rig.Feed.HandleRequest(Mark(3));
            StringAssert.Contains(said.Single(), "cannot be marked by hand");
        }

        [TestMethod]
        public void SplitPage_IsTheD7Rule_OnV6Only()
        {
            QuestTrackerMarks.SplitPage(0x0202, QuestTrackerWire.V6, out var step, out var sub);
            Assert.AreEqual((2, 1), (step, sub));

            QuestTrackerMarks.SplitPage(0x0102, QuestTrackerWire.V6, out step, out sub);
            Assert.AreEqual((2, 0), (step, sub));

            QuestTrackerMarks.SplitPage(5, QuestTrackerWire.V6, out step, out sub);
            Assert.AreEqual((5, -1), (step, sub));

            QuestTrackerMarks.SplitPage(200, QuestTrackerWire.V6, out step, out sub);
            Assert.AreEqual((200, -1), (step, sub), "pages 32-255 are left whole, so they stay NoSuchStep");

            QuestTrackerMarks.SplitPage(0x0202, QuestTrackerWire.V5, out step, out sub);
            Assert.AreEqual((0x0202, -1), (step, sub), "below v6 the page passes through untouched");
        }
    }
}
