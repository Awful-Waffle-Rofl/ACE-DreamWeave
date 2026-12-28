using System.Collections.Generic;
using System.Linq;

using ACE.Server.Managers;
using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>The web half of the step marks: request ops 6 and 7 through the feed, the Markable and Marked bits it sends, and the dirty hook on a mark row.</summary>
    [TestClass]
    public class QuestTrackerMarkFeedTests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private static QuestGuide Aviator()
            => Guide("G", new[]
            {
                Bypass("keys", Item(500, 4)),
                Step("gate", Stamp("GateOpened")),
                Step("bonus", Stamp("BonusDone"), optional: true),
                Step("boss", Stamp("BossDead")),
            }, complete: Stamp("BossDead"), title: "Drudge Aviator");

        private static FeedRig Rig(List<string> said = null)
            => new FeedRig(say: said == null ? null : said.Add) { Catalog = Catalog(Aviator()), Primary = "v1|G" };

        private static QuestTrackerRequest Mark(int step, string id = "G") => new(QuestTrackerOp.MarkStep, (ushort)step, id);

        private static QuestTrackerRequest Unmark(int step, string id = "G") => new(QuestTrackerOp.UnmarkStep, (ushort)step, id);

        [TestMethod]
        public void TheTracker_CarriesMarkableOnTheStepAMarkWouldTick()
        {
            var rig = Rig();
            rig.Tick();

            var steps = rig.Decode().Steps;
            Assert.AreEqual(QuestStepFlags.Markable, steps[0].Flags);
            Assert.AreEqual((QuestStepFlags)0, steps[1].Flags);
        }

        [TestMethod]
        public void MarkOp_TicksTheStep_AnswersWithMarked_AndSaysSo()
        {
            var said = new List<string>();
            var rig = Rig(said);
            rig.Tick();

            rig.Feed.HandleRequest(Mark(0));
            rig.Tick(10);

            Assert.AreEqual("QuestTracker:G:keys:mark", rig.Writes.Single().Stamp);
            var d = rig.Decode();
            Assert.AreEqual(QuestStepState.Done, d.Steps[0].State);
            Assert.AreEqual(QuestStepFlags.Marked, d.Steps[0].Flags, "the client may offer Unmark; Markable is gone");
            Assert.AreEqual(1, d.Current);
            StringAssert.StartsWith(said.Single(), "Marked step 1 done");
        }

        [TestMethod]
        public void UnmarkOp_RemovesTheMark_AndTheTrackerGoesBack()
        {
            var said = new List<string>();
            var rig = Rig(said);
            rig.Tick();
            rig.Feed.HandleRequest(Mark(0));
            rig.Tick(10);

            rig.Feed.HandleRequest(Unmark(0));
            rig.Tick(10);

            var d = rig.Decode();
            Assert.AreEqual(QuestStepState.Current, d.Steps[0].State);
            Assert.AreEqual(QuestStepFlags.Markable, d.Steps[0].Flags);
            Assert.IsFalse(rig.Facts.HasQuest("QuestTracker:G:keys:mark"));
            StringAssert.StartsWith(said.Last(), "Unmarked step 1");
        }

        [TestMethod]
        public void AStaleClick_ForAnotherGuide_IsRefused_WithATrackerUpdate_AndAChatLine()
        {
            var said = new List<string>();
            var rig = Rig(said);
            rig.Tick();
            var before = rig.Sent.Count;

            rig.Feed.HandleRequest(Mark(0, "SomethingElse"));
            rig.Tick(10);

            Assert.AreEqual(0, rig.Writes.Count);
            Assert.AreEqual(before + 1, rig.Sent.Count, "a Tracker update answers the refusal");
            Assert.AreEqual(QuestStepState.Current, rig.Decode().Steps[0].State);
            StringAssert.Contains(said.Single(), "different quest");

            rig.Feed.HandleRequest(Unmark(0, ""));
            rig.Tick(10);
            Assert.AreEqual(0, rig.Writes.Count);
        }

        [TestMethod]
        public void AMarkOnAStepThatIsNotMarkable_OrNotReachable_IsRefused()
        {
            var said = new List<string>();
            var rig = Rig(said);
            rig.Tick();

            rig.Feed.HandleRequest(Mark(1)); // a plain required step
            rig.Feed.HandleRequest(Mark(2)); // optional, behind the undone keys step
            rig.Feed.HandleRequest(Mark(40)); // outside the guide

            Assert.AreEqual(0, rig.Writes.Count);
            Assert.AreEqual(3, said.Count);
        }

        [TestMethod]
        public void AMarkRowChange_MarksTheFeedDirty_ButARowOfAnotherStepDoesNot()
        {
            var rig = Rig();
            rig.Tick();
            Assert.IsFalse(rig.Feed.IsDirty);

            rig.Feed.OnQuestChanged("QuestTracker:G:gate:mark");
            Assert.IsFalse(rig.Feed.IsDirty, "the gate step is not markable: no mark row of it is watched");

            rig.Feed.OnQuestChanged("QuestTracker:G:keys:mark");
            Assert.IsTrue(rig.Feed.IsDirty, "a mark row refreshes the feed");

            rig.Tick(300);
            Assert.IsFalse(rig.Feed.IsDirty);

            rig.Feed.OnQuestChanged("QuestTracker:G:bonus:mark");
            Assert.IsTrue(rig.Feed.IsDirty, "an optional step's too");
        }

        [TestMethod]
        public void AMarkWrittenByTheFeed_IsSeenByTheNextEvaluation_WithoutAnyOtherTrigger()
        {
            var rig = Rig();
            rig.Tick();

            // the request answers with a forced resync; a mark row written elsewhere (an emote, a second path) is picked up through the hook
            rig.Facts.Stamp("QuestTracker:G:keys:mark");
            rig.Feed.OnQuestChanged("QuestTracker:G:keys:mark");
            rig.Tick(300);

            Assert.AreEqual(QuestStepState.Done, rig.Decode().Steps[0].State);
            Assert.AreEqual(QuestStepFlags.Marked, rig.Decode().Steps[0].Flags);
        }

        [TestMethod]
        public void WhileTheKillSwitchIsOff_AMarkRequestIsAnsweredWithDisabled_AndWritesNothing()
        {
            var rig = Rig();
            rig.Tick();
            rig.Enabled = false;

            rig.Feed.HandleRequest(Mark(0));
            rig.Tick(10);

            Assert.AreEqual(0, rig.Writes.Count);
            Assert.AreEqual(2, rig.Last[4], "kind 2: Disabled");
        }
    }
}
