using System.Collections.Generic;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// TryMarkStep / TryUnmarkStep (the one rule behind /quest mark, /quest unmark and the web MarkStep / UnmarkStep requests) and the chat
    /// output. Over fakes: the writes the rule asks for are applied to the fake facts the way Player.ApplyQuestTrackerDetectorWrites applies them.
    /// </summary>
    [TestClass]
    public class QuestTrackerMarkCommandTests
    {
        /// <summary>keys (bypassable) -> gate -> bonus (optional) -> boss. Same shape as the evaluator tests.</summary>
        private static QuestGuide Aviator(string resetOn = null, QuestGuideSpoilers spoilers = QuestGuideSpoilers.All)
            => Guide("G", new[]
            {
                Bypass("keys", Item(500, 4)),
                Step("gate", Stamp("GateOpened")),
                Step("bonus", Stamp("BonusDone"), optional: true),
                Step("boss", Stamp("BossDead")),
            }, complete: Stamp("BossDead"), resetOn: resetOn, spoilers: spoilers, title: "Drudge Aviator");

        private sealed class Rig
        {
            public readonly List<string> Said = new();
            public readonly List<DetectorWrite> Writes = new();
            public readonly FakeTrackerFacts Facts = new() { Level = 10, NowUnix = 1_000_000 };
            public string Primary;
            public int Resyncs;
            public QuestGuideCatalog Catalog = QuestGuideCatalog.Empty;
            public bool CanWrite = true;

            /// <summary>The writer takes the call and changes nothing: what QuestManager.Update does for a mule or a PvP-template player.</summary>
            public bool Swallow;

            public Rig(QuestGuide g, string primary = "v1|G")
            {
                Catalog = Gd.Catalog(g);
                Primary = primary;
            }

            private void Apply(IReadOnlyList<DetectorWrite> writes)
            {
                foreach (var w in writes)
                {
                    Writes.Add(w);

                    if (Swallow)
                        continue;

                    if (w.EraseFirst)
                        Facts.Erase(w.Stamp);

                    if (w.Update)
                        Facts.Stamp(w.Stamp, 1, Facts.NowUnix);
                }
            }

            public void Run(string sub, string arg = "")
                => QuestTrackerCommandService.Run(Env(), sub, arg);

            public QuestTrackerCommandEnvironment Env() => new QuestTrackerCommandEnvironment
            {
                Facts = Facts,
                ReadPrimary = () => Primary,
                WritePrimary = v => Primary = v,
                Say = Said.Add,
                ResyncFeed = () => Resyncs++,
                Enabled = () => true,
                Catalog = () => Catalog,
                NowUnix = () => (uint)Facts.NowUnix,
                ApplyWrites = CanWrite ? Apply : null,
            };

            public bool Mark(int step, string questId, out string reply)
                => QuestTrackerCommandService.TryMarkStep(Facts, Catalog, () => Primary, CanWrite ? Apply : null, step, questId, out reply);

            public bool Unmark(int step, string questId, out string reply)
                => QuestTrackerCommandService.TryUnmarkStep(Facts, Catalog, () => Primary, CanWrite ? Apply : null, step, questId, out reply);

            public QuestEvaluation Eval()
            {
                QuestTrackerPrimary.Parse(Primary, out var id, out var latched);
                return QuestTrackerEvaluator.Evaluate(Catalog.Get(id), Facts, latched);
            }
        }

        // ------------------------------------------------------------------ TryMarkStep: accepted

        [TestMethod]
        public void Mark_OnTheCurrentBypassableStep_WritesTheRow_AndTheStepReadsDone()
        {
            var r = new Rig(Aviator());

            Assert.IsTrue(r.Mark(0, "G", out var reply));

            Assert.AreEqual("Marked step 1 done: Step keys", reply);
            Assert.AreEqual(1, r.Writes.Count);
            Assert.AreEqual(new DetectorWrite("QuestTracker:G:keys:mark", EraseFirst: false), r.Writes[0], "Update, no erase: a first mark");
            Assert.AreEqual(QuestStepState.Done, r.Eval().Steps[0].State);
            Assert.AreEqual(1, r.Eval().CurrentIndex);
        }

        [TestMethod]
        public void Mark_AnOptionalStep_IsAcceptedOnceReachable_AndAcceptsAnyQuestIdCase()
        {
            var r = new Rig(Aviator());
            r.Facts.Stamp("GateOpened");

            Assert.IsTrue(r.Mark(2, "g", out _), "ids compare case-insensitively");
            Assert.AreEqual(QuestStepState.Done, r.Eval().Steps[2].State);
        }

        [TestMethod]
        public void Mark_WithNoQuestId_IsTheChatPath_AndSkipsTheStaleCheck()
        {
            var r = new Rig(Aviator());

            Assert.IsTrue(r.Mark(0, null, out _));
        }

        [TestMethod]
        public void Mark_OverAStaleRowFromAnEarlierRun_ErasesFirst()
        {
            var r = new Rig(Aviator(resetOn: "Reset"));
            r.Facts.Stamp("Reset", 1, 2000).Stamp("QuestTracker:G:keys:mark", 1, 1000);

            Assert.IsTrue(r.Mark(0, "G", out _));
            Assert.AreEqual(new DetectorWrite("QuestTracker:G:keys:mark", EraseFirst: true), r.Writes.Single(), "Erase then Update, the stale row is not incremented");
            Assert.AreEqual(QuestStepState.Done, r.Eval().Steps[0].State, "the new mark is in the run");
        }

        // ------------------------------------------------------------------ TryMarkStep: refused (nothing is written)

        private static void AssertRefused(Rig r, bool accepted, string reply, string fragment)
        {
            Assert.IsFalse(accepted, reply);
            StringAssert.Contains(reply, fragment);
            Assert.AreEqual(0, r.Writes.Count, "a refusal writes nothing");
        }

        [TestMethod]
        public void Mark_NotTracking_Refused()
        {
            var r = new Rig(Aviator(), primary: null);
            AssertRefused(r, r.Mark(0, "G", out var reply), reply, "not tracking");
        }

        [TestMethod]
        public void Mark_ATrackedGuideThatIsGone_Refused()
        {
            var r = new Rig(Aviator(), primary: "v1|Gone");
            AssertRefused(r, r.Mark(0, null, out var reply), reply, "no longer in the quest guides");
        }

        [TestMethod]
        public void Mark_ForAnotherGuide_IsAStaleClick_Refused()
        {
            var r = new Rig(Aviator());

            AssertRefused(r, r.Mark(0, "Other", out var reply), reply, "different quest");
            AssertRefused(r, r.Mark(0, "", out reply), reply, "different quest");
        }

        [TestMethod]
        public void Mark_AStepBehindAnUndoneRequiredStep_NotReachable_Refused()
        {
            var r = new Rig(Aviator());

            // the optional step is markable, but the keys step (required) is undone and ahead of it
            AssertRefused(r, r.Mark(2, "G", out var reply), reply, "not available yet");
        }

        [TestMethod]
        public void Mark_AnAlreadyDoneStep_Refused()
        {
            var r = new Rig(Aviator());
            r.Facts.Items(500, 4);

            AssertRefused(r, r.Mark(0, "G", out var reply), reply, "already done");
        }

        [TestMethod]
        public void Mark_AMarkedStepAgain_Refused()
        {
            var r = new Rig(Aviator());
            Assert.IsTrue(r.Mark(0, "G", out _));
            r.Writes.Clear();

            AssertRefused(r, r.Mark(0, "G", out var reply), reply, "already done");
        }

        [TestMethod]
        public void Mark_ARequiredStepWithoutTheFlag_Refused()
        {
            var r = new Rig(Aviator());
            r.Facts.Items(500, 4);

            AssertRefused(r, r.Mark(1, "G", out var reply), reply, "cannot be marked by hand");
        }

        [TestMethod]
        public void Mark_WhileTheGuideIsLatchedOrComplete_Refused()
        {
            var latched = new Rig(Aviator(), primary: "v1|G|done");
            AssertRefused(latched, latched.Mark(0, "G", out var reply), reply, "already complete");

            var complete = new Rig(Aviator());
            complete.Facts.Stamp("BossDead");
            AssertRefused(complete, complete.Mark(0, "G", out reply), reply, "already complete");
        }

        [TestMethod]
        public void Mark_OutsideTheGuide_Refused()
        {
            var r = new Rig(Aviator());

            AssertRefused(r, r.Mark(-1, "G", out var reply), reply, "no step 0");
            AssertRefused(r, r.Mark(4, "G", out reply), reply, "no step 5");
            AssertRefused(r, r.Mark(999, "G", out reply), reply, "no step 1000");
        }

        [TestMethod]
        public void Mark_AHiddenStep_Refused_WithoutRevealingIt()
        {
            var g = Guide("G", new[] { Step("m", Manual()), Step("o", Stamp("O"), optional: true), Step("z", Stamp("Z")) },
                spoilers: QuestGuideSpoilers.HideFuture, title: "Hidden Quest");
            var r = new Rig(g);

            AssertRefused(r, r.Mark(1, "G", out var reply), reply, "not revealed yet");
            Assert.IsFalse(reply.Contains("Step o"), "the reply does not carry the hidden text");
        }

        [TestMethod]
        public void Mark_WithNoWriter_Refused()
        {
            var r = new Rig(Aviator()) { CanWrite = false };

            AssertRefused(r, r.Mark(0, "G", out var reply), reply, "not available");
        }

        [TestMethod]
        public void Mark_WhenTheWriterSwallowsTheWrite_IsRefused_NotReportedAsDone()
        {
            var r = new Rig(Aviator()) { Swallow = true };

            Assert.IsFalse(r.Mark(0, "G", out var reply));
            StringAssert.Contains(reply, "could not be marked");
            Assert.IsFalse(reply.StartsWith("Marked"), reply);
            Assert.AreEqual(1, r.Writes.Count, "the write was attempted");
            Assert.AreEqual(QuestStepState.Current, r.Eval().Steps[0].State);

            // through the command: the player is told, and the feed is not asked to resend a change that did not happen
            r.Run("mark", "1");
            StringAssert.Contains(r.Said.Last(), "could not be marked");
            Assert.AreEqual(0, r.Resyncs);
        }

        [TestMethod]
        public void Mark_OverAStaleRow_WhenTheUpdateIsSwallowed_IsRefused()
        {
            // the Erase half still runs for a mule, the Update half does not: the stale row is gone and no new one exists
            var r = new Rig(Aviator(resetOn: "Reset"));
            r.Facts.Stamp("Reset", 1, 2000).Stamp("QuestTracker:G:keys:mark", 1, 1000);
            var facts = r.Facts;

            var accepted = QuestTrackerCommandService.TryMarkStep(facts, r.Catalog, () => r.Primary,
                writes => { foreach (var w in writes) if (w.EraseFirst) facts.Erase(w.Stamp); }, 0, "G", out var reply);

            Assert.IsFalse(accepted);
            StringAssert.Contains(reply, "could not be marked");
        }

        [TestMethod]
        public void Unmark_WhenTheEraseDoesNotTakeEffect_IsRefused()
        {
            var r = new Rig(Aviator());
            Assert.IsTrue(r.Mark(0, "G", out _));
            r.Swallow = true;

            Assert.IsFalse(r.Unmark(0, "G", out var reply));
            StringAssert.Contains(reply, "could not be unmarked");
        }

        [TestMethod]
        public void Unmark_AStepAlaterRequiredStepNowCarries_IsRefused_AndMarkedIsClear()
        {
            // keys (bypassable) was marked while it was current; the door's own stamp has since landed, so keys stays done by carry
            var g = Guide("G", new[] { Bypass("keys", Item(500, 4)), Step("door", Stamp("DoorOpen")), Step("boss", Stamp("BossDead")) }, complete: Stamp("BossDead"));
            var r = new Rig(g);
            Assert.IsTrue(r.Mark(0, "G", out _));
            Assert.AreEqual(QuestStepFlags.Marked, r.Eval().Steps[0].Flags, "while the mark is the only reason");
            r.Writes.Clear();

            r.Facts.Stamp("DoorOpen");

            Assert.AreEqual(QuestStepState.Done, r.Eval().Steps[0].State);
            Assert.AreEqual((QuestStepFlags)0, r.Eval().Steps[0].Flags, "done without the mark: Marked is clear");
            AssertRefused(r, r.Unmark(0, "G", out var reply), reply, "nothing to unmark");
            Assert.IsTrue(r.Facts.HasQuest("QuestTracker:G:keys:mark"), "the row stays");
        }

        [TestMethod]
        public void Mark_AManualStep_SaysItIsPassedByALaterStep_NotTickedByDoingIt()
        {
            var g = Guide("G", new[] { Step("walk", Manual()), Step("next", Stamp("N")) }, title: "Manual Quest");
            var r = new Rig(g);

            AssertRefused(r, r.Mark(0, "G", out var reply), reply, "passed once a later step is done");
            Assert.IsFalse(reply.Contains("ticked when you do it"), reply);

            var plain = new Rig(Aviator());
            plain.Mark(1, "G", out reply);
            StringAssert.Contains(reply, "ticked when you do it");
        }

        // ------------------------------------------------------------------ TryUnmarkStep

        [TestMethod]
        public void Unmark_RemovesTheMark_AndTheStepIsUndoneAgain()
        {
            var r = new Rig(Aviator());
            Assert.IsTrue(r.Mark(0, "G", out _));
            r.Writes.Clear();

            Assert.IsTrue(r.Unmark(0, "G", out var reply));

            Assert.AreEqual("Unmarked step 1: Step keys", reply);
            Assert.AreEqual(new DetectorWrite("QuestTracker:G:keys:mark", EraseFirst: true, Update: false), r.Writes.Single(), "erase only");
            Assert.AreEqual(QuestStepState.Current, r.Eval().Steps[0].State);
        }

        [TestMethod]
        public void Unmark_AStepThatIsNotMarked_Refused()
        {
            var r = new Rig(Aviator());

            AssertRefused(r, r.Unmark(0, "G", out var reply), reply, "not marked");
        }

        [TestMethod]
        public void Unmark_AStaleMarkFromAnEarlierRun_IsNotAMark_Refused()
        {
            var r = new Rig(Aviator(resetOn: "Reset"));
            r.Facts.Stamp("Reset", 1, 2000).Stamp("QuestTracker:G:keys:mark", 1, 1000);

            AssertRefused(r, r.Unmark(0, "G", out var reply), reply, "not marked");
        }

        [TestMethod]
        public void Unmark_WhileTheStepIsAlsoDoneOnItsOwn_Refused()
        {
            var r = new Rig(Aviator());
            Assert.IsTrue(r.Mark(0, "G", out _));
            r.Writes.Clear();
            r.Facts.Items(500, 4); // the player picked the keys up after all

            AssertRefused(r, r.Unmark(0, "G", out var reply), reply, "done on its own");
            Assert.IsTrue(r.Facts.HasQuest("QuestTracker:G:keys:mark"), "the row stays");
        }

        [TestMethod]
        public void Unmark_ForAnotherGuide_NotTracking_Latched_Complete_OutOfRange_NonMarkable_Refused()
        {
            var r = new Rig(Aviator());
            Assert.IsTrue(r.Mark(0, "G", out _));
            r.Writes.Clear();

            AssertRefused(r, r.Unmark(0, "Other", out var reply), reply, "different quest");
            AssertRefused(r, r.Unmark(9, "G", out reply), reply, "no step 10");
            AssertRefused(r, r.Unmark(1, "G", out reply), reply, "not marked");

            r.Primary = "v1|G|done";
            AssertRefused(r, r.Unmark(0, "G", out reply), reply, "already complete");

            r.Primary = null;
            AssertRefused(r, r.Unmark(0, "G", out reply), reply, "not tracking");
        }

        // ------------------------------------------------------------------ chat

        [TestMethod]
        public void Next_ShowsAHintOnMarkableAndMarkedSteps_AndOnNoOther()
        {
            var r = new Rig(Aviator());

            r.Run("next");
            CollectionAssert.AreEqual(new[]
            {
                "Drudge Aviator",
                "[>] Step keys (mark with /quest mark 1)",
                "[ ] Step gate",
                "[ ] Step bonus (optional)",
                "[ ] Step boss",
            }, r.Said);

            r.Said.Clear();
            r.Run("mark", "1");
            r.Said.Clear();
            r.Run("next");

            CollectionAssert.AreEqual(new[]
            {
                "Drudge Aviator",
                "[x] Step keys (marked; undo with /quest unmark 1)",
                "[>] Step gate",
                "[ ] Step bonus (optional)",
                "[ ] Step boss",
            }, r.Said);

            // once the gate is done the keys step is done by carry: no unmark hint, and the optional step is reachable
            r.Said.Clear();
            r.Facts.Stamp("GateOpened");
            r.Run("next");

            CollectionAssert.AreEqual(new[]
            {
                "Drudge Aviator",
                "[x] Step keys",
                "[x] Step gate",
                "[ ] Step bonus (optional) (mark with /quest mark 3)",
                "[>] Step boss",
            }, r.Said);
        }

        [TestMethod]
        public void MarkCommand_MarksAndResyncs_AndSaysWhatItDid()
        {
            var r = new Rig(Aviator());

            r.Run("mark", "1");

            CollectionAssert.AreEqual(new[] { "Marked step 1 done: Step keys" }, r.Said);
            Assert.AreEqual(1, r.Resyncs);
            Assert.IsTrue(r.Facts.HasQuest("QuestTracker:G:keys:mark"));

            r.Said.Clear();
            r.Run("unmark", " 1 ");

            CollectionAssert.AreEqual(new[] { "Unmarked step 1: Step keys" }, r.Said);
            Assert.AreEqual(2, r.Resyncs);
            Assert.IsFalse(r.Facts.HasQuest("QuestTracker:G:keys:mark"));
        }

        [TestMethod]
        public void MarkCommand_ARefusal_SaysWhy_AndDoesNotResync()
        {
            var r = new Rig(Aviator());

            r.Run("mark", "2");

            StringAssert.Contains(r.Said.Single(), "cannot be marked by hand");
            Assert.AreEqual(0, r.Resyncs);
            Assert.AreEqual(0, r.Writes.Count);
        }

        [TestMethod]
        public void MarkCommand_NeedsAStepNumber()
        {
            var r = new Rig(Aviator());

            foreach (var arg in new[] { "", "x", "0", "-1", "1.5" })
            {
                r.Said.Clear();
                r.Run("mark", arg);
                StringAssert.StartsWith(r.Said.Single(), "Usage: /quest mark", arg);
            }

            r.Said.Clear();
            r.Run("unmark", "");
            StringAssert.StartsWith(r.Said.Single(), "Usage: /quest unmark");
            Assert.AreEqual(0, r.Writes.Count);
        }

        [TestMethod]
        public void Usage_ListsMarkAndUnmark()
        {
            StringAssert.Contains(QuestTrackerCommandService.Usage, "/quest mark <n>");
            StringAssert.Contains(QuestTrackerCommandService.Usage, "/quest unmark <n>");

            var r = new Rig(Aviator());
            r.Run("nonsense");
            Assert.AreEqual(QuestTrackerCommandService.Usage, r.Said.Single());
        }

        [TestMethod]
        public void MarkCommand_IsGatedOnTheKillSwitch()
        {
            var r = new Rig(Aviator());
            var env = r.Env();
            QuestTrackerCommandService.Run(new QuestTrackerCommandEnvironment
            {
                Facts = env.Facts, ReadPrimary = env.ReadPrimary, WritePrimary = env.WritePrimary, Say = env.Say,
                Enabled = () => false, Catalog = env.Catalog, ApplyWrites = env.ApplyWrites,
            }, "mark", "1");

            CollectionAssert.AreEqual(new[] { "The quest tracker is turned off." }, r.Said);
            Assert.AreEqual(0, r.Writes.Count);
        }

        [TestMethod]
        public void DoneCommand_IsUnchanged_ForAManualFinishGuide()
        {
            var g = Guide("W", new[] { Step("a", Stamp("WA")), Step("b", Manual()) }, complete: Manual(), title: "Walk About");
            var r = new Rig(g, primary: "v1|W");

            r.Run("done");

            Assert.AreEqual("v1|W|done", r.Primary);
            CollectionAssert.AreEqual(new[] { "Walk About marked complete." }, r.Said);
        }
    }
}
