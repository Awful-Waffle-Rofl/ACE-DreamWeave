using System.Collections.Generic;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>/quest done: the manual finish. Over fakes, like QuestTrackerCommandTests; the primary value is the persisted string.</summary>
    [TestClass]
    public class QuestTrackerDoneCommandTests
    {
        private sealed class Rig
        {
            public readonly List<string> Said = new();
            public readonly FakeTrackerFacts Facts = new() { Level = 10, NowUnix = 1_000_000 };
            public string Primary;
            public int Resyncs;
            public bool Web = true;
            public QuestGuideCatalog Catalog = QuestGuideCatalog.Empty;

            public void Run(string sub, string arg = "")
                => QuestTrackerCommandService.Run(new QuestTrackerCommandEnvironment
                {
                    Facts = Facts,
                    ReadPrimary = () => Primary,
                    WritePrimary = v => Primary = v,
                    Say = Said.Add,
                    ResyncFeed = Web ? () => Resyncs++ : null,
                    Enabled = () => true,
                    Catalog = () => Catalog,
                    NowUnix = () => (uint)Facts.NowUnix,
                }, sub, arg);

            public QuestEvaluation Eval(string id)
            {
                QuestTrackerPrimary.Parse(Primary, out _, out var latched);
                return QuestTrackerEvaluator.Evaluate(Catalog.Get(id), Facts, latched);
            }
        }

        private static QuestGuide ManualGuide(string id = "Walk", string resetOn = null)
            => Guide(id, new[] { Step("a", Stamp(id + "A")), Step("b", Manual()) }, complete: Manual(), resetOn: resetOn, title: "Walk About");

        private static QuestGuide StampGuide(string id = "Stamped")
            => Guide(id, new[] { Step("a", Stamp(id + "A")) }, complete: Stamp(id + "Done"), title: "Stamped Quest");

        [TestMethod]
        public void Done_OnManualFinishGuide_LatchesAndReportsComplete()
        {
            var r = new Rig { Primary = "v1|Walk", Catalog = Catalog(ManualGuide()) };
            Assert.IsFalse(r.Eval("Walk").Complete);

            r.Run("done");

            Assert.AreEqual("v1|Walk|done", r.Primary);
            Assert.IsTrue(r.Eval("Walk").Complete);
            Assert.AreEqual(1, r.Resyncs);
            StringAssert.Contains(r.Said.Single(), "marked complete");
        }

        [TestMethod]
        public void Done_ForADesktopPlayer_WithNoFeed_StillLatches()
        {
            var r = new Rig { Web = false, Primary = "v1|Walk", Catalog = Catalog(ManualGuide()) };

            r.Run("done");

            Assert.AreEqual("v1|Walk|done", r.Primary);
            Assert.AreEqual(0, r.Resyncs);
            StringAssert.Contains(r.Said.Single(), "marked complete");
        }

        [TestMethod]
        public void Done_Twice_SecondSaysAlreadyComplete_AndChangesNothing()
        {
            var r = new Rig { Primary = "v1|Walk", Catalog = Catalog(ManualGuide()) };

            r.Run("done");
            r.Run("done");

            Assert.AreEqual("v1|Walk|done", r.Primary);
            Assert.AreEqual(1, r.Resyncs);
            StringAssert.Contains(r.Said[1], "already complete");
        }

        [TestMethod]
        public void Done_OnStampFinishGuide_Refuses_AndWritesNothing()
        {
            var r = new Rig { Primary = "v1|Stamped", Catalog = Catalog(StampGuide()) };

            r.Run("done");

            Assert.AreEqual("v1|Stamped", r.Primary);
            Assert.AreEqual(0, r.Resyncs);
            StringAssert.Contains(r.Said.Single(), "finishes on its own");
            Assert.IsFalse(r.Eval("Stamped").Complete);
        }

        [TestMethod]
        public void Done_OnStampFinishGuide_AlreadyCompleteByStamp_SaysSo()
        {
            var r = new Rig { Primary = "v1|Stamped", Catalog = Catalog(StampGuide()) };
            r.Facts.Stamp("StampedDone", 1, 999_000);

            r.Run("done");

            Assert.AreEqual("v1|Stamped", r.Primary);
            StringAssert.Contains(r.Said.Single(), "already complete");
        }

        [TestMethod]
        public void Done_WithNothingTracked_SaysSo()
        {
            var r = new Rig { Catalog = Catalog(ManualGuide()) };

            r.Run("done");

            Assert.IsNull(r.Primary);
            Assert.AreEqual(0, r.Resyncs);
            StringAssert.Contains(r.Said.Single(), "not tracking");
        }

        [TestMethod]
        public void Done_WhenGuideIsGoneFromTheCatalog_SaysSo_AndWritesNothing()
        {
            var r = new Rig { Primary = "v1|Gone", Catalog = Catalog(ManualGuide()) };

            r.Run("done");

            Assert.AreEqual("v1|Gone", r.Primary);
            StringAssert.Contains(r.Said.Single(), "no longer in the quest guides");
        }

        [TestMethod]
        public void Done_LatchPersistsAcrossRelog_AndAcrossDesktopLatchChecks()
        {
            var first = new Rig { Primary = "v1|Walk", Catalog = Catalog(ManualGuide()) };
            first.Run("done");

            // A relog keeps only the persisted string; a fresh session reads it back.
            var second = new Rig { Primary = first.Primary, Catalog = first.Catalog };

            Assert.IsTrue(second.Eval("Walk").Complete);
            Assert.IsNull(QuestTrackerDesktopLatch.Latched(second.Primary, second.Catalog, second.Facts), "already latched: nothing to write");
            second.Run("next");
            Assert.AreEqual("v1|Walk|done", second.Primary);
            StringAssert.Contains(second.Said[0], "(complete)");
        }

        [TestMethod]
        public void Done_RepeatGuide_ReTrackingClearsTheLatch_SoTheNextRunStartsOpen()
        {
            var r = new Rig { Primary = "v1|Walk", Catalog = Catalog(ManualGuide(resetOn: "WalkReset")) };
            r.Run("done");
            Assert.IsTrue(r.Eval("Walk").Complete);

            r.Run("track", "Walk");

            Assert.AreEqual("v1|Walk", r.Primary);
            Assert.IsFalse(r.Eval("Walk").Complete);

            r.Run("done");
            Assert.AreEqual("v1|Walk|done", r.Primary);
            Assert.IsTrue(r.Eval("Walk").Complete);
        }

        [TestMethod]
        public void Done_UsageLineNamesDone_AndLinesStayShort()
        {
            var r = new Rig { Primary = "v1|Walk", Catalog = Catalog(ManualGuide()) };

            r.Run("bogus");
            r.Run("done");

            StringAssert.Contains(r.Said[0], "/quest done");
            Assert.IsTrue(r.Said.All(l => l.Length < 255));
        }
    }
}
