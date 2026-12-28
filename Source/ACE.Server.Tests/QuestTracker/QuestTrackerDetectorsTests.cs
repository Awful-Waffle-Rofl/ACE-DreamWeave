using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>The pure detector planner: which registry writes a kill, a place or a hand-in earns, and which rows a re-track drops.</summary>
    [TestClass]
    public class QuestTrackerDetectorsTests
    {
        private const ushort Dungeon = 0x1234;

        private static readonly DetectorTrigger InDungeon = new DetectorTrigger.Enter(Dungeon, 0);

        private static System.Collections.Generic.Dictionary<string, System.Collections.Generic.IReadOnlyList<ushort>> Sets()
            => new() { ["dungeon"] = new ushort[] { Dungeon } };

        /// <summary>greet (stamp) -> enter -> kill 3 of 100/101 -> hand in 200 to 300.</summary>
        private static QuestGuide Chain(string resetOn = null, int realm = 0, QuestCondition complete = null)
            => Guide("G", new[]
            {
                Step("greet", Stamp("Greeted")),
                Step("enter", EnterDet("dungeon")),
                Step("kill", KillDet(3, 100, 101)),
                Step("turnin", HandInDet(new[] { 200 }, new[] { 300 })),
            }, complete: complete, resetOn: resetOn, sets: Sets(), realm: realm);

        private static string[] Stamps(System.Collections.Generic.IReadOnlyList<DetectorWrite> writes) => writes.Select(w => w.Stamp).ToArray();

        // ------------------------------------------------------------------ reachability

        [TestMethod]
        public void ALaterStep_IsNotWritten_WhileAnEarlierRequiredStepIsCurrent()
        {
            var g = Chain();

            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, new FakeTrackerFacts(), false, InDungeon).Count, "the greeting is still current");
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, new FakeTrackerFacts(), false, new DetectorTrigger.Kill(100)).Count);
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, new FakeTrackerFacts(), false, new DetectorTrigger.HandIn(200, 300)).Count);
        }

        [TestMethod]
        public void TheCurrentStep_IsWritten()
        {
            var plan = QuestTrackerDetectors.Plan(Chain(), new FakeTrackerFacts().Stamp("Greeted"), false, InDungeon);

            CollectionAssert.AreEqual(new[] { "QuestTracker:G:enter" }, Stamps(plan));
            Assert.IsFalse(plan[0].EraseFirst);
            Assert.IsTrue(plan[0].Update);
        }

        [TestMethod]
        public void AnOptionalStepBeforeTheCurrentOne_IsWritten_AndDoesNotBlockLaterOnes()
        {
            var g = Guide("G", new[]
            {
                Step("shortcut", EnterDet("dungeon"), optional: true),
                Step("main", KillDet(2, 100)),
            }, sets: Sets());

            CollectionAssert.AreEqual(new[] { "QuestTracker:G:shortcut" }, Stamps(QuestTrackerDetectors.Plan(g, new FakeTrackerFacts(), false, InDungeon)));
            CollectionAssert.AreEqual(new[] { "QuestTracker:G:main" }, Stamps(QuestTrackerDetectors.Plan(g, new FakeTrackerFacts(), false, new DetectorTrigger.Kill(100))),
                "an undone optional step does not hold back the required one after it");
        }

        [TestMethod]
        public void ARequiredManualStep_DoesNotBlockTheDetectorsBehindIt()
        {
            // a manual step is passed only when a later step is done, so a gate that waited for it would stop every detector after it
            var g = Guide("G", new[] { Step("talk", Manual()), Step("enter", EnterDet("dungeon")) }, sets: Sets());

            CollectionAssert.AreEqual(new[] { "QuestTracker:G:enter" }, Stamps(QuestTrackerDetectors.Plan(g, new FakeTrackerFacts(), false, InDungeon)));
        }

        [TestMethod]
        public void ARequiredDetectorStep_StillBlocksTheOnesBehindIt_EvenWithAManualStepBetween()
        {
            var g = Guide("G", new[] { Step("enter", EnterDet("dungeon")), Step("talk", Manual()), Step("kill", KillDet(2, 100)) }, sets: Sets());

            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, new FakeTrackerFacts(), false, new DetectorTrigger.Kill(100)).Count);
        }

        [TestMethod]
        public void ADoneStep_IsNotWrittenAgain()
        {
            var g = Chain();
            var facts = new FakeTrackerFacts().Stamp("Greeted").Stamp("QuestTracker:G:enter").Stamp("QuestTracker:G:kill", solves: 3);

            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.Kill(100)).Count, "the counter is full: more kills write nothing");
        }

        // ------------------------------------------------------------------ enter, kill and hand-in

        [TestMethod]
        public void Enter_IsIdempotent_OnceTheRowIsHeldInThisRun()
        {
            var g = Chain();
            var facts = new FakeTrackerFacts().Stamp("Greeted");

            Assert.AreEqual(1, QuestTrackerDetectors.Plan(g, facts, false, InDungeon).Count);

            // the row exists but the step is not otherwise done (an AllOf with a stamp): still no second write
            var both = Guide("G", new[] { Step("e", All(EnterDet("dungeon"), Stamp("Other"))) }, sets: Sets());
            var held = new FakeTrackerFacts().Stamp("QuestTracker:G:e");

            Assert.AreEqual(0, QuestTrackerDetectors.Plan(both, held, false, InDungeon).Count);
        }

        [TestMethod]
        public void Enter_OnAnotherLandblock_WritesNothing()
        {
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(Chain(), new FakeTrackerFacts().Stamp("Greeted"), false, new DetectorTrigger.Enter(0x9999, 0)).Count);
        }

        [TestMethod]
        public void Kill_WritesForEveryListedWcid_AndNotForOthers()
        {
            var g = Chain();
            var facts = new FakeTrackerFacts().Stamp("Greeted").Stamp("QuestTracker:G:enter");

            CollectionAssert.AreEqual(new[] { "QuestTracker:G:kill" }, Stamps(QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.Kill(100))));
            CollectionAssert.AreEqual(new[] { "QuestTracker:G:kill" }, Stamps(QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.Kill(101))));
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.Kill(102)).Count);
        }

        [TestMethod]
        public void Kill_WritesOnEveryMatchingKill_UntilTheCounterIsFull()
        {
            var g = Chain();
            var facts = new FakeTrackerFacts().Stamp("Greeted").Stamp("QuestTracker:G:enter").Stamp("QuestTracker:G:kill", solves: 2);

            var plan = QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.Kill(100));

            Assert.AreEqual(1, plan.Count, "a held counter row is incremented, not skipped");
            Assert.IsFalse(plan[0].EraseFirst);
        }

        [TestMethod]
        public void HandIn_NeedsTheItemAndTheNpc()
        {
            var g = Chain();
            var facts = new FakeTrackerFacts().Stamp("Greeted").Stamp("QuestTracker:G:enter").Stamp("QuestTracker:G:kill", solves: 3);

            CollectionAssert.AreEqual(new[] { "QuestTracker:G:turnin" }, Stamps(QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.HandIn(200, 300))));
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.HandIn(200, 999)).Count, "wrong npc");
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.HandIn(201, 300)).Count, "wrong item");
        }

        // ------------------------------------------------------------------ latch, completion, runs, realm

        [TestMethod]
        public void ALatchedGuide_DoesNothing()
        {
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(Chain(), new FakeTrackerFacts().Stamp("Greeted"), latched: true, InDungeon).Count);
        }

        [TestMethod]
        public void ACompleteGuide_DoesNothing()
        {
            var g = Chain(complete: Stamp("AllDone"));

            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, new FakeTrackerFacts().Stamp("Greeted").Stamp("AllDone"), false, InDungeon).Count);
        }

        [TestMethod]
        public void AStaleRow_IsErasedFirst_ForEnterAndForKill()
        {
            var g = Chain(resetOn: "RunStart");
            var facts = new FakeTrackerFacts()
                .Stamp("RunStart", last: 2_000).Stamp("Greeted", last: 2_000)
                .Stamp("QuestTracker:G:enter", last: 1_000);

            var enter = QuestTrackerDetectors.Plan(g, facts, false, InDungeon);
            Assert.AreEqual(1, enter.Count);
            Assert.IsTrue(enter[0].EraseFirst, "the enter row is from the previous run");

            facts.Stamp("QuestTracker:G:enter", last: 2_000).Stamp("QuestTracker:G:kill", solves: 2, last: 1_000);
            var kill = QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.Kill(100));
            Assert.AreEqual(1, kill.Count);
            Assert.IsTrue(kill[0].EraseFirst, "the counter restarts at one");
        }

        [TestMethod]
        public void ARowFromThisRun_IsNotErased()
        {
            var g = Chain(resetOn: "RunStart");
            var facts = new FakeTrackerFacts()
                .Stamp("RunStart", last: 2_000).Stamp("Greeted", last: 2_000).Stamp("QuestTracker:G:enter", last: 2_500)
                .Stamp("QuestTracker:G:kill", solves: 1, last: 2_600);

            Assert.IsFalse(QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.Kill(100))[0].EraseFirst);
        }

        [TestMethod]
        public void Enter_CountsOnlyInTheGuidesRealm_AndEveryInstanceOfItCounts()
        {
            var facts = new FakeTrackerFacts().Stamp("Greeted");

            Assert.AreEqual(0, QuestTrackerDetectors.Plan(Chain(realm: 1), facts, false, new DetectorTrigger.Enter(Dungeon, 0)).Count, "retail landblock, realm-1 guide");
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(Chain(realm: 0), facts, false, new DetectorTrigger.Enter(Dungeon, 1)).Count, "realm-1 landblock, retail guide");
            Assert.AreEqual(1, QuestTrackerDetectors.Plan(Chain(realm: 1), facts, false, new DetectorTrigger.Enter(Dungeon, 1)).Count);

            // the realm of a Position is its instance's realm field, so another instance of realm 1 is the same Realm value
            var a = new ACE.Entity.Position(0x12340100, 1, 2, 3, 0, 0, 0, 1, ACE.Entity.Position.InstanceIDFromVars(1, 0, false));
            var b = new ACE.Entity.Position(0x12340100, 1, 2, 3, 0, 0, 0, 1, ACE.Entity.Position.InstanceIDFromVars(1, 77, false));
            Assert.AreEqual(a.RealmID, b.RealmID);
            Assert.AreEqual(1, QuestTrackerDetectors.Plan(Chain(realm: 1), facts, false, new DetectorTrigger.Enter(Dungeon, b.RealmID)).Count);
        }

        [TestMethod]
        public void KillAndHandIn_IgnoreTheRealm()
        {
            var g = Chain(realm: 1);
            var facts = new FakeTrackerFacts().Stamp("Greeted").Stamp("QuestTracker:G:enter");

            Assert.AreEqual(1, QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.Kill(100)).Count);
        }

        [TestMethod]
        public void AGuideWithNoDetectors_PlansNothing_WithoutEvaluating()
        {
            var facts = new FakeTrackerFacts();
            var g = Guide("G", new[] { Step("a", Stamp("A")) });

            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.Kill(100)).Count);
            Assert.AreEqual(0, facts.HasQuestCalls.Count);
        }

        // ------------------------------------------------------------------ re-track

        private static string[] ErasedBy(string oldPrimary, string newPrimary, QuestGuide guide, FakeTrackerFacts facts)
        {
            var writes = QuestTrackerDetectors.RetrackErase(oldPrimary, newPrimary, Catalog(guide), facts);

            Assert.IsTrue(writes.All(w => w.EraseFirst && !w.Update), "a re-track only erases");
            return writes.Select(w => w.Stamp).OrderBy(s => s).ToArray();
        }

        [TestMethod]
        public void TrackingACompleteGuide_ErasesItsHeldDetectorRows()
        {
            var g = Chain(complete: Stamp("AllDone"));
            var facts = new FakeTrackerFacts().Stamp("AllDone").Stamp("QuestTracker:G:enter").Stamp("QuestTracker:G:kill", solves: 3);

            CollectionAssert.AreEqual(new[] { "QuestTracker:G:enter", "QuestTracker:G:kill" }, ErasedBy(null, "v1|G", g, facts), "only rows the character holds");
        }

        [TestMethod]
        public void TrackingAnUnfinishedGuide_ErasesNothing()
        {
            var g = Chain(complete: Stamp("AllDone"));
            var facts = new FakeTrackerFacts().Stamp("QuestTracker:G:enter");

            Assert.AreEqual(0, ErasedBy(null, "v1|G", g, facts).Length);
        }

        [TestMethod]
        public void TrackingAnAllStepsGuideWhoseLastStepIsDetected_Erases_SoItStartsAgain()
        {
            var g = Chain(complete: AllSteps());
            var facts = new FakeTrackerFacts().Stamp("QuestTracker:G:turnin").Stamp("QuestTracker:G:enter");

            CollectionAssert.AreEqual(new[] { "QuestTracker:G:enter", "QuestTracker:G:turnin" }, ErasedBy("v1|G|done", "v1|G", g, facts));
        }

        [TestMethod]
        public void LeavingALatchedGuide_ErasesItsRows_EvenWhenTheStampsAreGone()
        {
            var g = Chain(complete: Stamp("AllDone"));   // AllDone was erased by a retail hand-in, so the guide no longer evaluates complete
            var facts = new FakeTrackerFacts().Stamp("QuestTracker:G:enter");

            CollectionAssert.AreEqual(new[] { "QuestTracker:G:enter" }, ErasedBy("v1|G|done", null, g, facts), "untrack");
            CollectionAssert.AreEqual(new[] { "QuestTracker:G:enter" }, ErasedBy("v1|G|done", "v1|Other", g, facts), "another guide");
            CollectionAssert.AreEqual(new[] { "QuestTracker:G:enter" }, ErasedBy("v1|G|done", "v1|G", g, facts), "tracked again");
        }

        [TestMethod]
        public void LeavingALatchedAllStepsGuide_KeepsItsRows_BecauseTheyAreTheOnlyEvidenceItWasFinished()
        {
            var g = Chain(complete: AllSteps());
            var facts = new FakeTrackerFacts().Stamp("QuestTracker:G:enter").Stamp("QuestTracker:G:turnin");

            Assert.AreEqual(0, ErasedBy("v1|G|done", null, g, facts).Length, "untrack");
            Assert.AreEqual(0, ErasedBy("v1|G|done", "v1|Other", g, facts).Length, "another guide");
        }

        [TestMethod]
        public void ALatchedAllStepsGuide_StillReadsCompleteInTheQuestLog_AfterThePrimaryMovesOn()
        {
            var g = Chain(complete: AllSteps());
            var other = Guide("Other", new[] { Step("a", Stamp("A")) });
            var catalog = Catalog(g, other);
            var facts = new FakeTrackerFacts().Stamp("QuestTracker:G:enter").Stamp("QuestTracker:G:turnin");

            // the player untracks the finished guide for another one: apply exactly what the Player would erase
            foreach (var w in QuestTrackerDetectors.RetrackErase("v1|G|done", "v1|Other", catalog, facts))
                facts.Erase(w.Stamp);

            var entry = QuestTrackerLog.Entry(g, facts, "Other");

            Assert.IsTrue((entry.Flags & QuestLogFlags.Complete) != 0, "the rows survived, so the guide is still complete");
            Assert.IsTrue((entry.Flags & QuestLogFlags.Started) != 0);
        }

        [TestMethod]
        public void RewritingTheSameLatch_ErasesNothing()
        {
            var g = Chain(complete: Stamp("AllDone"));
            var facts = new FakeTrackerFacts().Stamp("QuestTracker:G:enter");

            Assert.AreEqual(0, ErasedBy("v1|G|done", "v1|G|done", g, facts).Length);
        }

        [TestMethod]
        public void TheFeedsOwnLatchWrite_ErasesNothing()
        {
            // the feed latches a guide it saw complete: the new value is the done latch, which must not drop the rows that finished it
            var g = Chain(complete: AllSteps());
            var facts = new FakeTrackerFacts().Stamp("QuestTracker:G:turnin");

            Assert.AreEqual(0, ErasedBy("v1|G", "v1|G|done", g, facts).Length);
        }

        [TestMethod]
        public void RetrackErase_WithNoCatalogOrUnknownValues_IsEmpty()
        {
            var facts = new FakeTrackerFacts().Stamp("QuestTracker:G:enter");

            Assert.AreEqual(0, QuestTrackerDetectors.RetrackErase("v1|G|done", null, null, facts).Count);
            Assert.AreEqual(0, QuestTrackerDetectors.RetrackErase("junk", "junk", Catalog(Chain()), facts).Count);
            Assert.AreEqual(0, QuestTrackerDetectors.RetrackErase(null, null, Catalog(Chain()), facts).Count);
        }
    }
}
