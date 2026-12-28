using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.Tests.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    [TestClass]
    public class QuestTrackerFeedTests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private static AbsoluteLocation At(uint cell, double x = 10, double y = 20, double z = 0) => new(cell, x, y, z, null);

        /// <summary>Two steps: one inside dungeon A (a portal from Holtburg leads there), one in Shoushi.</summary>
        private static QuestGuide TwoStep() => Guide("Two", new[]
        {
            Step("a", Stamp("A"), pin: At(Fx.InCell(Fx.A), 50, 50)),
            Step("b", Stamp("B"), pin: At(Fx.OutCell(Fx.Shoushi), 7, 8)),
        }, title: "Two Steps", wiki: "https://wiki.example/Two");

        private static FeedRig Rig(QuestGuide g = null, PortalGraph graph = null, Position where = null)
        {
            g ??= TwoStep();
            graph ??= Fx.Graph(Fx.Edge(Fx.Holtburg, Fx.A, "Mine Entrance", x: 100f, y: 110f, z: 12f));
            return new FeedRig(where, graph) { Catalog = Catalog(g), Primary = "v1|" + g.Id };
        }

        // ------------------------------------------------------------------ the first answer

        [TestMethod]
        public void Subscribe_NoPrimary_AnswersTheEmptyTracker_Golden()
        {
            var rig = new FeedRig();
            rig.Tick();

            Assert.AreEqual(1, rig.Sent.Count);
            Assert.AreEqual(QuestTrackerWireTests.GoldenTrackerEmptyHex, rig.LastHex);
            Assert.IsNull(rig.Feed.HookGuide, "nothing to watch");
        }

        [TestMethod]
        public void Subscribe_WithAPrimary_SendsTheEvaluatedTracker_PinIncluded()
        {
            var rig = Rig();
            rig.Facts.Stamp("Unrelated");
            rig.Tick();

            var d = rig.Decode();
            Assert.AreEqual(QuestBlockFlags.HasQuest, d.Flags);
            Assert.AreEqual("Two", d.QuestId);
            Assert.AreEqual("Two Steps", d.Title);
            Assert.AreEqual("https://wiki.example/Two", d.Wiki);
            Assert.AreEqual(0, d.Current);
            CollectionAssert.AreEqual(new[] { QuestStepState.Current, QuestStepState.Todo }, d.States.ToArray());

            Assert.IsTrue(d.HasPin);
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.IndoorMarker, d.PinMode, "the pin is in dungeon A: the target's space, though the player is outdoors");
            Assert.AreEqual((ACE.Server.QuestTracker.QuestPinFlags)0, d.PinFlags);
            Assert.AreEqual(Fx.InCell(Fx.A), d.PinCell);
            Assert.AreEqual(50f, d.PinX, "on the target, not on the Mine Entrance portal");
            Assert.AreEqual("Step a", d.PinLabel);
        }

        // ------------------------------------------------------------------ coalescing

        [TestMethod]
        public void ManyHooksInsideTheWindow_GiveOneEvaluation()
        {
            var rig = Rig();
            rig.Tick();
            Assert.AreEqual(1, rig.Feed.EvaluationCount);

            rig.Facts.Stamp("A");

            for (var i = 0; i < 50; i++)
                rig.Feed.OnQuestChanged("A");

            Assert.IsTrue(rig.Feed.IsDirty);
            rig.Tick(100);
            Assert.AreEqual(1, rig.Feed.EvaluationCount, "inside the 250 ms window: nothing evaluated yet");

            rig.Tick(150);
            Assert.AreEqual(2, rig.Feed.EvaluationCount, "50 hooks, ONE evaluation");
            Assert.AreEqual(QuestStepState.Done, rig.Decode().Steps[0].State);

            rig.Tick(250);
            rig.Tick(250);
            Assert.AreEqual(2, rig.Feed.EvaluationCount, "no more hooks, no more evaluations");
        }

        [TestMethod]
        public void HooksBeforeTheFirstFlush_AndTheSubscribe_AreOneEvaluation()
        {
            var rig = Rig();

            for (var i = 0; i < 10; i++)
                rig.Feed.OnQuestChanged("A");

            rig.Tick();
            Assert.AreEqual(1, rig.Feed.EvaluationCount);
            Assert.AreEqual(1, rig.Sent.Count);
        }

        [TestMethod]
        public void AnEvaluationThatChangesNothing_SendsNothing()
        {
            var rig = Rig();
            rig.Tick();

            rig.Feed.OnQuestChanged("A"); // the stamp was touched but the checklist did not change
            rig.Tick(300);

            Assert.AreEqual(2, rig.Feed.EvaluationCount);
            Assert.AreEqual(1, rig.Sent.Count, "an identical tracker is not re-sent");
        }

        [TestMethod]
        public void ASecondSubscribe_ResendsTheTrackerEvenWhenUnchanged()
        {
            var rig = Rig();
            rig.Tick();

            rig.Feed.Resync();
            rig.Tick();

            Assert.AreEqual(2, rig.Sent.Count);
            Assert.AreEqual(rig.Sent[0].Length, rig.Sent[1].Length);
        }

        // ------------------------------------------------------------------ the hook filters

        [TestMethod]
        public void AStampOutsideTheGuide_IsIgnored_AndAGuideStampIsNot()
        {
            var rig = Rig();
            rig.Tick();

            rig.Feed.OnQuestChanged("SomeOtherQuest");
            rig.Feed.OnQuestsChanged(new[] { "X", "Y" });
            rig.Feed.OnQuestChanged(null);
            rig.Feed.OnQuestChanged("");
            Assert.IsFalse(rig.Feed.IsDirty);

            rig.Feed.OnQuestChanged("b"); // OrdinalIgnoreCase, as the registry compares
            Assert.IsTrue(rig.Feed.IsDirty);
        }

        [TestMethod]
        public void OnQuestsChanged_DirtiesWhenAnyNameIsInTheGuide()
        {
            var rig = Rig();
            rig.Tick();

            rig.Feed.OnQuestsChanged(new[] { "X", "A" });
            Assert.IsTrue(rig.Feed.IsDirty);
        }

        [TestMethod]
        public void AnItemTheGuideDoesNotReference_IsIgnored()
        {
            var g = Guide("Items", new[] { Step("a", Item(29336)) });
            var rig = Rig(g);
            rig.Tick();

            rig.Feed.OnItemChanged(111u);
            Assert.IsFalse(rig.Feed.IsDirty);

            rig.Feed.OnItemChanged(29336u);
            Assert.IsTrue(rig.Feed.IsDirty);
        }

        [TestMethod]
        public void ItemHooks_OnAGuideWithNoItems_NeverDirty()
        {
            var rig = Rig();
            rig.Tick();

            rig.Feed.OnItemChanged(29336u);
            Assert.IsFalse(rig.Feed.IsDirty);
        }

        [TestMethod]
        public void WithNoPrimaryQuest_EveryHookIsInert()
        {
            var rig = new FeedRig { Catalog = Catalog(TwoStep()) };
            rig.Tick();

            rig.Feed.OnQuestChanged("A");
            rig.Feed.OnItemChanged(1u);
            Assert.IsFalse(rig.Feed.IsDirty);
        }

        // ------------------------------------------------------------------ the pin: when it is resolved

        [TestMethod]
        public void PinIsNotResolvedOnEveryTick_NorOnEveryEvaluation()
        {
            var rig = Rig();
            rig.Tick();
            Assert.AreEqual(1, rig.Feed.PinResolveCount);

            for (var i = 0; i < 20; i++)
                rig.Tick(100);

            rig.Feed.OnQuestChanged("A"); // an evaluation, but the stamp is not set: the same step
            rig.Tick(300);
            Assert.AreEqual(1, rig.Feed.PinResolveCount, "plain ticks and a same-step evaluation reuse the pin");

            rig.Where = Fx.Pos(Fx.OutCell(Fx.Shoushi)); // outdoor to outdoor: the SpaceKey is unchanged
            rig.Tick(300);
            Assert.AreEqual(1, rig.Feed.PinResolveCount, "walking across the overworld does not recompute");
        }

        [TestMethod]
        public void PinIsResolvedAgainOnASpaceChange()
        {
            var rig = Rig();
            rig.Tick();

            rig.Where = Fx.Pos(Fx.InCell(Fx.A), 5, 5); // taken the portal: now in the target's dungeon
            rig.Tick(QuestTrackerFeed.CoalesceMs);

            Assert.AreEqual(2, rig.Feed.PinResolveCount);
            var d = rig.Decode();
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.IndoorMarker, d.PinMode);
            Assert.AreEqual((ACE.Server.QuestTracker.QuestPinFlags)0, d.PinFlags, "the target itself, not a route portal");
            Assert.AreEqual(50f, d.PinX);
        }

        [TestMethod]
        public void PinIsResolvedAgainWhenACornerDungeonCellIsEnteredInsideOneLandblock()
        {
            const ushort mixed = 0x02FC; // north-west corner: outdoor ground and a dungeon in one landblock
            var basis = Rig();
            var rig = new FeedRig(Fx.Pos(Fx.OutCell(mixed)), dungeon: lb => lb == mixed || Fx.IsDungeon(lb))
            {
                Catalog = basis.Catalog,
                Primary = basis.Primary,
            };
            rig.Tick();
            rig.Tick(QuestTrackerFeed.CoalesceMs);
            Assert.AreEqual(1, rig.Feed.PinResolveCount, "control: standing still does not recompute");

            rig.Where = Fx.Pos(Fx.InCell(mixed));
            rig.Tick(QuestTrackerFeed.CoalesceMs);

            Assert.AreEqual(2, rig.Feed.PinResolveCount);
        }

        [TestMethod]
        public void PinIsResolvedAgainWhenAWorldEventStartsOrStops()
        {
            // The placement lookup prefers live places by the live event state (GeneratorEventGate): the feed's cached pin must be asked for again when an event flips,
            // or a pin that was empty while the event was off stays empty after it starts.
            var rig = Rig();
            rig.Tick();
            Assert.AreEqual(1, rig.Feed.PinResolveCount);

            rig.Tick(QuestTrackerFeed.CoalesceMs);
            Assert.AreEqual(1, rig.Feed.PinResolveCount, "the control: with no event flip the pin is reused");

            rig.SeasonEpoch++;
            rig.Tick(QuestTrackerFeed.CoalesceMs);

            Assert.AreEqual(2, rig.Feed.PinResolveCount, "the event epoch moved: the pin is resolved again");
        }

        [TestMethod]
        public void PinIsResolvedAgainWhenTheStepChanges()
        {
            var rig = Rig();
            rig.Tick();

            rig.Facts.Stamp("A");
            rig.Feed.OnQuestChanged("A");
            rig.Tick(300);

            Assert.AreEqual(2, rig.Feed.PinResolveCount);
            var d = rig.Decode();
            Assert.AreEqual(1, d.Current);
            Assert.AreEqual(7f, d.PinX);
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.Beam, d.PinMode);
        }

        [TestMethod]
        public void CompletingTheQuest_ClearsThePin()
        {
            var rig = Rig();
            rig.Tick();
            Assert.IsTrue(rig.Decode().HasPin);

            rig.Facts.Stamp("TwoDone");
            rig.Feed.OnQuestChanged("TwoDone");
            rig.Tick(300);

            var d = rig.Decode();
            Assert.IsFalse(d.HasPin);
            Assert.AreEqual(0xFF, d.Current);
            Assert.AreEqual(QuestBlockFlags.HasQuest | QuestBlockFlags.Complete, d.Flags);
        }

        [TestMethod]
        public void WhileThePortalGraphIsStillBuilding_ThePinIsSentAtOnce_AndNotAskedAgain()
        {
            var rig = new FeedRig(graph: null) { Catalog = Catalog(TwoStep()), Primary = "v1|Two" };
            rig.Tick();

            var d = rig.Decode();
            Assert.IsTrue(d.HasPin, "the pin no longer waits on the graph");
            Assert.AreEqual(Fx.InCell(Fx.A), d.PinCell);
            Assert.AreEqual(1, rig.Feed.PinResolveCount);

            for (var i = 0; i < 20; i++)
                rig.Tick(100);

            Assert.AreEqual(1, rig.Feed.PinResolveCount, "no pending retry once a second");
        }

        [TestMethod]
        public void AFailedGraph_IsNoLongerAnX_AndIsNotRetried()
        {
            var rig = new FeedRig(graph: null) { Catalog = Catalog(TwoStep()), Primary = "v1|Two", GraphFailed = true };
            rig.Tick();

            var d = rig.Decode();
            Assert.IsTrue(d.HasPin);
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.IndoorMarker, d.PinMode);
            Assert.AreEqual(Fx.InCell(Fx.A), d.PinCell, "the pin sits on the target");

            rig.Tick(29_000);
            rig.Tick(1_000);
            Assert.AreEqual(1, rig.Feed.PinResolveCount, "no 30 s failed-graph retry");
        }

        [TestMethod]
        public void ARePinResolve_AfterTheReload_StillPinsTheTarget_NoPortalIsRemembered()
        {
            var one = Fx.Edge(Fx.Holtburg, Fx.A, "One", x: 100f, y: 100f, wcid: 1);
            var two = Fx.Edge(Fx.Holtburg, Fx.A, "Two", x: 90f, y: 100f, wcid: 2);
            var rig = Rig(graph: Fx.Graph(one, two), where: Fx.Pos(Fx.OutCell(Fx.Holtburg), 105f, 100f));
            rig.Tick();
            Assert.AreEqual(50f, rig.Decode().PinX);

            rig.Where = Fx.Pos(Fx.OutCell(Fx.Holtburg), 80f, 100f);
            rig.Epoch++;
            rig.Tick(300);

            Assert.AreEqual(2, rig.Feed.PinResolveCount);
            Assert.AreEqual(50f, rig.Decode().PinX);
            Assert.AreEqual("Step a", rig.Decode().PinLabel);
        }

        // ------------------------------------------------------------------ reload

        [TestMethod]
        public void AReloadEpoch_MakesTheFeedReEvaluate_AndPickUpTheNewCatalog()
        {
            var rig = Rig();
            rig.Tick();
            Assert.AreEqual(1, rig.Feed.EvaluationCount);

            var renamed = Guide("Two", new[] { Step("a", Stamp("A")) }, title: "Renamed");
            rig.Catalog = Catalog(renamed);
            rig.Epoch++;

            rig.Tick(QuestTrackerFeed.CoalesceMs);
            Assert.AreEqual(2, rig.Feed.EvaluationCount);
            Assert.AreEqual("Renamed", rig.Decode().Title);
            Assert.AreEqual(2, rig.Feed.PinResolveCount, "a reload re-resolves the pin (the new guide has no pin on this step: none)");
            Assert.IsFalse(rig.Decode().HasPin);
        }

        // ------------------------------------------------------------------ the primary quest

        [TestMethod]
        public void AMissingGuide_SetsGuideMissing_AndKeepsTheKnownTitleAndWikiLink()
        {
            var rig = Rig();
            rig.Tick();
            Assert.AreEqual(QuestBlockFlags.HasQuest, rig.Decode().Flags);

            rig.Catalog = QuestGuideCatalog.Empty; // the guide file was removed, then reloaded
            rig.Epoch++;
            rig.Tick(QuestTrackerFeed.CoalesceMs);

            var d = rig.Decode();
            Assert.AreEqual(QuestBlockFlags.HasQuest | QuestBlockFlags.GuideMissing, d.Flags);
            Assert.AreEqual("Two", d.QuestId);
            Assert.AreEqual("Two Steps", d.Title, "the title it showed before");
            Assert.AreEqual("https://wiki.example/Two", d.Wiki, "the wiki link survives the guide");
            Assert.AreEqual(0, d.Steps.Count);
            Assert.IsFalse(d.HasPin);
            Assert.AreEqual(0xFF, d.Current);
            Assert.IsNull(rig.Feed.HookGuide);
        }

        [TestMethod]
        public void AGuideThatWasNeverKnown_IsMissing_WithTheIdAsItsTitle()
        {
            var rig = new FeedRig { Primary = "v1|NeverExisted" };
            rig.Tick();

            var d = rig.Decode();
            Assert.AreEqual(QuestBlockFlags.HasQuest | QuestBlockFlags.GuideMissing, d.Flags);
            Assert.AreEqual("NeverExisted", d.QuestId);
            Assert.AreEqual("NeverExisted", d.Title);
            Assert.AreEqual("", d.Wiki);
        }

        [TestMethod]
        public void AnUnknownVersionOrDamagedValue_IsGuideMissing_AndNothingThrows()
        {
            foreach (var bad in new[] { "v2|TrainingAcademy", "garbage", "v1|", "v1|has space", "v1|" + new string('x', 60), "|v1|X" })
            {
                var rig = new FeedRig { Primary = bad, Catalog = Catalog(TwoStep()) };
                rig.Tick();

                var d = rig.Decode();
                Assert.AreEqual(QuestBlockFlags.HasQuest | QuestBlockFlags.GuideMissing, d.Flags, bad);
                Assert.AreEqual("", d.QuestId, bad);
            }
        }

        [TestMethod]
        public void Track_ByIdOrTitlePrefix_WritesTheV1Value_AndAnswersTheTracker()
        {
            var rig = new FeedRig { Catalog = Catalog(TwoStep(), Academy()) };
            rig.Tick();

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Track, 0, "training"));
            Assert.AreEqual("v1|TrainingAcademy", rig.Primary);
            rig.Tick(10);

            Assert.AreEqual("TrainingAcademy", rig.Decode().QuestId);

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Track, 0, "TWO"));
            Assert.AreEqual("v1|Two", rig.Primary, "an exact id, any case");
        }

        [TestMethod]
        public void Track_ALockedGuide_IsRefused_PrimaryUnchanged_AndOneChatLine()
        {
            var said = new List<string>();
            var locked = Guide("Gated", new[] { Step("a", Stamp("GatedA")) }, title: "Gated Quest", requires: new QuestCondition[] { Stamp("Flag") });
            var rig = new FeedRig(say: said.Add) { Catalog = Catalog(locked, TwoStep()), Primary = "v1|Two" };
            rig.Tick();

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Track, 0, "Gated"));
            rig.Tick(10);

            Assert.AreEqual("v1|Two", rig.Primary);
            Assert.AreEqual("Gated Quest needs an earlier quest first.", said.Single());
        }

        [TestMethod]
        public void Track_AnInProgressGuideWhoseGateFails_IsTracked()
        {
            var said = new List<string>();
            var g = Guide("Gated", new[] { Step("a", Stamp("GatedA")) }, title: "Gated Quest", requires: new QuestCondition[] { Stamp("Flag") });
            var rig = new FeedRig(say: said.Add) { Catalog = Catalog(g, TwoStep()), Primary = "v1|Two" };
            rig.Facts.Stamp("GatedA");
            rig.Tick();

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Track, 0, "Gated"));
            rig.Tick(10);

            Assert.AreEqual("v1|Gated", rig.Primary);
            Assert.AreEqual(0, said.Count);
        }

        [TestMethod]
        public void Track_AnUnknownOrAmbiguousName_ChangesNothing_ButStillAnswers()
        {
            var rig = new FeedRig { Catalog = Catalog(Guide("Alpha", new[] { Step("a", Manual()) }), Guide("Alpine", new[] { Step("a", Manual()) })), Primary = "v1|Alpha" };
            rig.Tick();
            var before = rig.Sent.Count;

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Track, 0, "Al"));
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Track, 0, "nothing"));
            rig.Tick(10);

            Assert.AreEqual("v1|Alpha", rig.Primary);
            Assert.AreEqual(before + 1, rig.Sent.Count, "the two requests coalesce into one forced answer");
        }

        [TestMethod]
        public void Untrack_RemovesThePrimary_AndAnswersTheEmptyTracker()
        {
            var rig = Rig();
            rig.Tick();

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Untrack, 0, ""));
            rig.Tick(10);

            Assert.IsNull(rig.Primary);
            Assert.AreEqual(QuestTrackerWireTests.GoldenTrackerEmptyHex, rig.LastHex);
            Assert.IsNull(rig.Feed.HookGuide);
        }

        // ------------------------------------------------------------------ manual finish (flag bit 6, request op Done)

        private static QuestGuide ManualGuide() => Guide("Walk_About", new[] { Step("a", Manual()) }, complete: Manual(), tier: QuestGuideTier.B, title: "Walk About");

        private static QuestGuide StampGuide() => Guide("Stamped", new[] { Step("a", Stamp("StampedA")) }, complete: Stamp("StampedDone"), title: "Stamped Quest");

        [TestMethod]
        public void ManualFinishFlag_IsSetOnlyForAnIncompleteManualGuide()
        {
            var manual = new FeedRig { Catalog = Catalog(ManualGuide(), StampGuide()), Primary = "v1|Walk_About" };
            manual.Tick();
            Assert.AreEqual(QuestBlockFlags.HasQuest | QuestBlockFlags.ManualFinish, manual.Decode().Flags);

            var stamp = new FeedRig { Catalog = Catalog(ManualGuide(), StampGuide()), Primary = "v1|Stamped" };
            stamp.Tick();
            Assert.AreEqual(QuestBlockFlags.HasQuest, stamp.Decode().Flags, "a stamp-finish guide never offers the button");

            var stampDone = new FeedRig { Catalog = Catalog(StampGuide()), Primary = "v1|Stamped" };
            stampDone.Facts.Stamp("StampedDone");
            stampDone.Tick();
            Assert.AreEqual(QuestBlockFlags.HasQuest | QuestBlockFlags.Complete, stampDone.Decode().Flags);

            var latched = new FeedRig { Catalog = Catalog(ManualGuide()), Primary = "v1|Walk_About|done" };
            latched.Tick();
            Assert.AreEqual(QuestBlockFlags.HasQuest | QuestBlockFlags.Complete, latched.Decode().Flags, "complete clears the flag");
        }

        [TestMethod]
        public void DoneOp_OnAManualGuide_Latches_FlipsTheFlag_AndAnswers()
        {
            var said = new List<string>();
            var rig = new FeedRig(say: said.Add) { Catalog = Catalog(ManualGuide()), Primary = "v1|Walk_About" };
            rig.Tick();
            Assert.AreEqual(QuestBlockFlags.HasQuest | QuestBlockFlags.ManualFinish, rig.Decode().Flags);

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Done, 0, ""));
            rig.Tick(10);

            Assert.AreEqual("v1|Walk_About|done", rig.Primary);
            Assert.AreEqual(QuestBlockFlags.HasQuest | QuestBlockFlags.Complete, rig.Decode().Flags);
            StringAssert.Contains(said.Single(), "marked complete");
        }

        [TestMethod]
        public void DoneOp_OnAStampGuide_WritesNothing_ButStillAnswers()
        {
            var said = new List<string>();
            var rig = new FeedRig(say: said.Add) { Catalog = Catalog(StampGuide()), Primary = "v1|Stamped" };
            rig.Tick();
            var before = rig.Sent.Count;

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Done, 0, ""));
            rig.Tick(10);

            Assert.AreEqual("v1|Stamped", rig.Primary);
            Assert.AreEqual(before + 1, rig.Sent.Count);
            Assert.AreEqual(QuestBlockFlags.HasQuest, rig.Decode().Flags);
            StringAssert.Contains(said.Single(), "finishes on its own");
        }

        [TestMethod]
        public void DoneOp_WithNothingTracked_WritesNothing()
        {
            var said = new List<string>();
            var rig = new FeedRig(say: said.Add) { Catalog = Catalog(ManualGuide()) };
            rig.Tick();

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Done, 0, ""));
            rig.Tick(10);

            Assert.IsNull(rig.Primary);
            Assert.AreEqual(QuestTrackerWireTests.GoldenTrackerEmptyHex, rig.LastHex);
            StringAssert.Contains(said.Single(), "not tracking");
        }

        [TestMethod]
        public void DoneOp_WhenAlreadyDone_WritesNothingMore_SaysSo_AndAnswersOnce()
        {
            var said = new List<string>();
            var rig = new FeedRig(say: said.Add) { Catalog = Catalog(ManualGuide()), Primary = "v1|Walk_About|done" };
            rig.Tick();
            var before = rig.Sent.Count;

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Done, 0, ""));
            rig.Tick(10);

            Assert.AreEqual("v1|Walk_About|done", rig.Primary);
            StringAssert.Contains(said.Single(), "already complete");
            Assert.AreEqual(before + 1, rig.Sent.Count, "one tracker resend");
        }

        [TestMethod]
        public void DoneOp_WhileKillSwitchOff_IsIgnored_AndOnlyDisabledIsSent()
        {
            var said = new List<string>();
            var rig = new FeedRig(say: said.Add) { Catalog = Catalog(ManualGuide()), Primary = "v1|Walk_About" };
            rig.Tick();
            rig.Enabled = false;

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Done, 0, ""));
            rig.Tick(10);

            Assert.AreEqual("v1|Walk_About", rig.Primary, "no latch");
            Assert.AreEqual(0, said.Count, "no chat");
            Assert.AreEqual(QuestTrackerWireTests.GoldenDisabledHex, rig.LastHex, "only Disabled goes out, no tracker");
        }

        // ------------------------------------------------------------------ kill switch, cooldown warm, robustness

        [TestMethod]
        public void KillSwitchFlippedLive_SendsDisabledOnce_ThenFullTrackerWhenBackOn()
        {
            var rig = Rig();
            rig.Tick();
            Assert.AreEqual(1, rig.Sent.Count);

            rig.Enabled = false;
            rig.Tick(250);
            Assert.AreEqual(QuestTrackerWireTests.GoldenDisabledHex, rig.LastHex);

            rig.Feed.OnQuestChanged("A");
            rig.Tick(250);
            rig.Tick(250);
            Assert.AreEqual(2, rig.Sent.Count, "nothing more is sent while disabled");

            rig.Enabled = true;
            rig.Tick(250);
            Assert.AreEqual(3, rig.Sent.Count);
            Assert.AreEqual("Two", rig.Decode().QuestId, "the client gets the whole tracker back");
        }

        [TestMethod]
        public void ColdWorldQuestCache_IsLookedAtAgainSoACooldownIsNotMissed()
        {
            var g = Guide("Cool", new[] { Step("a", Manual()) }, complete: Stamp("Fin"));
            var rig = Rig(g);
            rig.WarmReady = false;
            rig.Tick();

            CollectionAssert.Contains(rig.Warmed, "Fin");
            Assert.AreEqual(0u, rig.Decode().AvailableAt);

            rig.WarmReady = true;
            rig.Facts.NowUnix = 5000;
            rig.Facts.WorldQuest("Fin", 9000);
            rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);

            Assert.AreEqual(9000u, rig.Decode().AvailableAt);
            Assert.AreEqual(QuestBlockFlags.HasQuest | QuestBlockFlags.Cooldown, rig.Decode().Flags);
        }

        [TestMethod]
        public void AThrowingSend_NeverEscapesFlush()
        {
            var rig = new FeedRig();
            var thrower = new QuestTrackerFeed(new QuestTrackerFeedEnvironment
            {
                Facts = rig.Facts,
                ReadPrimary = () => null,
                WritePrimary = _ => { },
                Location = () => rig.Where,
                Send = _ => throw new InvalidOperationException("network down"),
                Pins = new QuestPinPlanner(new QuestPinResolver(() => null), Fx.IsDungeon),
            });

            thrower.Flush();
            thrower.Flush();
        }

        [TestMethod]
        public void ASendThatThrew_IsRetriedShortly_AndTheIdenticalStateIsNotSuppressed()
        {
            var attempts = 0;
            var delivered = new List<byte[]>();
            long ms = 10_000;

            var feed = new QuestTrackerFeed(new QuestTrackerFeedEnvironment
            {
                Facts = new FakeTrackerFacts(),
                ReadPrimary = () => null,
                WritePrimary = _ => { },
                Location = () => Fx.Pos(Fx.OutCell(Fx.Holtburg)),
                Send = b =>
                {
                    if (++attempts == 1)
                        throw new InvalidOperationException("network down");

                    delivered.Add(b);
                },
                Pins = new QuestPinPlanner(new QuestPinResolver(() => null), Fx.IsDungeon),
                NowMs = () => ms,
                NowUnix = () => QuestTrackerWireTests.Now,
            });

            feed.Flush();
            Assert.AreEqual(1, attempts);
            Assert.AreEqual(0, delivered.Count, "the first send threw");

            ms += QuestTrackerFeed.FailureRetryMs - 1;
            feed.Flush();
            Assert.AreEqual(1, attempts, "not retried inside the window");

            ms += 1;
            feed.Flush();
            Assert.AreEqual(2, attempts);
            Assert.AreEqual(1, delivered.Count, "the same state is sent again: a send that threw was never recorded as sent");

            ms += 60_000;
            feed.Flush();
            Assert.AreEqual(2, attempts, "and then it is quiet");
        }

        /// <summary>A planner that hands the feed a pin the wire refuses (mode 9), as a future S3 change could.</summary>
        private sealed class BadPinPlanner : QuestPinPlanner
        {
            public BadPinPlanner() : base(new QuestPinResolver(() => null), Fx.IsDungeon) { }

            public override QuestPinPlan Plan(QuestGuide guide, QuestGuideStep step, Position player, PortalEdge previousWaypoint)
                => new QuestPinPlan(new QuestTrackerPinView((ACE.Server.QuestTracker.QuestPinMode)9, 0, 1, 0, 0, 0, 0, "x", ""), null, false);
        }

        [TestMethod]
        public void APinTheWireRefuses_DoesNotFreezeTheTracker_TheQuestIsSentWithoutIt()
        {
            var g = Guide("Bad", new[] { Step("a", Stamp("A"), pin: At(Fx.OutCell(Fx.Holtburg))) }, title: "Bad Pin");
            var delivered = new List<byte[]>();
            var facts = new FakeTrackerFacts();

            var feed = new QuestTrackerFeed(new QuestTrackerFeedEnvironment
            {
                Facts = facts,
                ReadPrimary = () => "v1|Bad",
                WritePrimary = _ => { },
                Location = () => Fx.Pos(Fx.OutCell(Fx.Holtburg)),
                Send = b => delivered.Add(b),
                Catalog = () => Catalog(g),
                Pins = new BadPinPlanner(),
                NowMs = () => 10_000,
                NowUnix = () => QuestTrackerWireTests.Now,
            });

            feed.Flush();

            Assert.AreEqual(1, delivered.Count, "the update is sent despite the pin");
            var d = Decoded.Parse(delivered[0]);
            Assert.AreEqual("Bad", d.QuestId);
            Assert.AreEqual(QuestBlockFlags.HasQuest, d.Flags);
            Assert.AreEqual(1, d.Count);
            Assert.IsFalse(d.HasPin, "without the pin");
        }

        // ------------------------------------------------------------------ the quest log reply

        private static QuestGuide[] LogGuides(int n)
            => Enumerable.Range(0, n).Select(i => Guide("Q" + i.ToString("D2"), new[] { Step("a", Manual()) },
                complete: Stamp("Fin" + i.ToString("D2")), title: "T" + i.ToString("D2"))).ToArray();

        [TestMethod]
        public void LogOp_OnAColdWorldQuestCache_WarmsOnlyThePagesStamps_AndSendsOnceWhenWarm()
        {
            var guides = LogGuides(25);
            var rig = new FeedRig { Catalog = Catalog(guides), WarmReady = false };
            rig.Tick(); // the subscribe answer
            var before = rig.Sent.Count;

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Log, 1, ""));

            Assert.AreEqual(before, rig.Sent.Count, "a page built from cold rows would be wrong and never corrected: it waits");
            CollectionAssert.AreEquivalent(Enumerable.Range(10, 10).Select(i => "Fin" + i.ToString("D2")).ToList(), rig.Warmed.Distinct().ToList(),
                "only the ten guides of page 1, not the whole catalog of 25");

            rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);
            Assert.AreEqual(before, rig.Sent.Count, "still cold: still waiting");

            rig.WarmReady = true;
            rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);

            Assert.AreEqual(before + 1, rig.Sent.Count, "warm: the page is sent");
            CollectionAssert.AreEqual(QuestTrackerWire.EncodeLog(QuestTrackerWireTests.Now, QuestTrackerLog.BuildPage(guides, rig.Facts, null, 1)), rig.Last);

            rig.Tick(10_000);
            Assert.AreEqual(before + 1, rig.Sent.Count, "and only once");
        }

        [TestMethod]
        public void LogOp_AWorldDatabaseThatNeverAnswers_StillGetsAReplyAfterTheGiveUp()
        {
            var rig = new FeedRig { Catalog = Catalog(LogGuides(3)), WarmReady = false };
            rig.Tick();
            var before = rig.Sent.Count;

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Log, 0, ""));

            for (var waited = 0; waited < QuestTrackerFeed.LogWarmGiveUpMs - QuestTrackerFeed.WorldQuestWarmRetryMs; waited += QuestTrackerFeed.WorldQuestWarmRetryMs)
                rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);

            Assert.AreEqual(before, rig.Sent.Count, "still inside the give-up window");

            rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);
            Assert.AreEqual(before + 1, rig.Sent.Count, "after it the page goes out with what is known");
        }

        [TestMethod]
        public void LogOp_AWarmCache_RepliesAtOnce()
        {
            var rig = new FeedRig { Catalog = Catalog(LogGuides(3)) };
            rig.Tick();
            var before = rig.Sent.Count;

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Log, 0, ""));
            Assert.AreEqual(before + 1, rig.Sent.Count);
        }

        [TestMethod]
        public void LogOp_TheKillSwitchGoingOff_DropsAWaitingReply()
        {
            var rig = new FeedRig { Catalog = Catalog(LogGuides(3)), WarmReady = false };
            rig.Tick();

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Log, 0, ""));
            rig.Enabled = false;
            rig.Tick(QuestTrackerFeed.CoalesceMs);
            var disabled = rig.Sent.Count;
            Assert.AreEqual(QuestTrackerWireTests.GoldenDisabledHex, rig.LastHex);

            rig.WarmReady = true;
            rig.Tick(10_000);
            Assert.AreEqual(disabled, rig.Sent.Count, "no log page after Disabled");
        }

        // ------------------------------------------------------------------ the pin follows the player across landblocks of one space

        [TestMethod]
        public void ARelativePin_IsPickedAgainWhenThePlayerCrossesIntoAnotherLandblockOfTheSameSpace()
        {
            var g = Guide("Rel", new[] { Step("a", Manual(), pin: new RelativeLocation("s", 0x0021, 1, 2, 3)) },
                sets: new Dictionary<string, IReadOnlyList<ushort>> { ["s"] = new ushort[] { Fx.Holtburg, Fx.Shoushi } });
            var rig = new FeedRig { Catalog = Catalog(g), Primary = "v1|Rel" };
            rig.Tick();

            Assert.AreEqual(Fx.Holtburg, (ushort)(rig.Decode().PinCell >> 16), "the copy in her landblock");
            Assert.AreEqual(1, rig.Feed.PinResolveCount);

            rig.Where = Fx.Pos(Fx.OutCell(Fx.Shoushi)); // outdoors to outdoors: the same space, another landblock of the set
            rig.Tick(QuestTrackerFeed.CoalesceMs);

            Assert.AreEqual(2, rig.Feed.PinResolveCount);
            Assert.AreEqual(Fx.Shoushi, (ushort)(rig.Decode().PinCell >> 16), "the copy in the landblock she is in now");
        }

        [TestMethod]
        public void ANpcOnlyStep_ShowsAPinThroughTheFeed_AndIsPickedAgainWhenThePlayerCrossesLandblocks()
        {
            var placements = new FakePlacements();
            placements.Map[555] = new List<WcidPlacement>
            {
                new(Fx.OutCell(Fx.Holtburg), 1, 1, 1),
                new(Fx.OutCell(Fx.Shoushi), 2, 2, 2),
            };
            var g = Guide("Npc", new[] { Step("a", Manual(), npc: 555) });
            var rig = new FeedRig(placements: placements) { Catalog = Catalog(g), Primary = "v1|Npc" };
            rig.Tick();

            Assert.AreEqual(Fx.Holtburg, (ushort)(rig.Decode().PinCell >> 16), "the npc in her landblock, with no authored pin");
            Assert.AreEqual(1, rig.Feed.PinResolveCount);

            rig.Where = Fx.Pos(Fx.OutCell(Fx.Shoushi));
            rig.Tick(QuestTrackerFeed.CoalesceMs);

            Assert.AreEqual(2, rig.Feed.PinResolveCount, "an npc-derived pin follows the player across landblocks");
            Assert.AreEqual(Fx.Shoushi, (ushort)(rig.Decode().PinCell >> 16));
        }

        [TestMethod]
        public void AnAbsolutePin_IsNotResolvedAgainWhenThePlayerCrossesLandblocks()
        {
            var g = Guide("Abs", new[] { Step("a", Manual(), pin: At(Fx.OutCell(Fx.Holtburg))) });
            var rig = new FeedRig { Catalog = Catalog(g), Primary = "v1|Abs" };
            rig.Tick();

            rig.Where = Fx.Pos(Fx.OutCell(Fx.Shoushi));
            rig.Tick(QuestTrackerFeed.CoalesceMs);
            rig.Tick(QuestTrackerFeed.CoalesceMs);

            Assert.AreEqual(1, rig.Feed.PinResolveCount);
            Assert.AreEqual(1, rig.Feed.EvaluationCount, "and nothing is evaluated either");
        }

        // ------------------------------------------------------------------ a cooldown ends by itself

        [TestMethod]
        public void ACooldown_ClearsWhenItEnds_WithoutAnyHookFiring()
        {
            var g = Guide("Cool", new[] { Step("a", Manual()) }, complete: Stamp("Fin"));
            var rig = Rig(g);
            rig.Facts.NowUnix = 5000;
            rig.Facts.WorldQuest("Fin", 9000);
            rig.Tick();

            Assert.AreEqual(QuestBlockFlags.HasQuest | QuestBlockFlags.Cooldown, rig.Decode().Flags);
            Assert.AreEqual(9000u, rig.Decode().AvailableAt);
            var evaluations = rig.Feed.EvaluationCount;

            rig.Tick(3_999_000);
            Assert.AreEqual(evaluations, rig.Feed.EvaluationCount, "nothing evaluates before the cooldown ends");

            rig.Facts.NowUnix = 9000;
            rig.Tick(1000);

            Assert.AreEqual(evaluations + 1, rig.Feed.EvaluationCount);
            Assert.AreEqual(QuestBlockFlags.HasQuest, rig.Decode().Flags, "the flag is gone, and availableAt with it");
            Assert.AreEqual(0u, rig.Decode().AvailableAt);

            rig.Tick(10_000_000);
            Assert.AreEqual(evaluations + 1, rig.Feed.EvaluationCount, "no timer is left running");
        }

        [TestMethod]
        public void AThrowingFacts_NeverEscapesFlush()
        {
            var rig = Rig();
            var bad = new QuestTrackerFeed(new QuestTrackerFeedEnvironment
            {
                Facts = new ThrowingFacts(),
                ReadPrimary = () => "v1|Two",
                WritePrimary = _ => { },
                Location = () => rig.Where,
                Send = b => rig.Sent.Add(b),
                Catalog = () => rig.Catalog,
                Pins = new QuestPinPlanner(new QuestPinResolver(() => null), Fx.IsDungeon),
            });

            bad.Flush();
        }

        private sealed class ThrowingFacts : FakeTrackerFacts
        {
            public override bool HasQuest(string questName) => throw new InvalidOperationException("boom");
        }

        // ------------------------------------------------------------------ the wire cap, through the feed

        [TestMethod]
        public void AnOversizedGuide_IsSentWith32Steps()
        {
            var rig = new FeedRig { Catalog = Catalog(Oversized(40)), Primary = "v1|Oversized" };
            rig.Tick();

            Assert.AreEqual(32, rig.Decode().Count);
        }

        [TestMethod]
        public void SameBody_IgnoresOnlyTheClock()
        {
            var a = QuestTrackerWire.EncodeTracker(100, QuestTrackerView.Empty);
            var b = QuestTrackerWire.EncodeTracker(999, QuestTrackerView.Empty);
            Assert.IsTrue(QuestTrackerFeed.SameBody(a, b));

            var c = QuestTrackerWire.EncodeTracker(100, new QuestTrackerView(QuestBlockFlags.HasQuest, QuestTier.A, 0, 0, "X", "X", "", "", Array.Empty<QuestTrackerStepView>(), null));
            Assert.IsFalse(QuestTrackerFeed.SameBody(a, c));
        }
    }
}
