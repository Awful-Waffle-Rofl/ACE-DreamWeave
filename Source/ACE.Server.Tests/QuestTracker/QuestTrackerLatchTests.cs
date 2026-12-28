using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using ACE.Entity.Enum.Properties;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Two reachability rules of the tracker: a required step flagged bypassable does not hold back the steps after it, and a step with no
    /// detector leaf stays done once its own condition held in this run (the latch row, written when the planner is asked to observe).
    /// </summary>
    [TestClass]
    public class QuestTrackerLatchTests
    {
        private const ushort Cave = 0x1234;

        private static Dictionary<string, IReadOnlyList<ushort>> Sets() => new() { ["cave"] = new ushort[] { Cave } };

        private static readonly DetectorTrigger InCave = new DetectorTrigger.Enter(Cave, 0);

        private static readonly DetectorTrigger Observe = new DetectorTrigger.Observe();

        /// <summary>keys (item 500, consumed at the door) -> cave (enter detector) -> boss (stamp). The Aviator shape.</summary>
        private static QuestGuide KeyCave(string resetOn = null)
            => Guide("K", new[] { Step("keys", Item(500)), Step("cave", EnterDet("cave")), Step("boss", Stamp("BossDead")) },
                complete: Stamp("BossDead"), sets: Sets(), resetOn: resetOn);

        private static string[] Stamps(IReadOnlyList<DetectorWrite> writes) => writes.Select(w => w.Stamp).ToArray();

        /// <summary>Applies writes to the fake character the way Player.ApplyQuestTrackerDetectorWrites applies them to the registry.</summary>
        private static void Apply(FakeTrackerFacts facts, IEnumerable<DetectorWrite> writes)
        {
            foreach (var w in writes)
            {
                if (w.EraseFirst)
                    facts.Erase(w.Stamp);

                if (w.Update)
                    facts.Stamp(w.Stamp, 1, facts.NowUnix);
            }
        }

        // ------------------------------------------------------------------ A: a bypassable step does not hold anything back

        [TestMethod]
        public void ABypassableStep_DoesNotHoldBackTheDetectorsBehindIt_ButStaysCurrent()
        {
            var g = Guide("B", new[] { Bypass("keys", Item(500)), Step("cave", EnterDet("cave")) }, sets: Sets());
            var facts = new FakeTrackerFacts();

            CollectionAssert.AreEqual(new[] { "QuestTracker:B:cave" }, Stamps(QuestTrackerDetectors.Plan(g, facts, false, InCave)),
                "a lockpicker never holds the keys, and still gets the cave");

            var ev = QuestTrackerEvaluator.Evaluate(g, facts);
            Assert.AreEqual(0, ev.CurrentIndex, "the keys step is still the current step");
            Assert.AreEqual(QuestStepState.Current, ev.Steps[0].State);
        }

        [TestMethod]
        public void ARequiredStepWithoutTheFlag_StillHoldsTheDetectorsBehindItBack()
        {
            var g = Guide("B", new[] { Step("keys", Item(500)), Step("cave", EnterDet("cave")) }, sets: Sets());

            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, new FakeTrackerFacts(), false, InCave).Count);
        }

        [TestMethod]
        public void ABypassableStep_DoesNotHoldBackAByHandMark_Either()
        {
            // the mark rule shares the gate: a bypassable step b is markable although the bypassable step a before it is undone
            var g = Guide("B", new[] { Bypass("a", Item(1)), Bypass("b", Item(2)), Step("c", Stamp("C")) });
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts());

            Assert.AreEqual(MarkVerdict.Ok, QuestTrackerMarks.CanMark(g, ev, 1));
            Assert.AreEqual(QuestStepFlags.Markable, ev.Steps[1].Flags & QuestStepFlags.Markable);

            var plain = Guide("B", new[] { Step("a", Item(1)), Bypass("b", Item(2)), Step("c", Stamp("C")) });
            Assert.AreEqual(MarkVerdict.NotReachable, QuestTrackerMarks.CanMark(plain, QuestTrackerEvaluator.Evaluate(plain, new FakeTrackerFacts()), 1), "a plain required step before it still blocks");
        }

        // ------------------------------------------------------------------ B: the latch

        [TestMethod]
        public void AnItemPickedUpAndThenConsumed_LeavesTheStepDone_AndTheNextDetectorStillFires()
        {
            var g = KeyCave();
            var facts = new FakeTrackerFacts().Items(500, 1);

            var latch = QuestTrackerDetectors.Plan(g, facts, false, Observe);
            CollectionAssert.AreEqual(new[] { "QuestTracker:K:keys" }, Stamps(latch), "the key in the pack is observed");
            Assert.IsFalse(latch[0].EraseFirst);
            Apply(facts, latch);

            facts.Items(500, 0); // used at the door

            var ev = QuestTrackerEvaluator.Evaluate(g, facts);
            Assert.AreEqual(QuestStepState.Done, ev.Steps[0].State, "the step stays done");
            Assert.AreEqual(1, ev.CurrentIndex);
            CollectionAssert.AreEqual(new[] { "QuestTracker:K:cave" }, Stamps(QuestTrackerDetectors.Plan(g, facts, false, InCave)), "so the cave step is reachable and fires");

            // control: the same history with no observation in between regresses
            var unobserved = new FakeTrackerFacts();
            Assert.AreEqual(QuestStepState.Current, QuestTrackerEvaluator.Evaluate(g, unobserved).Steps[0].State);
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, unobserved, false, InCave).Count);
        }

        [TestMethod]
        public void AStampErasedByALaterHandIn_LeavesTheStepDone()
        {
            var g = Guide("S", new[] { Step("a", Stamp("A")), Step("b", Stamp("B")), Step("c", Stamp("C")) }, complete: Stamp("Done"));
            var facts = new FakeTrackerFacts().Stamp("A");

            Apply(facts, QuestTrackerDetectors.Plan(g, facts, false, Observe));
            facts.Erase("A"); // the hand-in that writes B erases A

            var ev = QuestTrackerEvaluator.Evaluate(g, facts.Stamp("B"));
            Assert.AreEqual(QuestStepState.Done, ev.Steps[0].State, "a is latched");
            Assert.AreEqual(QuestStepState.Done, ev.Steps[1].State);
            Assert.AreEqual(2, ev.CurrentIndex);
        }

        [TestMethod]
        public void ARunReset_ClearsTheLatch()
        {
            var g = KeyCave(resetOn: "Reset");
            var facts = new FakeTrackerFacts().Stamp("Reset", 1, 1000).Items(500, 1);
            Apply(facts, QuestTrackerDetectors.Plan(g, facts, false, Observe));
            facts.Items(500, 0);
            Assert.AreEqual(QuestStepState.Done, QuestTrackerEvaluator.Evaluate(g, facts).Steps[0].State);

            facts.Stamp("Reset", 1, facts.NowUnix + 500); // a new run starts after the latch row was written

            Assert.AreEqual(QuestStepState.Current, QuestTrackerEvaluator.Evaluate(g, facts).Steps[0].State, "a latch row from before the run start is not read");
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, facts, false, Observe).Count, "and nothing is written while the condition is false");

            // the key again, in the new run: the stale row is erased first, then the step latches again
            facts.Items(500, 1);
            var again = QuestTrackerDetectors.Plan(g, facts, false, Observe);
            Assert.AreEqual(new DetectorWrite("QuestTracker:K:keys", EraseFirst: true), again.Single());
        }

        [TestMethod]
        public void ARowAlreadyHeldInThisRun_IsNotWrittenAgain()
        {
            var g = KeyCave();
            var facts = new FakeTrackerFacts().Items(500, 1).Stamp("QuestTracker:K:keys");

            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, facts, false, Observe).Count);
        }

        [TestMethod]
        public void AnOptionalStep_IsNotLatched_WhileARequiredStepBeforeItIsUndone()
        {
            // an optional step carries nothing back, so the undone required step before it really does block it: not reachable, no row
            var g = Guide("S", new[] { Step("a", Stamp("A")), Step("opt", Stamp("O"), optional: true) });

            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, new FakeTrackerFacts().Stamp("O"), false, Observe).Count);

            CollectionAssert.AreEqual(new[] { "QuestTracker:S:opt" },
                Stamps(QuestTrackerDetectors.Plan(g, new FakeTrackerFacts().Stamp("O").Stamp("A"), false, Observe).Where(w => w.Stamp.EndsWith("opt")).ToList()),
                "once a is done it is reachable");
        }

        [TestMethod]
        public void ARequiredStepHeldAtTrackTime_Latches_AndCarriesTheEarlierStepsDone()
        {
            // Reachability gates only an OPTIONAL step: a required step whose own condition holds carries the earlier ones (a later step proves them),
            // so an item already in the pack when the guide is tracked latches its step and the step before it reads done too, and both stay done.
            var g = Guide("S", new[] { Step("a", Stamp("A")), Step("b", Item(500)), Step("c", Stamp("C")) }, complete: Stamp("Done"));
            var facts = new FakeTrackerFacts().Items(500, 1);

            var writes = QuestTrackerDetectors.Plan(g, facts, false, Observe);
            CollectionAssert.AreEqual(new[] { "QuestTracker:S:b" }, Stamps(writes), "b latches although a was never done; a needs no row (carried)");

            Apply(facts, writes);
            facts.Items(500, 0); // the item is dropped or sold

            var ev = QuestTrackerEvaluator.Evaluate(g, facts);
            CollectionAssert.AreEqual(new[] { QuestStepState.Done, QuestStepState.Done, QuestStepState.Current }, ev.States());
            Assert.AreEqual(2, ev.CurrentIndex);
        }

        [TestMethod]
        public void NothingIsLatched_ForAStepADoneLaterRequiredStepAlreadyCarries()
        {
            var g = Guide("S", new[] { Step("a", Stamp("A")), Step("b", Stamp("B")) });
            var writes = QuestTrackerDetectors.Plan(g, new FakeTrackerFacts().Stamp("A").Stamp("B"), false, Observe);

            CollectionAssert.AreEqual(new[] { "QuestTracker:S:b" }, Stamps(writes), "the last step latches; a is done by carry from it, so it needs no row");
        }

        [TestMethod]
        public void AReachableChain_LatchesInOnePass()
        {
            var g = Guide("S", new[] { Step("a", Stamp("A")), Step("b", Stamp("B")), Step("c", Stamp("C")), Step("d", Stamp("D")) }, complete: Stamp("Done"));
            var facts = new FakeTrackerFacts().Stamp("A").Stamp("B");

            CollectionAssert.AreEqual(new[] { "QuestTracker:S:b" }, Stamps(QuestTrackerDetectors.Plan(g, facts, false, Observe)),
                "b is the last done step and carries a: only it needs a row, in one evaluation");

            facts.Stamp("C");
            CollectionAssert.AreEqual(new[] { "QuestTracker:S:c" }, Stamps(QuestTrackerDetectors.Plan(g, facts, false, Observe)));
        }

        [TestMethod]
        public void AnOptionalStepLatches_AManualStepAndADetectorStepDoNot()
        {
            var g = Guide("S", new[] { Step("opt", Stamp("O"), optional: true), Step("m", Manual()), Step("cave", EnterDet("cave")) }, sets: Sets());

            Assert.IsTrue(g.IsLatchable(0));
            Assert.IsFalse(g.IsLatchable(1), "manual never holds");
            Assert.IsFalse(g.IsLatchable(2), "a detector step reads its own row already");
            CollectionAssert.AreEquivalent(new[] { "QuestTracker:S:opt" }, g.LatchStamps.ToArray());
            CollectionAssert.AreEqual(new[] { "QuestTracker:S:opt" }, Stamps(QuestTrackerDetectors.Plan(g, new FakeTrackerFacts().Stamp("O"), false, Observe)));
        }

        [TestMethod]
        public void ADetectorStepWithAStampBeside_IsNotLatched_ItsRowStaysTheDetectors()
        {
            // allOf(enter, stamp): the row means "entered", so it must not be written by an observe pass that only saw the stamp
            var g = Guide("S", new[] { Step("x", All(EnterDet("cave"), Stamp("A"))) }, sets: Sets());

            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, new FakeTrackerFacts().Stamp("A"), false, Observe).Count);
        }

        [TestMethod]
        public void NothingIsPlanned_WhileTheGuideIsLatchedOrComplete()
        {
            var g = Guide("S", new[] { Step("a", Stamp("A")) }, complete: Stamp("Done"));

            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, new FakeTrackerFacts().Stamp("A"), true, Observe).Count, "latched");
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, new FakeTrackerFacts().Stamp("A").Stamp("Done"), false, Observe).Count, "complete");
        }

        [TestMethod]
        public void AMarkedStepIsNotAlsoLatched_AndALatchedStepIsNotMarked()
        {
            var g = Guide("S", new[] { Step("o", Stamp("O"), optional: true), Step("z", Stamp("Z")) });
            var facts = new FakeTrackerFacts().Stamp("QuestTracker:S:o:mark").Stamp("QuestTracker:S:o");

            Assert.AreEqual((QuestStepFlags)QuestStepFlags.Optional, QuestTrackerEvaluator.Evaluate(g, facts).Steps[0].Flags, "done by the latch: not Marked, no Unmark offered");
        }

        [TestMethod]
        public void ALatchRowIsWatched_AndErasedWithTheOthersOnARetrack()
        {
            var g = Guide("R", new[] { Step("a", Stamp("A")), Step("b", Stamp("B")) }, complete: Stamp("RDone"));
            Assert.IsTrue(g.WatchesStamp("QuestTracker:R:a"));

            var facts = new FakeTrackerFacts().Stamp("RDone").Stamp("QuestTracker:R:a").Stamp("QuestTracker:R:b");
            var erased = QuestTrackerDetectors.RetrackErase("v1|R", "v1|R", Catalog(g), facts);

            CollectionAssert.AreEquivalent(new[] { "QuestTracker:R:a", "QuestTracker:R:b" }, Stamps(erased));
        }

        [TestMethod]
        public void TheLatchRow_IsNotAnAuthoredStamp_AndIsNotWorthAQuestStamp()
        {
            var g = KeyCave();

            Assert.IsFalse(g.ReferencedStamps.Contains("QuestTracker:K:keys"));
            Assert.IsFalse(ACE.Server.Entity.QuestStamps.IsEligible("QuestTracker:K:keys"));
        }
    }

    /// <summary>The Player half of the latch: the hooks only raise a flag, and the tick writes the row through the one writer.</summary>
    [TestClass]
    public class QuestTrackerLatchPlayerTests
    {
        private static readonly string[] Rows = { "QuestTracker:L:a", "QuestTracker:L:b" };

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        [TestInitialize]
        public void SeedWorldQuests()
        {
            foreach (var name in Rows)
                ACE.Database.DatabaseManager.World.AddCachedQuest(new ACE.Database.Models.World.Quest { Name = name, MaxSolves = -1, MinDelta = 0 });
        }

        [TestCleanup]
        public void ClearWorldQuests()
        {
            foreach (var name in Rows)
                ACE.Database.DatabaseManager.World.ClearCachedQuest(name);
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "questObservePending")]
        private static extern ref int ObservePending(Player player);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ephemeralPositions")]
        private static extern ref Dictionary<PositionType, ACE.Entity.Position> EphemeralPositions(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "positionCache")]
        private static extern ref Dictionary<PositionType, ACE.Entity.Position> PositionCache(WorldObject wo);

        private static Player Bare()
        {
            var p = QuestStatusPlayerKit.BarePlayer();
            EphemeralPositions(p) = new Dictionary<PositionType, ACE.Entity.Position>();
            PositionCache(p) = new Dictionary<PositionType, ACE.Entity.Position>();
            return p;
        }

        private static QuestGuide Guide2() => Guide("L", new[] { Step("a", Stamp("A")), Step("b", Stamp("B")), Step("c", Item(77)) }, complete: Stamp("LDone"));

        private static void With(QuestGuide guide, System.Action body)
        {
            var prior = QuestGuideCatalog.Current;

            try
            {
                QuestGuideCatalog.SetCurrent(Catalog(guide));
                body();
            }
            finally
            {
                QuestGuideCatalog.SetCurrent(prior);
                PropertyManager.ModifyBool("quest_tracker_enabled", true);
            }
        }

        [TestMethod]
        public void AStampHook_ThenTheTick_LatchesTheStep_AndItSurvivesTheStampBeingErased()
        {
            var p = Bare();

            With(Guide2(), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|L");
                p.CheckQuestTrackerLeave(); // the new primary asks for a latch pass; no location, so nothing else runs

                p.QuestManager.Update("A"); // the stamp hook
                Assert.AreEqual(1, ObservePending(p), "the hook raised the flag and wrote nothing");
                Assert.IsNull(p.QuestManager.GetQuest("QuestTracker:L:a"));

                p.CheckQuestTrackerLeave();
                Assert.IsNotNull(p.QuestManager.GetQuest("QuestTracker:L:a"), "the tick latched the step through the registry writer");

                p.QuestManager.Erase("A");
                var ev = QuestTrackerEvaluator.Evaluate(QuestGuideCatalog.Current.Get("L"), new ACE.Server.QuestStatus.PlayerQuestStatusFacts(p, ACE.Server.QuestStatus.WorldQuestStatusQuestCache.Instance));
                Assert.AreEqual(QuestStepState.Done, ev.Steps[0].State);
            });
        }

        [TestMethod]
        public void TheItemHook_RaisesTheFlagOnlyForAnItemSomeGuideReads()
        {
            var p = Bare();

            With(Guide2(), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|L");
                p.CheckQuestTrackerLeave();
                Assert.AreEqual(0, ObservePending(p));

                p.OnQuestTrackerItemChanged(ACE.Server.Tests.FakeVaultWorld.MakeStack(8001, 1, 10));
                Assert.AreEqual(0, ObservePending(p), "an item no guide reads");

                p.OnQuestTrackerItemChanged(ACE.Server.Tests.FakeVaultWorld.MakeStack(77, 1, 10));
                Assert.AreEqual(1, ObservePending(p), "an item a hasItem condition reads");
            });
        }

        [TestMethod]
        public void TheItemHook_StillRefreshesTheWebFeed_ForASubscribedPlayer()
        {
            var p = Bare();

            With(Guide2(), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|L");
                p.OnQuestTrackerSubscribe();
                var feed = p.QuestTracker;
                feed.Flush(); // the first answer: evaluates, so the feed watches the guide and is not dirty
                Assert.IsFalse(feed.IsDirty);

                p.OnQuestTrackerItemChanged(ACE.Server.Tests.FakeVaultWorld.MakeStack(8001, 1, 10));
                Assert.IsFalse(feed.IsDirty, "an item the guide does not read leaves the feed alone");

                p.OnQuestTrackerItemChanged(ACE.Server.Tests.FakeVaultWorld.MakeStack(77, 1, 10));
                Assert.IsTrue(feed.IsDirty, "an item the guide reads refreshes the feed, through the player's hook, not only the latch flag");
            });
        }

        [TestMethod]
        public void WhenTheKillSwitchIsOff_NothingIsLatched()
        {
            var p = Bare();

            With(Guide2(), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|L");
                p.CheckQuestTrackerLeave();
                PropertyManager.ModifyBool("quest_tracker_enabled", false);

                p.QuestManager.Update("A");
                p.CheckQuestTrackerLeave();

                Assert.IsNull(p.QuestManager.GetQuest("QuestTracker:L:a"));
            });
        }
    }
}
