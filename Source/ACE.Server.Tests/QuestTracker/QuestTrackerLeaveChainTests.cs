using System.Collections.Generic;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>The leave check with a <c>next: {on: leave}</c> chain: the next guide is tracked in place of clearing the primary.</summary>
    [TestClass]
    public class QuestTrackerLeaveChainTests
    {
        private const ushort Inside = 0x7202;
        private const ushort Holtburg = 0xA9B4;
        private const ushort Elsewhere = 0x1234;

        private static QuestGuide Ac(QuestGuideNextOn on = QuestGuideNextOn.Leave)
            => Guide("Ac", new[] { Step("s", Stamp("AcStep")) }, complete: Stamp("AcDone"), title: "Training Academy",
                sets: new() { ["academy"] = new ushort[] { Inside }, ["holtburg"] = new ushort[] { Holtburg } }, untrackOnLeave: "academy",
                next: new QuestGuideNext(on, new[] { new QuestGuideNextCandidate("PH", "holtburg") }));

        private static QuestGuide Ph(int? levelMin = 1)
            => Guide("PH", new[] { Step("s", Stamp("PhStep")) }, complete: Stamp("PhDone"), title: "Pathwarden (Holtburg)", levelMin: levelMin);

        private sealed class Rig
        {
            public string Primary = "v1|Ac";
            public readonly List<string> Said = new();
            public readonly List<string> Tracked = new();
            public int Cleared;
            public int Resyncs;
            public int Level = 5;
            public bool Chain = true;
            public readonly QuestTrackerLeave Watch = new();
            public QuestGuideCatalog Catalog = Catalog(Ac(), Ph());
            public FakeTrackerFacts Facts = new();

            public bool Tick(ushort landblock) => Watch.Tick(landblock, new QuestTrackerLeave.Environment
            {
                ReadPrimary = () => Primary,
                ClearPrimary = () => { Cleared++; Primary = null; },
                Next = (g, lb) => Chain ? QuestTrackerChain.NextPrimary(g, QuestGuideNextOn.Leave, lb, Catalog, Facts) : null,
                TrackNext = v => { Tracked.Add(v); Primary = v; },
                Level = () => Level,
                Say = Said.Add,
                Resync = () => Resyncs++,
                Catalog = () => Catalog,
                Enabled = () => true,
            });
        }

        [TestMethod]
        public void LeavingALatchedGuide_ForAChainTarget_TracksIt_AndReportsTheFinish()
        {
            var r = new Rig { Primary = "v1|Ac|done" };
            r.Tick(Inside);

            Assert.IsTrue(r.Tick(Holtburg));

            CollectionAssert.AreEqual(new[] { "v1|PH" }, r.Tracked);
            Assert.AreEqual("v1|PH", r.Primary);
            Assert.AreEqual(0, r.Cleared, "the chain replaces the primary; it is not cleared first");
            Assert.AreEqual(1, r.Resyncs);
            CollectionAssert.AreEqual(new[] { "Training Academy complete. Now tracking: Pathwarden (Holtburg)." }, r.Said);
        }

        [TestMethod]
        public void LeavingAnUnfinishedGuide_Chains_WithoutClaimingAFinish()
        {
            var r = new Rig();

            Assert.IsTrue(r.Tick(Holtburg));

            Assert.AreEqual("v1|PH", r.Primary);
            CollectionAssert.AreEqual(new[] { "Now tracking: Pathwarden (Holtburg)." }, r.Said);
        }

        [TestMethod]
        public void AnUnderLevelTarget_StillChains_AndTheLevelWarningFollows()
        {
            var r = new Rig { Catalog = Catalog(Ac(), Ph(levelMin: 10)), Level = 3 };

            r.Tick(Holtburg);

            Assert.AreEqual("v1|PH", r.Primary);
            Assert.AreEqual(2, r.Said.Count);
            Assert.AreEqual("Pathwarden (Holtburg) is meant for level 10+. You can start it now, but it will be dangerous.", r.Said[1]);
        }

        [TestMethod]
        public void NoCandidateForTheLandblock_ClearsAsBefore()
        {
            var r = new Rig();

            Assert.IsTrue(r.Tick(Elsewhere));

            Assert.IsNull(r.Primary);
            Assert.AreEqual(1, r.Cleared);
            Assert.AreEqual(0, r.Tracked.Count);
            Assert.AreEqual("Training Academy: no longer tracked (left the area).", r.Said.Single());
        }

        [TestMethod]
        public void TheChainTargetAlreadyFinished_ClearsAsBefore()
        {
            var r = new Rig();
            r.Facts.Stamp("PhDone");

            Assert.IsTrue(r.Tick(Holtburg));

            Assert.IsNull(r.Primary);
            Assert.AreEqual("Training Academy: no longer tracked (left the area).", r.Said.Single());
        }

        [TestMethod]
        public void WithoutTheChainDelegates_OrWithTheSettingOff_ClearsAsBefore()
        {
            var off = new Rig { Chain = false };
            off.Tick(Holtburg);
            Assert.IsNull(off.Primary, "Next returns null while the setting is off");
            Assert.AreEqual(1, off.Cleared);

            var primary = "v1|Ac";
            var said = new List<string>();
            var legacy = new QuestTrackerLeave().Tick(Holtburg, new QuestTrackerLeave.Environment
            {
                ReadPrimary = () => primary, ClearPrimary = () => primary = null, Say = said.Add, Catalog = () => Catalog(Ac(), Ph()), Enabled = () => true,
            });

            Assert.IsTrue(legacy);
            Assert.IsNull(primary, "an environment with no Next behaves as it always did");
            Assert.AreEqual("Training Academy: no longer tracked (left the area).", said.Single());
        }

        [TestMethod]
        public void ACompleteChain_DoesNotFireOnLeave()
        {
            var r = new Rig { Catalog = Catalog(Ac(QuestGuideNextOn.Complete), Ph()) };

            r.Tick(Holtburg);

            Assert.IsNull(r.Primary);
            Assert.AreEqual(0, r.Tracked.Count);
        }

        [TestMethod]
        public void InsideTheSet_NeverChains()
        {
            var r = new Rig();

            Assert.IsFalse(r.Tick(Inside));
            Assert.AreEqual("v1|Ac", r.Primary);
            Assert.AreEqual(0, r.Tracked.Count);
        }

        [TestMethod]
        public void AnotherPrimary_IsLeftAlone()
        {
            var r = new Rig { Primary = "v1|PH" };

            Assert.IsFalse(r.Tick(Elsewhere));
            Assert.AreEqual("v1|PH", r.Primary);
            Assert.AreEqual(0, r.Tracked.Count);
        }
    }
}
