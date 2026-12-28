using ACE.Server.Managers;
using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>A detector's derived row must reach the web feed and the retail latch like any stamp the guide reads.</summary>
    [TestClass]
    public class QuestTrackerDetectorHookTests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private static QuestGuide G() => Guide("G", new[] { Step("a", Stamp("Authored")), Step("b", KillDet(3, 5)) }, complete: AllSteps());

        [TestMethod]
        public void ADerivedStampChange_MarksTheFeedDirty_AndAnUnrelatedOneDoesNot()
        {
            var rig = new FeedRig { Catalog = Catalog(G()), Primary = "v1|G" };
            rig.Tick();
            Assert.IsFalse(rig.Feed.IsDirty);

            rig.Feed.OnQuestChanged("QuestTracker:G:other");
            rig.Feed.OnQuestChanged("QuestTracker:Other:b");
            Assert.IsFalse(rig.Feed.IsDirty, "another step or another guide's row");

            rig.Feed.OnQuestChanged("QuestTracker:G:b");
            Assert.IsTrue(rig.Feed.IsDirty);
        }

        [TestMethod]
        public void ABulkErase_ThatIncludesADerivedStamp_MarksTheFeedDirty()
        {
            var rig = new FeedRig { Catalog = Catalog(G()), Primary = "v1|G" };
            rig.Tick();

            rig.Feed.OnQuestsChanged(new[] { "Unrelated", "QuestTracker:G:b" });

            Assert.IsTrue(rig.Feed.IsDirty);
        }

        [TestMethod]
        public void ADerivedKillRow_ReachesTheWebFeed_AsAHaveOverNeedCounter()
        {
            var rig = new FeedRig { Catalog = Catalog(G()), Primary = "v1|G" };
            rig.Facts.Stamp("Authored").Stamp("QuestTracker:G:b", solves: 2);
            rig.Tick();

            var step = rig.Decode().Steps[1];
            Assert.AreEqual(QuestStepState.Current, step.State);
            Assert.AreEqual((ushort)2, step.Have);
            Assert.AreEqual((ushort)3, step.Need);
            Assert.IsTrue((step.Flags & QuestStepFlags.Counter) != 0);
        }

        [TestMethod]
        public void TheLastDetectedStep_LatchesTheGuide_ThroughAllSteps()
        {
            var rig = new FeedRig { Catalog = Catalog(G()), Primary = "v1|G" };
            rig.Facts.Stamp("Authored").Stamp("QuestTracker:G:b", solves: 3);
            rig.Tick();

            Assert.AreEqual("v1|G|done", rig.Primary);
            Assert.IsTrue((rig.Decode().Flags & QuestBlockFlags.Complete) != 0);
        }

        [TestMethod]
        public void TheRetailLatch_WatchesADerivedStamp_AndLatchesAnAllStepsGuide()
        {
            var catalog = Catalog(G());
            var facts = new FakeTrackerFacts().Stamp("Authored").Stamp("QuestTracker:G:b", solves: 3);

            Assert.IsTrue(QuestTrackerDesktopLatch.Watches("v1|G", catalog, "QuestTracker:G:b"));
            Assert.IsFalse(QuestTrackerDesktopLatch.Watches("v1|G", catalog, "QuestTracker:G:zzz"));
            Assert.AreEqual("v1|G|done", QuestTrackerDesktopLatch.Latched("v1|G", catalog, facts));
        }
    }
}
