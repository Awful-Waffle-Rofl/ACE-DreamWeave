using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.Entity;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The repeat-run rule (QuestTrackerEvaluator.NewRunStart): a repeatable guide without repeat.resetOn, whose complete condition is its
    /// cooldown stamp, stops reading the last run once its cooldown is over AND a new run has begun.
    /// </summary>
    [TestClass]
    public class QuestTrackerRepeatRunTests
    {
        private const long F = 10_000;
        private const int Delta = 1_000;
        private const long C = F + Delta;
        private const long Now = C + 5_000;

        /// <summary>The daily kill task: a counter, then the turn-in that stamps the cooldown.</summary>
        private static QuestGuide KillTask(string resetOn = null)
            => Guide("K", new[] { Step("kill", Count("Kills", 5)), Step("turnin", Stamp("Done")) }, complete: Stamp("Done"), resetOn: resetOn);

        /// <summary>A guide of items and a hand-in only: no step stamp can say a new run has begun.</summary>
        private static QuestGuide Items()
            => Guide("I", new[] { Step("get", Item(7)), Step("give", HandInDet(new[] { 7 }, new[] { 8 })) }, complete: Stamp("Done"));

        /// <summary>The finish stamp held since <paramref name="finished"/>, repeatable, its cooldown ending <paramref name="delta"/> later.</summary>
        private static FakeTrackerFacts Finished(long now = Now, long finished = F, int delta = Delta, int maxSolves = -1)
            => new FakeTrackerFacts { NowUnix = now }.Stamp("Done", 1, finished).WorldRow("Done", maxSolves, delta).WorldQuest("Done", finished + delta);

        private static QuestEvaluation Eval(QuestGuide g, FakeTrackerFacts f, bool latched = false) => QuestTrackerEvaluator.Evaluate(g, f, latched);

        private static QuestStepState[] States(QuestEvaluation ev) => ev.Steps.Select(s => s.State).ToArray();

        private static void Apply(FakeTrackerFacts f, IEnumerable<DetectorWrite> writes)
        {
            foreach (var w in writes)
            {
                if (w.EraseFirst)
                    f.Erase(w.Stamp);

                if (w.Update)
                    f.Stamp(w.Stamp, 1, f.NowUnix);
            }
        }

        // ------------------------------------------------------------------ rules 1 to 4: nothing changes

        [TestMethod]
        public void Rule1_AGuideWithResetOn_KeepsItsOwnRunStart()
        {
            var g = KillTask(resetOn: "Reset");
            var f = Finished().Stamp("Reset", 1, 500).Stamp("Kills", 0, C + 1).Stamp(g.RunMarkerStamp, 1, C + 1);

            Assert.IsNull(g.RepeatFinishStamp);
            Assert.AreEqual(500, QuestTrackerEvaluator.RunStart(g, f));
            Assert.IsTrue(Eval(g, f).Complete);
            Assert.IsNull(QuestTrackerDetectors.RunMarkerWrite(g, f));
        }

        [DataTestMethod]
        [DataRow("once-only world row")]
        [DataRow("world row not loaded")]
        [DataRow("solve limit reached")]
        [DataRow("cooldown is another stamp")]
        [DataRow("no cooldown stamp")]
        [DataRow("complete has a min")]
        [DataRow("complete is a counter")]
        public void Rule2_OutOfScope_TheRunStartsAtZero(string shape)
        {
            var g = shape switch
            {
                "cooldown is another stamp" => Guide("K", new[] { Step("kill", Count("Kills", 5)) }, complete: Stamp("Done"), cooldownStamp: "Timer"),
                "no cooldown stamp" => Guide("K", new[] { Step("kill", Count("Kills", 5)) }, complete: All(Stamp("Done"))),
                "complete has a min" => Guide("K", new[] { Step("kill", Count("Kills", 5)) }, complete: Stamp("Done", 1)),
                "complete is a counter" => Guide("K", new[] { Step("kill", Count("Kills", 5)) }, complete: Count("Done", 1)),
                _ => KillTask(),
            };

            var f = new FakeTrackerFacts { NowUnix = Now }.Stamp("Done", 1, F).Stamp("Timer", 1, F).Stamp("Kills", 0, C + 1).Stamp(g.RunMarkerStamp, 1, C + 1)
                .WorldQuest("Timer", C).WorldRow("Timer", -1, Delta);

            if (shape == "once-only world row")
                f.WorldRow("Done", 1, Delta).WorldQuest("Done", C);
            else if (shape == "solve limit reached")
                f.WorldRow("Done", 5, Delta).MaxedOut("Done");
            else if (shape != "world row not loaded")
                f.WorldRow("Done", -1, Delta).WorldQuest("Done", C);

            Assert.AreEqual(0, QuestTrackerEvaluator.RunStart(g, f), shape);
            Assert.IsNull(QuestTrackerDetectors.RunMarkerWrite(g, f), shape);
        }

        [DataTestMethod]
        [DataRow("items and a hand-in")]
        [DataRow("kill task")]
        public void Rule2_AGuideFiledOnce_IsOutOfScope_AndTrackingItAgainDoesNotReopenIt(string shape)
        {
            QuestGuide Make(string kind) => shape == "kill task"
                ? Guide("K", new[] { Step("kill", Count("Kills", 5)), Step("turnin", Stamp("Done")) }, complete: Stamp("Done"), kind: kind)
                : Guide("I", new[] { Step("get", Item(7)), Step("give", HandInDet(new[] { 7 }, new[] { 8 })) }, complete: Stamp("Done"), kind: kind);

            var plain = Make(null);
            var once = Make("once");
            Assert.AreEqual("Done", plain.RepeatFinishStamp, shape);
            Assert.IsNull(once.RepeatFinishStamp, shape);

            // Tracked again after the cooldown: only the plain guide writes the marker and reads a new run.
            var f = Finished();
            Assert.IsNotNull(QuestTrackerDetectors.RunMarkerWrite(plain, f), shape);
            Assert.IsNull(QuestTrackerDetectors.RunMarkerWrite(once, f), shape);

            // A marker (and, for the kill task, a fresh counter) written after the finish changes nothing for the once guide.
            f.Stamp(once.RunMarkerStamp, 1, Now).Stamp("Kills", 0, Now);
            Assert.IsFalse(Eval(plain, f).Complete, shape);
            Assert.IsTrue(Eval(once, f).Complete, shape);
            Assert.AreEqual(0, QuestTrackerEvaluator.RunStart(once, f), shape);
        }

        [TestMethod]
        public void Rule2_TheShippedPickupTimerGuide_EvaluatesAsBefore_AndStillRestartsOnReTrack()
        {
            var catalog = QuestGuideCatalog.Load(ShippedGuides.Folder());
            var g = catalog.Get("AerbaxsProdigalShadow");
            Assert.AreEqual("ScrapofShadowEssence_Pickup", QuestTrackerEvaluator.CooldownStamp(g));
            Assert.IsNull(g.RepeatFinishStamp, "complete is allSteps: out of scope");

            // The scrap picked up at 1000 and handed in at 1100, the 72000 s cooldown over, then an early step's stamp written again.
            var handIn = g.DetectorStamp(g.Steps.Count - 1);
            var f = new FakeTrackerFacts { NowUnix = 80_000 }.Stamp("ScrapofShadowEssence_Pickup", 1, 1_000).WorldRow("ScrapofShadowEssence_Pickup", -1, 72_000)
                .WorldQuest("ScrapofShadowEssence_Pickup", 73_000).Stamp(handIn, 1, 1_100).Stamp("ProdigalShadowFlag", 2, 80_000);

            Assert.AreEqual(0, QuestTrackerEvaluator.RunStart(g, f));
            Assert.IsTrue(Eval(g, f).Complete, "as on origin/master: the hand-in row still counts");

            var writes = QuestTrackerDetectors.RetrackErase("v1|AerbaxsProdigalShadow|done", "v1|AerbaxsProdigalShadow", catalog, f);
            CollectionAssert.AreEqual(new[] { handIn }, writes.Where(w => !w.Update).Select(w => w.Stamp).ToArray());
            Assert.IsFalse(writes.Any(w => w.Update), "no marker for a guide out of scope");
            Apply(f, writes);
            Assert.IsFalse(Eval(g, f).Complete, "an allSteps guide restarts when tracked again");
        }

        [TestMethod]
        public void Rule3_OnCooldown_StaysComplete_WhateverHasBeenWritten()
        {
            var g = KillTask();
            var f = Finished(now: C - 1).Stamp("Kills", 0, C - 2).Stamp(g.RunMarkerStamp, 1, F + 5);
            var ev = Eval(g, f);

            Assert.IsTrue(ev.Complete);
            Assert.IsTrue(ev.Cooldown);
            Assert.AreEqual(0, QuestTrackerEvaluator.RunStart(g, f));
        }

        [TestMethod]
        public void Rule4_CooledWithNoSign_StaysComplete_AlsoWhenLatched()
        {
            var g = KillTask();
            // A stamp written between the finish and the cooldown's end is no sign (C - 1), nor is one of the last run.
            var f = Finished().Stamp("Kills", 0, C - 1).Stamp(g.RunMarkerStamp, 1, F);

            Assert.IsTrue(Eval(g, f).Complete);
            Assert.IsTrue(Eval(g, f, latched: true).Complete);
            Assert.IsTrue(QuestTrackerEvaluator.LatchStands(g, true, f));
        }

        // ------------------------------------------------------------------ rule 5: a new run

        [TestMethod]
        public void Rule5a_AStepStampWrittenAtTheCooldownsEnd_StartsANewRun_TheLatchAndCompletionRowDoNotCount()
        {
            var g = KillTask();
            var f = Finished().Stamp("Kills", 2, C).Stamp(g.CompletionStamp, 1, Now);

            Assert.AreEqual(F + 1, QuestTrackerEvaluator.RunStart(g, f));

            var ev = Eval(g, f, latched: true);
            Assert.IsFalse(ev.Complete, "neither the latch nor a completion row of any date");
            CollectionAssert.AreEqual(new[] { QuestStepState.Current, QuestStepState.Todo }, States(ev));
            Assert.AreEqual((ushort)2, ev.Steps[0].Have);
        }

        [TestMethod]
        public void Rule5a_DetectorLatchAndMarkRowsOfTheLastRun_DoNotCount()
        {
            var g = Guide("D", new[] { Step("a", Stamp("Start")), Step("k", KillDet(1, 5)), Step("i", Item(9)), Step("o", Stamp("Opt"), optional: true), Step("fin", Stamp("Done")) },
                complete: Stamp("Done"));
            var f = Finished().Stamp(g.DetectorStamp(1), 1, F).Stamp(g.LatchStamp(2), 1, F - 5).Stamp(g.MarkStamp(3), 1, F).Stamp("Start", 2, Now);
            var ev = Eval(g, f);

            CollectionAssert.AreEqual(new[] { QuestStepState.Done, QuestStepState.Current, QuestStepState.Todo, QuestStepState.Todo, QuestStepState.Todo }, States(ev));
        }

        [TestMethod]
        public void Rule5b_TrackingAFinishedGuideAgain_WritesTheMarker_AndTheItemsOnlyGuideRestarts()
        {
            var g = Items();
            var catalog = Catalog(g);
            var f = Finished().Stamp(g.DetectorStamp(1), 1, F).Stamp(g.CompletionStamp, 1, F);
            Assert.IsTrue(Eval(g, f).Complete);

            var writes = QuestTrackerDetectors.RetrackErase("v1|I|done", "v1|I", catalog, f);
            var marker = writes.Single(w => w.Update);
            Assert.AreEqual("QuestTracker:I::again", marker.Stamp);
            Apply(f, writes);

            var ev = Eval(g, f);
            Assert.IsFalse(ev.Complete);
            Assert.IsTrue(ev.Started);
            CollectionAssert.AreEqual(new[] { QuestStepState.Current, QuestStepState.Todo }, States(ev));

            // A relog holds the same rows and nothing else.
            var relog = Finished(now: Now + 100_000).Stamp(g.RunMarkerStamp, 1, Now);
            Assert.IsFalse(Eval(g, relog, latched: true).Complete);

            // Tracking it again while the new run is on writes nothing and restarts nothing.
            f.Stamp(g.DetectorStamp(1), 1, Now);
            Assert.AreEqual(0, QuestTrackerDetectors.RetrackErase("v1|Other", "v1|I", catalog, f).Count);
        }

        [TestMethod]
        public void Rule5b_NoMarkerOnCooldown_AndAMarkerFromBeforeTheFinishDoesNotCount()
        {
            var g = Items();
            var f = Finished(now: C - 1);

            Assert.IsNull(QuestTrackerDetectors.RunMarkerWrite(g, f));
            Assert.IsFalse(QuestTrackerDetectors.RetrackErase(null, "v1|I", Catalog(g), f).Any(w => w.Update));
            f.NowUnix = Now;
            Assert.IsTrue(Eval(g, f).Complete, "tracked on cooldown: still complete after it");
            Assert.IsNull(QuestTrackerDetectors.RunMarkerWrite(g, Finished().Stamp("Done", 1, F).WorldRow("Done", 1, Delta)), "once-only");
            Assert.IsTrue(Eval(g, Finished().Stamp(g.RunMarkerStamp, 1, F)).Complete, "a marker at F is the last run's");
        }

        [TestMethod]
        public void Cooldown0_TheSignMustBeAfterTheFinish()
        {
            var g = KillTask();
            var at = Finished(delta: 0).Stamp("Kills", 0, F).Stamp(g.RunMarkerStamp, 1, F);

            Assert.IsTrue(Eval(g, at).Complete, "the turn-in's own second is no sign");
            Assert.IsFalse(Eval(g, at.Stamp("Kills", 0, F + 1)).Complete);
        }

        // ------------------------------------------------------------------ rules 6 to 8

        [TestMethod]
        public void Rule6_AHeldOnceOnlyStampCounts_AnErasedOneDoesNot_AColdRowIsOrdinary()
        {
            var g = Guide("K", new[] { Step("flag", Stamp("Flag")), Step("kill", Count("Kills", 5)), Step("turnin", Stamp("Done")) }, complete: Stamp("Done"));
            FakeTrackerFacts Run() => Finished().Stamp("Flag", 1, 5).Stamp("Kills", 0, C);

            CollectionAssert.AreEqual(new[] { QuestStepState.Done, QuestStepState.Current, QuestStepState.Todo }, States(Eval(g, Run().WorldRow("Flag", 1, 0))));
            Assert.AreEqual(QuestStepState.Current, Eval(g, Run().WorldRow("Flag", 1, 0).Erase("Flag")).Steps[0].State);
            Assert.AreEqual(QuestStepState.Current, Eval(g, Run()).Steps[0].State, "cold row");
            Assert.AreEqual(QuestStepState.Current, Eval(g, Run().WorldRow("Flag", -1, 0)).Steps[0].State, "repeatable row");
        }

        [TestMethod]
        public void Rule6_DoesNotApplyToAResetOnRun()
        {
            var g = KillTask(resetOn: "Reset");
            var f = Finished().Stamp("Reset", 1, Now).WorldRow("Kills", 1, 0).Stamp("Kills", 9, F);

            Assert.AreEqual(QuestStepState.Current, Eval(g, f).Steps[0].State);
        }

        [TestMethod]
        public void Rule7_AndTheWholeKillTask_AcceptKillTurnInCoolAcceptAgain()
        {
            var g = KillTask();
            var f = new FakeTrackerFacts { NowUnix = F - 100 }.WorldRow("Done", -1, Delta);

            // Accept: the counter is set to 0. Kills. Turn-in: the cooldown is stamped and the counter erased.
            f.Stamp("Kills", 0, f.NowUnix);
            f.Stamp("Kills", 5, F - 1);
            Assert.AreEqual(QuestStepState.Done, Eval(g, f).Steps[0].State);
            f.NowUnix = F;
            f.Stamp("Done", 1, F).Erase("Kills").WorldQuest("Done", C);
            Assert.IsTrue(Eval(g, f).Complete);

            // The cooldown ends: still shown as done and available again.
            f.NowUnix = Now;
            Assert.IsTrue(Eval(g, f, latched: true).Complete);

            // Accept again, then two kills.
            f.Stamp("Kills", 0, Now);
            var accepted = Eval(g, f, latched: true);
            Assert.IsFalse(accepted.Complete);
            Assert.AreEqual((ushort)0, accepted.Steps[0].Have);
            f.Stamp("Kills", 2, Now + 10);
            Assert.AreEqual((ushort)2, Eval(g, f).Steps[0].Have);
            f.Stamp("Kills", 5, Now + 20);
            CollectionAssert.AreEqual(new[] { QuestStepState.Done, QuestStepState.Current }, States(Eval(g, f)));

            // Turn-in: F moves forward.
            f.NowUnix = Now + 30;
            f.Stamp("Done", 2, Now + 30).Erase("Kills").WorldQuest("Done", Now + 30 + Delta);
            var done = Eval(g, f);
            Assert.IsTrue(done.Complete);
            Assert.IsTrue(done.Cooldown);
            f.NowUnix = Now + 30 + Delta;
            Assert.IsTrue(Eval(g, f).Complete, "the second run's counter stamps are older than its finish");
        }

        [TestMethod]
        public void Rule8_ANewRunWithNothingDone_IsNeverLockedNorOutOfSeason()
        {
            var g = Guide("K", new[] { Step("kill", Count("Kills", 5)), Step("turnin", Stamp("Done")) }, complete: Stamp("Done"),
                requires: new QuestCondition[] { Stamp("Gate") }, season: new QuestGuideSeason("SomeEvent", null));
            var cooled = Finished();

            Assert.IsTrue(QuestPrerequisites.IsLocked(g, cooled), "control: finished, gate closed: locked for its next run");
            Assert.IsTrue(QuestSeason.OutOfSeason(g, cooled), "control: finished, event off");

            var running = Finished().Stamp("Kills", 0, Now);
            var ev = Eval(g, running);
            Assert.IsFalse(ev.Complete);
            Assert.IsTrue(ev.Started);
            Assert.IsFalse(QuestPrerequisites.IsLocked(g, running));
            Assert.IsFalse(QuestSeason.OutOfSeason(g, running));
        }

        // ------------------------------------------------------------------ the latch and the derived rows

        [TestMethod]
        public void Latch_ReleasedOnlyWhenANewRunHasBegun()
        {
            var g = KillTask();
            var catalog = Catalog(g);

            Assert.IsNull(QuestTrackerDesktopLatch.Released("v1|K|done", catalog, Finished()));
            Assert.IsNull(QuestTrackerDesktopLatch.Released("v1|K|done", catalog, Finished(now: C - 1).Stamp("Kills", 0, C - 2)));
            Assert.AreEqual("v1|K", QuestTrackerDesktopLatch.Released("v1|K|done", catalog, Finished().Stamp("Kills", 0, Now)));
            Assert.IsNull(QuestTrackerDesktopLatch.Released("v1|K", catalog, Finished().Stamp("Kills", 0, Now)), "written once");

            Assert.IsTrue(QuestTrackerDesktopLatch.Watches("v1|K|done", catalog, "Kills"), "a sign stamp is watched under the latch");
            Assert.IsFalse(QuestTrackerDesktopLatch.Watches("v1|K|done", catalog, "Done"), "the finish stamp is no sign");
            Assert.IsFalse(QuestTrackerDesktopLatch.Watches("v1|K|done", Catalog(KillTask(resetOn: "Reset")), "Kills"), "out of scope: a latched guide watches nothing");
        }

        [TestMethod]
        public void Latch_DetectorsRunInANewRun_AndOnlyThen()
        {
            var g = Guide("D", new[] { Step("a", Stamp("Start")), Step("k", KillDet(3, 5)), Step("fin", Stamp("Done")) }, complete: Stamp("Done"));
            var catalog = Catalog(g);
            var kill = new DetectorTrigger.Kill(5);
            var idle = Finished().Stamp(g.DetectorStamp(1), 3, F);
            var running = Finished().Stamp(g.DetectorStamp(1), 3, F).Stamp("Start", 2, Now);

            Assert.AreEqual(0, QuestTrackerDetectors.PlanTracked(g, catalog, idle, true, kill).Count);
            var writes = QuestTrackerDetectors.PlanTracked(g, catalog, running, true, kill);
            Assert.AreEqual(new DetectorWrite(g.DetectorStamp(1), true), writes.Single(), "the last run's counter is erased and restarted");
            Assert.IsTrue(QuestTrackerDetectors.PlanTracked(g, catalog, running, true, new DetectorTrigger.Observe()).Count > 0);
        }

        [TestMethod]
        public void RetrackErase_InANewRun_DropsOnlyTheLastRunsRows()
        {
            var g = Guide("D", new[] { Step("a", Stamp("Start")), Step("k", KillDet(3, 5)), Step("e", KillDet(1, 6)), Step("fin", Stamp("Done")) }, complete: Stamp("Done"));
            var f = Finished().Stamp("Start", 2, Now).Stamp(g.DetectorStamp(1), 1, Now).Stamp(g.DetectorStamp(2), 1, F);

            // The release write (latched to not latched) and switching to another guide both run the leave rule.
            foreach (var next in new[] { "v1|D", null })
                CollectionAssert.AreEqual(new[] { g.DetectorStamp(2) }, QuestTrackerDetectors.RetrackErase("v1|D|done", next, Catalog(g), f).Select(w => w.Stamp).ToArray(), next ?? "untrack");

            var idle = Finished().Stamp(g.DetectorStamp(1), 1, Now);
            Assert.AreEqual(1, QuestTrackerDetectors.RetrackErase("v1|D|done", null, Catalog(g), idle).Count, "control: with no new run the leave rule drops every row");
        }

        [TestMethod]
        public void CompletionWrites_NoRowForAStaleLatch()
        {
            var catalog = Catalog(KillTask());

            Assert.AreEqual(0, QuestTrackerDetectors.CompletionWrites("v1|K|done", null, catalog, Finished().Stamp("Kills", 0, Now)).Count);
            Assert.AreEqual(1, QuestTrackerDetectors.CompletionWrites("v1|K|done", null, catalog, Finished()).Count, "control");
        }

        [TestMethod]
        public void Marker_IsNoQuestStamp_AndIsWatchedForAGuideInScope()
        {
            Assert.IsFalse(QuestStamps.IsEligible(KillTask().RunMarkerStamp));
            Assert.AreEqual(0, QuestStamps.CountEligible(new[] { KillTask().RunMarkerStamp }));
            Assert.IsTrue(KillTask().WatchesStamp("QuestTracker:K::again"));
            Assert.IsFalse(KillTask(resetOn: "Reset").WatchesStamp("QuestTracker:K::again"));
        }

        [TestMethod]
        public void AWrappedGuide_FollowsItsWrappersRun()
        {
            var inner = Guide("Inner", new[] { Step("x", Stamp("X")) });
            var wrapper = Guide("W", new[]
            {
                Step("s", Stamp("Start")),
                new QuestGuideStep("wrap", "Step wrap", Manual(), null, null, Array.Empty<QuestLocation>(), false, Guide: new QuestGuideInnerRef("Inner", "x")),
                Step("fin", Stamp("Done")),
            }, complete: Stamp("Done"));
            var bound = Catalog(wrapper, inner).WrapsOf(wrapper)[0].Bound;
            var f = Finished().Stamp("Start", 2, Now).Stamp("X", 1, F);

            Assert.AreEqual(F + 1, QuestTrackerEvaluator.RunStart(bound, f));
            Assert.AreEqual(QuestStepState.Current, Eval(bound, f).Steps[0].State, "the last run's sub-step stamp does not count");
        }

        [TestMethod]
        public void WarmStamps_HoldTheStepStampsOfAGuideInScope_AndOnlyTheCooldownOtherwise()
        {
            var g = Guide("K", new[] { Step("a", Stamp("A")), Step("o", Count("O", 2), optional: true), Step("t", All(Stamp("Done"), Item(3))) }, complete: Stamp("Done"));

            CollectionAssert.AreEqual(new[] { "Done", "A", "O" }, QuestTrackerFeed.DistinctCooldownStamps(new[] { g }));
            CollectionAssert.AreEqual(new[] { "A" }, g.RepeatSignStamps.ToArray(), "required steps before the finish only");
            CollectionAssert.AreEqual(new[] { "Done" }, QuestTrackerFeed.DistinctCooldownStamps(new[] { KillTask(resetOn: "Reset") }));
        }

        // ------------------------------------------------------------------ shared signs, erased signs, counters

        private static QuestGuideCatalog shipped;

        private static QuestGuideCatalog Shipped => shipped ??= QuestGuideCatalog.Load(ShippedGuides.Folder());

        /// <summary>The guide's finish stamp held since F, repeatable with its real 20 h cooldown, now two days on.</summary>
        private static FakeTrackerFacts FinishedShipped(QuestGuide g, long now = F + 200_000)
            => new FakeTrackerFacts { NowUnix = now }.Stamp(g.RepeatFinishStamp, 1, F)
                .WorldRow(g.RepeatFinishStamp, -1, 72_000).WorldQuest(g.RepeatFinishStamp, F + 72_000);

        [TestMethod]
        public void SharedStamp_IsNoSign_AnywhereInTheCatalog_InAnyCase_InsideAnyOfAndAllOf()
        {
            QuestGuide A() => Guide("A", new[] { Step("s", Stamp("Shared")), Step("o", Stamp("Own")), Step("fin", Stamp("Done")) }, complete: Stamp("Done"));
            var other = Guide("B", new[] { Step("o", Any(All(Count("SHARED", 2), Item(1)), Item(2)), optional: true) });

            var alone = A();
            var catalogAlone = Catalog(alone);
            CollectionAssert.AreEqual(new[] { "Shared", "Own" }, alone.RepeatSignStamps.ToArray(), "control");
            Assert.AreSame(alone, catalogAlone.SignGuide("shared"));

            var a = A();
            var catalog = Catalog(a, other);
            CollectionAssert.AreEqual(new[] { "Own" }, a.RepeatSignStamps.ToArray());
            Assert.IsNull(catalog.SignGuide("Shared"));
            Assert.AreSame(a, catalog.SignGuide("OWN"));
            Assert.IsNull(catalog.SignGuide("Done"), "the finish stamp is no sign");
        }

        [TestMethod]
        public void Shipped_AssaultQuestHigh_AnotherWingsKill_IsNoSign()
        {
            var g = Shipped.Get("AssaultQuestHigh");
            Assert.AreEqual("TurshTotemHighComplete_0511", g.RepeatFinishStamp);
            Assert.IsNull(Shipped.SignGuide("AssaultVaultAccessGranted0105"));

            var f = FinishedShipped(g).Stamp("AssaultVaultAccessGranted0105", 2, F + 150_000);

            Assert.IsTrue(Eval(g, f, latched: true).Complete);
            Assert.IsTrue(QuestTrackerEvaluator.LatchStands(g, true, f));
            Assert.IsNull(QuestTrackerDesktopLatch.Released("v1|AssaultQuestHigh|done", Shipped, f));
        }

        [TestMethod]
        public void Shipped_CrystalStaff_TheCounterErasedMidRun_StaysANewRun()
        {
            const string counter = "SandMiniOne_CrittersKilled_0511";
            var g = Shipped.Get("TheCrystalStaffOfTheAnekshay");
            Assert.AreSame(g, Shipped.SignGuide(counter));

            // Accepted again after the cooldown and 20 killed; then the Altar erases the counter and hands out the staff.
            var f = FinishedShipped(g).Items(71382, 1).Stamp(counter, 20, F + 150_000);
            Assert.IsFalse(Eval(g, f).Complete);

            var write = QuestTrackerDetectors.SignMarkerWrite(g, f, counter);
            Assert.AreEqual(new DetectorWrite(g.RunMarkerStamp, false), write);
            f.NowUnix = F + 150_001;
            Apply(f, new[] { write.Value });
            f.Erase(counter);

            var ev = Eval(g, f, latched: true);
            Assert.IsFalse(ev.Complete);
            Assert.IsTrue(ev.Started);
            Assert.IsNull(QuestTrackerDesktopLatch.Latched("v1|TheCrystalStaffOfTheAnekshay", Shipped, f), "does not latch");
            Assert.IsTrue(Eval(g, FinishedShipped(g).Items(71382, 1)).Complete, "control: without the marker the erase reads complete");
        }

        [TestMethod]
        public void SignMarker_WrittenOncePerRun_AndOnlyForASignOfAFinishedGuide()
        {
            var g = KillTask();
            FakeTrackerFacts Counting(int solves = 1, long now = Now) => Finished(now: now).Stamp("Kills", solves, now);

            Assert.AreEqual(new DetectorWrite(g.RunMarkerStamp, false), QuestTrackerDetectors.SignMarkerWrite(g, Counting(), "Kills"));
            Assert.AreEqual(new DetectorWrite(g.RunMarkerStamp, true), QuestTrackerDetectors.SignMarkerWrite(g, Counting().Stamp(g.RunMarkerStamp, 1, F), "Kills"), "a stale marker is rewritten");
            Assert.IsNull(QuestTrackerDetectors.SignMarkerWrite(g, Counting().Stamp(g.RunMarkerStamp, 1, F + 1), "Kills"), "one per run");
            Assert.IsNull(QuestTrackerDetectors.SignMarkerWrite(g, Counting().Erase("Done"), "Kills"), "never finished");
            Assert.IsNull(QuestTrackerDetectors.SignMarkerWrite(g, Counting().WorldRow("Done", 1, Delta), "Kills"), "once-only");
            Assert.IsNull(QuestTrackerDetectors.SignMarkerWrite(g, new FakeTrackerFacts { NowUnix = Now }.Stamp("Done", 1, F).Stamp("Kills", 1, Now), "Kills"), "cold");
            Assert.IsNull(QuestTrackerDetectors.SignMarkerWrite(g, Counting().Erase("Kills"), "Kills"), "an erase is no sign");

            // A counter above 0 is marked while the cooldown still runs; a counter at 0 is not, until the cooldown is over.
            Assert.IsNotNull(QuestTrackerDetectors.SignMarkerWrite(g, Counting(1, C - 1), "Kills"));
            Assert.IsNull(QuestTrackerDetectors.SignMarkerWrite(g, Counting(0, C - 1), "Kills"));
            Assert.IsNotNull(QuestTrackerDetectors.SignMarkerWrite(g, Counting(0, C), "Kills"));

            // A plain stamp sign keeps the at-or-after-the-cooldown rule.
            var plain = Guide("P", new[] { Step("a", Stamp("A")), Step("fin", Stamp("Done")) }, complete: Stamp("Done"));
            Assert.IsNull(QuestTrackerDetectors.SignMarkerWrite(plain, Finished(now: C - 1).Stamp("A", 1, C - 1), "A"));
            Assert.IsTrue(Eval(plain, Finished().Stamp("A", 1, C - 1)).Complete);
            Assert.IsNotNull(QuestTrackerDetectors.SignMarkerWrite(plain, Finished().Stamp("A", 1, C), "A"));
        }

        [TestMethod]
        public void Shipped_PvpDaily_WinsDuringTheCooldown_AreTheNewRun()
        {
            const string counter = "PvpDailyCarnageCount";
            var g = Shipped.Get("PvpDailyCarnage");
            Assert.IsTrue(g.IsCountSign(counter));
            Assert.AreSame(g, Shipped.SignGuide(counter));

            // Turned in at F (the counter recreated at 0); five wins the same evening; looked at the next day.
            var f = FinishedShipped(g).Stamp(counter, 5, F + 3_600);
            var ev = Eval(g, f, latched: true);

            Assert.IsFalse(ev.Complete);
            CollectionAssert.AreEqual(new[] { QuestStepState.Done, QuestStepState.Done, QuestStepState.Current }, States(ev));
            Assert.AreEqual((ushort)5, ev.Steps[1].Have);
            Assert.AreEqual((ushort)5, ev.Steps[1].Need);

            // Never raised after the turn-in: done and available again, whichever second the turn-in wrote the 0.
            foreach (var at in new[] { F, F + 1 })
                Assert.IsTrue(Eval(g, FinishedShipped(g).Stamp(counter, 0, at), latched: true).Complete, at.ToString());

            // On cooldown the wins change nothing yet.
            Assert.IsTrue(Eval(g, FinishedShipped(g, now: F + 4_000).Stamp(counter, 5, F + 3_600)).Complete);
        }

        [TestMethod]
        public void Shipped_CompletesWithAMin_AreOutOfScope()
        {
            foreach (var id in new[] { "DerethExploration", "DarkRecordings", "FateOfBaelZharon", "ShadowCommunication", "StrangeCrystal" })
                Assert.IsNull(Shipped.Get(id).RepeatFinishStamp, id);
        }

        // ------------------------------------------------------------------ the feed and /quest next

        private static FeedRig Rig(string primary)
            => new(facts: new FakeTrackerFacts { NowUnix = Now }) { Catalog = Catalog(KillTask()), Primary = primary };

        [TestMethod]
        public void Feed_ANewRunUnderTheLatch_WritesThePrimaryBack_AndShowsTheNewRun()
        {
            var rig = Rig("v1|K|done");
            rig.Facts.Stamp("Done", 1, F).WorldRow("Done", -1, Delta).WorldQuest("Done", C);
            rig.Tick();
            Assert.AreEqual("v1|K|done", rig.Primary);
            Assert.IsTrue((rig.Decode().Flags & QuestBlockFlags.Complete) != 0);

            rig.Facts.Stamp("Kills", 0, Now);
            rig.Feed.OnQuestChanged("Kills");
            rig.Tick(1_000);

            Assert.AreEqual("v1|K", rig.Primary);
            var view = rig.Decode();
            Assert.IsTrue((view.Flags & QuestBlockFlags.Complete) == 0);
            CollectionAssert.AreEqual(new[] { QuestStepState.Current, QuestStepState.Todo }, view.States.ToArray());
        }

        [TestMethod]
        public void Feed_ColdRows_DoNotLatch_AndAreResentOnceLoaded()
        {
            var rig = Rig("v1|K");
            rig.WarmReady = false;
            rig.Facts.Stamp("Done", 1, F).Stamp("Kills", 0, Now);
            rig.Tick();

            Assert.IsTrue((rig.Decode().Flags & QuestBlockFlags.Complete) != 0, "cold: as before the rule");
            Assert.AreEqual("v1|K", rig.Primary, "no latch written from a cold cache");

            rig.WarmReady = true;
            rig.Facts.WorldRow("Done", -1, Delta).WorldQuest("Done", C);
            rig.Tick(1_000);

            Assert.IsTrue((rig.Decode().Flags & QuestBlockFlags.Complete) == 0);
            Assert.AreEqual("v1|K", rig.Primary);
        }

        [TestMethod]
        public void Feed_ColdRows_WithNoPossibleSign_StillLatchAtOnce()
        {
            var rig = Rig("v1|K");
            rig.WarmReady = false;
            rig.Facts.Stamp("Kills", 5, F - 1).Stamp("Done", 1, F);
            rig.Tick();

            Assert.AreEqual("v1|K|done", rig.Primary);
            Assert.IsFalse(QuestTrackerEvaluator.MayBeANewRun(KillTask(), rig.Facts));
            Assert.IsTrue(QuestTrackerEvaluator.MayBeANewRun(KillTask(), rig.Facts.Stamp("Kills", 0, F + 1)), "control");
        }

        [TestMethod]
        public void QuestNext_UnderAStaleLatch_ShowsTheNewRun()
        {
            var primary = "v1|K|done";
            var f = Finished().Stamp("Kills", 0, Now);
            var catalog = Catalog(KillTask());

            var lines = QuestTrackerCommandService.NextLines(new QuestTrackerCommandEnvironment
            {
                Facts = f,
                ReadPrimary = () => primary,
                WritePrimary = v => primary = v,
                Catalog = () => catalog,
                NowUnix = () => (uint)Now,
            });

            Assert.AreEqual("v1|K", primary);
            Assert.IsFalse(lines[0].Contains("(complete)"), lines[0]);
            Assert.IsTrue(lines[1].StartsWith("[>]", StringComparison.Ordinal), lines[1]);
        }

        // ------------------------------------------------------------------ the Player wiring (no Player in this harness: secondary source pins)

        private const string PlayerFile = "Source/ACE.Server/WorldObjects/Player_QuestTracker.cs";

        private static string Method(string signature) => PooledLootSourceText.MethodBody(PooledLootSourceText.Read(PlayerFile), signature);

        /// <summary>The source with every run of whitespace as one space, so a reindent does not break a pin.</summary>
        private static string Flat(string text) => System.Text.RegularExpressions.Regex.Replace(text, "\\s+", " ");

        [TestMethod]
        public void Player_TheLatchHelper_TheMarkerGuard_AndTheNavWarm_AreAsWritten()
        {
            StringAssert.Contains(Flat(PooledLootSourceText.Read(PlayerFile)),
                "private bool QuestLatchStands(QuestGuide guide, bool latched) => latched && (guide.RepeatFinishStamp == null || QuestTrackerEvaluator.LatchStands(guide, latched, QuestLatchFacts));");
            StringAssert.Contains(Flat(Method("private void NoteQuestRunMarkerPending(")),
                "if (guide?.RepeatFinishStamp != null && QuestManager.HasQuest(guide.RepeatFinishStamp) && !WorldQuestStatusQuestCache.Instance.EnsureCached(guide.WarmStamps)) questRunMarkerPending = guide.Id;");
            StringAssert.Contains(Flat(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Nav.cs")),
                "if (guide.WarmStamps.Count > 0) WorldQuestStatusQuestCache.Instance.EnsureCached(guide.WarmStamps);");
        }

        [TestMethod]
        public void Player_SignStampsAreQueuedByTheHook_AndARowsStillLoadingStampIsAskedAgain()
        {
            StringAssert.Contains(Flat(Method("public void OnQuestTrackerStamp(")), "if (QuestGuideCatalog.Current.SignGuide(questName) != null) LazyInitializer.EnsureInitialized(ref questSignPending).Enqueue(questName);");
            StringAssert.Contains(Method("public void CheckQuestTrackerLeave("), "RunQuestSignMarkers()");
            StringAssert.Contains(Flat(Method("private void RunQuestSignMarkers(")),
                "if (!WorldQuestStatusQuestCache.Instance.EnsureCached(guide.WarmStamps)) { questSignPending.Enqueue(stamp); continue; }");
        }

        [TestMethod]
        public void Player_EveryLatchEarlyReturn_AsksWhetherTheLatchStands()
        {
            foreach (var signature in new[]
            {
                "private void RunQuestTrackerEnterCheck(", "public void OnQuestTrackerKill(", "private void OnQuestTrackerHandIn(",
                "private void OnQuestTrackerTalk(", "private void RunQuestTrackerChain(",
            })
                StringAssert.Contains(Method(signature), "QuestLatchStands(guide, latched)", signature);

            StringAssert.Contains(Method("public bool QuestTrackerWatchesKill("), "!QuestLatchStands(guide, latched)");
            StringAssert.Contains(Method("public void QueueQuestTrackerTalk("), "QuestLatchStands(tracked, latched)");
            StringAssert.Contains(Method("private void RunQuestTrackerObserve("), "if (latched && ReleaseStaleQuestLatch())");
            StringAssert.Contains(Method("private void RunDesktopQuestLatch("), "if (ReleaseStaleQuestLatch())");
            StringAssert.Contains(Method("private void RunDesktopQuestLatch("), "EnsureCached(tracked.WarmStamps)");
            StringAssert.Contains(Method("private bool ReleaseStaleQuestLatch("), "WriteQuestTrackerPrimary(released)");
            StringAssert.Contains(Method("private void WriteQuestTrackerPrimary("), "NoteQuestRunMarkerPending(value)");
            StringAssert.Contains(Method("public void CheckQuestTrackerLeave("), "RunQuestRunMarker()");
            StringAssert.Contains(Method("private void RunQuestRunMarker("), "QuestTrackerDetectors.RunMarkerWrite(guide, QuestLatchFacts)");
        }
    }
}
