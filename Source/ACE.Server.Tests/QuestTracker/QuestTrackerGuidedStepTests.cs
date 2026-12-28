using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

using ACE.Server.QuestTracker;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// GUIDED optional steps (owner ruling 2026-12-07: "If optional has a reward or stamp, it should default to being a 'selected' step that
    /// players can skip rather than defaulting to skip"). A guided step is the current step in its turn but never blocks and never carries; a
    /// by-hand mark SKIPS it (Marked, not done); a plain optional step keeps "a mark finishes it".
    /// </summary>
    [TestClass]
    public class QuestTrackerGuidedStepTests
    {
        /// <summary>a (required) -> side (guided optional) -> b (required) -> c (required). Completes on CDone.</summary>
        private static QuestGuide Chain(bool? guided = true)
            => Guide("G", new[]
            {
                Step("a", Stamp("A")),
                Side("side", Stamp("SideDone"), guided),
                Step("b", Stamp("B")),
                Step("c", Stamp("CDone")),
            }, complete: Stamp("CDone"), title: "Guided Chain");

        private static QuestStepState State(QuestEvaluation ev, int i) => ev.Steps[i].State;
        private static QuestStepFlags Flags(QuestEvaluation ev, int i) => ev.Steps[i].Flags;
        private static bool Has(QuestEvaluation ev, int i, QuestStepFlags f) => (ev.Steps[i].Flags & f) != 0;

        private static FakeTrackerFacts Mark(QuestGuide g, int step, FakeTrackerFacts f = null) => (f ?? new FakeTrackerFacts()).Stamp(g.MarkStamp(step));

        // ------------------------------------------------------------------ the evaluator

        [TestMethod]
        public void AGuidedStep_IsCurrentInItsTurn_AndBlocksNothingBeforeIt()
        {
            var g = Chain();

            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts());
            Assert.AreEqual(0, ev.CurrentIndex, "a is first");

            ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("A"));
            Assert.AreEqual(1, ev.CurrentIndex, "the guided step is current once a is done");
            Assert.AreEqual(QuestStepState.Current, State(ev, 1));
            Assert.AreEqual(QuestStepFlags.Optional | QuestStepFlags.Guided | QuestStepFlags.Markable, Flags(ev, 1));
            Assert.AreEqual(QuestStepState.Todo, State(ev, 2), "b waits behind the guided step");
        }

        [TestMethod]
        public void AGuidedStep_IsPassedOverOnceALaterRequiredStepIsDone_ButNeverReadsDone()
        {
            var g = Chain();
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("A").Stamp("B"));

            Assert.AreEqual("c", g.Steps[ev.CurrentIndex].Id, "the guided step was passed over");
            Assert.AreEqual(QuestStepState.Done, State(ev, 2));
            Assert.AreEqual(QuestStepState.Todo, State(ev, 1), "skipped, not done and not current");
            Assert.IsTrue(Has(ev, 1, QuestStepFlags.Guided), "it still says what it is");
            Assert.IsFalse(Has(ev, 1, QuestStepFlags.Marked));
        }

        [TestMethod]
        public void APassedOverGuidedStep_HasNoCurrentStepAfterIt_WhenEveryRequiredStepIsDoneButTheQuestIsNotComplete()
        {
            // Pins what the wire says: "passed over" is NOT always "index < currentStep". With every required step done and the finish
            // (a separate complete stamp, or a manual finish) still to come, the block's currentStep is 0xFF (-1) and the guided step is
            // Todo + Optional + Guided with no Marked. A client must not read -1 as "the guided step is the current one".
            var g = Guide("G", new[]
            {
                Side("side", Stamp("S")),
                Step("a", Stamp("A")),
                Step("b", Stamp("B")),
            }, complete: Stamp("Fin"));

            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("A").Stamp("B"));

            Assert.AreEqual(-1, ev.CurrentIndex);
            Assert.IsFalse(ev.Complete);
            Assert.AreEqual(QuestStepState.Todo, State(ev, 0));
            Assert.IsTrue(Has(ev, 0, QuestStepFlags.Guided));
            Assert.IsFalse(Has(ev, 0, QuestStepFlags.Marked));
        }

        [TestMethod]
        public void AGuidedStep_DoneByItself_ReadsDone_AndTheGuidedFlagClears()
        {
            var g = Chain();
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("A").Stamp("SideDone"));

            Assert.AreEqual(QuestStepState.Done, State(ev, 1));
            Assert.IsFalse(Has(ev, 1, QuestStepFlags.Guided), "never set on a Done step");
            Assert.AreEqual("b", g.Steps[ev.CurrentIndex].Id);
        }

        [TestMethod]
        public void AGuidedStep_IsNeverRequired_ForTheAllStepsCompletion()
        {
            var g = Guide("G", new[]
            {
                Step("a", Stamp("A")),
                Side("side", Stamp("SideDone")),
                Step("b", Stamp("B")),
            }, complete: AllSteps());

            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("A").Stamp("B"));

            Assert.IsTrue(ev.Complete, "the last required step is the finish line; the guided step does not hold it");
            Assert.AreEqual(QuestStepState.Todo, State(ev, 1), "...and a guide that completes does not carry the side task to done");
            Assert.AreEqual(-1, ev.CurrentIndex);
        }

        [TestMethod]
        public void SkippingAGuidedStep_MovesThePointerPast_ItStaysNotDone_AndCarriesNothing()
        {
            var g = Chain();
            var f = Mark(g, 1, new FakeTrackerFacts().Stamp("A"));
            var ev = QuestTrackerEvaluator.Evaluate(g, f);

            Assert.AreEqual("b", g.Steps[ev.CurrentIndex].Id, "the pointer moved past the skipped step");
            Assert.AreEqual(QuestStepState.Todo, State(ev, 1), "skipped is NOT done");
            Assert.AreEqual(QuestStepFlags.Optional | QuestStepFlags.Guided | QuestStepFlags.Marked, Flags(ev, 1), "Marked, and no longer Markable");
            Assert.IsTrue(ev.Started);
        }

        [TestMethod]
        public void UnskippingAGuidedStep_RestoresItAsCurrent()
        {
            var g = Chain();
            var f = Mark(g, 1, new FakeTrackerFacts().Stamp("A"));
            Assert.AreEqual(2, QuestTrackerEvaluator.Evaluate(g, f).CurrentIndex);

            f.Erase(g.MarkStamp(1));
            var ev = QuestTrackerEvaluator.Evaluate(g, f);

            Assert.AreEqual(1, ev.CurrentIndex);
            Assert.AreEqual(QuestStepFlags.Optional | QuestStepFlags.Guided | QuestStepFlags.Markable, Flags(ev, 1));
        }

        [TestMethod]
        public void ASkippedGuidedStep_DoneForReal_ReadsDone_AndMarkedClears()
        {
            var g = Chain();
            var f = Mark(g, 1, new FakeTrackerFacts().Stamp("A").Stamp("B")).Stamp("SideDone");
            var ev = QuestTrackerEvaluator.Evaluate(g, f);

            Assert.AreEqual(QuestStepState.Done, State(ev, 1));
            Assert.IsFalse(Has(ev, 1, QuestStepFlags.Marked), "done by itself: nothing to unmark");
        }

        [TestMethod]
        public void ASkippedGuidedStep_WhoseItemHeldLater_StillReadsDone()
        {
            var g = Guide("G", new[]
            {
                Step("a", Stamp("A")),
                Side("side", Item(77)),
                Step("b", Stamp("B")),
            });
            var f = Mark(g, 1, new FakeTrackerFacts().Stamp("A"));

            Assert.AreEqual(QuestStepState.Todo, State(QuestTrackerEvaluator.Evaluate(g, f), 1));
            f.Items(77, 1);
            Assert.AreEqual(QuestStepState.Done, State(QuestTrackerEvaluator.Evaluate(g, f), 1));
        }

        [TestMethod]
        public void APlainOptionalStep_KeepsTodaysRule_AMarkFinishesIt()
        {
            var g = Chain(guided: false);
            var f = Mark(g, 1, new FakeTrackerFacts().Stamp("A"));
            var ev = QuestTrackerEvaluator.Evaluate(g, f);

            Assert.AreEqual(QuestStepState.Done, State(ev, 1), "guided:false: a mark is done by hand");
            Assert.AreEqual(QuestStepFlags.Optional | QuestStepFlags.Marked, Flags(ev, 1));
            Assert.AreEqual(2, ev.CurrentIndex);

            ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("A"));
            Assert.AreEqual(2, ev.CurrentIndex, "...and an undone plain optional step is never current");
            Assert.AreEqual(QuestStepFlags.Optional | QuestStepFlags.Markable, Flags(ev, 1));
        }

        // ------------------------------------------------------------------ guided is DATA: no character state decides it

        private static QuestGuide Stamped(bool? guided)
            => Guide("G", new[]
            {
                Step("a", Stamp("A")),
                Side("side", Stamp("PaidQuest"), guided),
                Step("b", Stamp("B")),
            });

        [TestMethod]
        public void AnOptionalStampStep_WithNoGuidedField_IsPlainOptional_EvenWhenItWouldPay()
        {
            var ev = QuestTrackerEvaluator.Evaluate(Stamped(null), new FakeTrackerFacts().Pays("PaidQuest").Stamp("A"));

            Assert.IsFalse(Has(ev, 1, QuestStepFlags.Guided), "no run-time default: the guide (and the lint) decide");
            Assert.IsTrue(Has(ev, 1, QuestStepFlags.EarnsStamp), "the icon is a separate flag");
            Assert.AreEqual(2, ev.CurrentIndex);
        }

        [TestMethod]
        public void ExplicitFalse_IsPlainOptional_AndExplicitTrue_IsGuidedWhateverTheCondition()
        {
            var f = new FakeTrackerFacts().Pays("PaidQuest").Stamp("A");

            Assert.IsFalse(Has(QuestTrackerEvaluator.Evaluate(Stamped(false), f), 1, QuestStepFlags.Guided));
            Assert.IsTrue(Has(QuestTrackerEvaluator.Evaluate(Stamped(true), f), 1, QuestStepFlags.Guided));

            var noStamp = Guide("G", new[] { Step("a", Stamp("A")), Side("side", Item(9), true), Step("b", Stamp("B")) });
            Assert.IsTrue(Has(QuestTrackerEvaluator.Evaluate(noStamp, new FakeTrackerFacts().Stamp("A")), 1, QuestStepFlags.Guided));
        }

        [TestMethod]
        public void ASkip_NeverTurnsIntoDone_WhenTheStampStopsBeingPayable()
        {
            var g = Stamped(true);
            var f = Mark(g, 1, new FakeTrackerFacts().Pays("PaidQuest").Stamp("A"));

            var skipped = QuestTrackerEvaluator.Evaluate(g, f);
            Assert.AreEqual(QuestStepState.Todo, State(skipped, 1));
            Assert.IsTrue(Has(skipped, 1, QuestStepFlags.Marked));

            // every stamp state the retired run-time default keyed on: payable or not, stamps on or off (gate off, mule, PvP template)
            foreach (var pays in new[] { true, false })
            foreach (var active in new[] { true, false })
            {
                var other = Mark(g, 1, new FakeTrackerFacts().Stamp("A"));
                other.StampsActive = active;

                if (pays)
                    other.Pays("PaidQuest");

                var ev = QuestTrackerEvaluator.Evaluate(g, other);

                Assert.AreEqual(QuestStepState.Todo, State(ev, 1), $"pays={pays} active={active}: still skipped, not done");
                Assert.IsTrue(Has(ev, 1, QuestStepFlags.Marked));
                Assert.IsTrue(Has(ev, 1, QuestStepFlags.Guided));
            }
        }

        [TestMethod]
        public void GuidedIsNeverDerivedFromStampState_SoNoPathAsksTheFactsForIt()
        {
            var f = new FakeTrackerFacts().Pays("PaidQuest").Stamp("A");
            QuestTrackerEvaluator.Evaluate(Stamped(null), f, includeEarnsStamp: false);
            QuestTrackerEvaluator.Evaluate(Stamped(true), f, includeEarnsStamp: false);
            QuestTrackerDetectors.Plan(Stamped(true), f, false, new DetectorTrigger.Observe());

            Assert.AreEqual(0, f.ActiveCalls);
            Assert.AreEqual(0, f.WouldPayCalls);
        }

        // ------------------------------------------------------------------ hidden, shared current

        [TestMethod]
        public void AHiddenGuidedStep_RevealsNothing_NotEvenTheGuidedFlag()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")), Side("side", Stamp("S")), Step("b", Stamp("B")) }, spoilers: QuestGuideSpoilers.HideFuture);
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts());

            Assert.AreEqual(QuestStepState.Hidden, State(ev, 1));
            Assert.IsFalse(Has(ev, 1, QuestStepFlags.Guided));
        }

        [TestMethod]
        public void TheWireEncoder_WritesBit7_AndDropsItOnAHiddenStep()
        {
            var shown = new QuestTrackerStepView(QuestStepState.Current, QuestStepFlags.Optional | QuestStepFlags.Guided | QuestStepFlags.Markable, 0, 0, 0, "x");
            var hidden = shown with { State = QuestStepState.Hidden };
            var view = QuestTrackerView.Empty with { Steps = new[] { shown, hidden } };
            var d = Decoded.Parse(QuestTrackerWire.EncodeTracker(1_000_000, view));

            Assert.AreEqual((byte)(2 | 16 | 128), (byte)d.Steps[0].Flags);
            Assert.AreEqual((byte)2, (byte)d.Steps[1].Flags, "Optional is kept, Guided and Markable are not");
        }

        [TestMethod]
        public void AGuidedStep_AfterARequiredManualStep_DoesNotEndTheSharedCurrentRun()
        {
            var g = Guide("G", new[]
            {
                Step("walk", Manual()),
                Side("side", Stamp("S")),
                Step("b", Stamp("B")),
                Step("c", Stamp("C")),
            });

            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts());
            Assert.AreEqual(0, ev.CurrentIndex);
            Assert.AreEqual(QuestStepState.Current, State(ev, 0));
            Assert.AreEqual(QuestStepState.Current, State(ev, 1), "the guided step is in the run");
            Assert.AreEqual(QuestStepState.Current, State(ev, 2), "and b, the step that passes the manual one, is current too");
            Assert.AreEqual(QuestStepState.Todo, State(ev, 3), "the run still stops at the first required step with its own condition");

            ev = QuestTrackerEvaluator.Evaluate(g, Mark(g, 1));
            Assert.AreEqual(QuestStepState.Current, State(ev, 2), "skipping the guided step leaves b current");
            Assert.AreEqual(QuestStepState.Todo, State(ev, 1));
        }

        [TestMethod]
        public void AGuidedStep_AfterARequiredManualStep_UnderHideFuture_RevealsTheStepThatPassesIt()
        {
            var g = Guide("G", new[]
            {
                Step("walk", Manual()),
                Side("side", Stamp("S")),
                Step("b", Stamp("B")),
                Step("c", Stamp("C")),
            }, spoilers: QuestGuideSpoilers.HideFuture);

            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts());

            Assert.AreEqual(QuestStepState.Current, State(ev, 2));
            Assert.AreEqual(QuestStepState.Hidden, State(ev, 3));
        }

        [TestMethod]
        public void SeveralGuidedSteps_AfterARequiredManualStep_AreAllInTheRun()
        {
            var g = Guide("G", new[]
            {
                Step("walk", Manual()),
                Side("g1", Stamp("S1")),
                Side("g2", Stamp("S2")),
                Step("b", Stamp("B")),
                Step("c", Stamp("C")),
            });

            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts());
            CollectionAssert.AreEqual(
                new[] { QuestStepState.Current, QuestStepState.Current, QuestStepState.Current, QuestStepState.Current, QuestStepState.Todo },
                ev.Steps.Select(x => x.State).ToArray());
        }

        [TestMethod]
        public void ACurrentGuidedStep_ThatIsNotManual_DoesNotExtendTheRun()
        {
            var g = Guide("G", new[] { Side("g", Stamp("S")), Step("b", Stamp("B")) });
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts());

            Assert.AreEqual(QuestStepState.Current, State(ev, 0));
            Assert.AreEqual(QuestStepState.Todo, State(ev, 1));
        }

        [TestMethod]
        public void AGuidedManualStep_SharesCurrentWithTheStepAfterIt_AndASkippedOneIsStepped_Over()
        {
            var g = Guide("G", new[]
            {
                Step("a", Stamp("A")),
                Side("walk", Manual()),
                Step("b", Stamp("B")),
            });

            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("A"));
            Assert.AreEqual(1, ev.CurrentIndex);
            Assert.AreEqual(QuestStepState.Current, State(ev, 1));
            Assert.AreEqual(QuestStepState.Current, State(ev, 2), "a manual step cannot tick, so the step after it is current too");

            ev = QuestTrackerEvaluator.Evaluate(g, Mark(g, 1, new FakeTrackerFacts().Stamp("A")));
            Assert.AreEqual(2, ev.CurrentIndex, "skipped");
            Assert.AreEqual(QuestStepState.Todo, State(ev, 1));
        }

        // ------------------------------------------------------------------ the mark rule (skip / unskip)

        private sealed class Rig
        {
            public readonly FakeTrackerFacts Facts = new();
            public readonly QuestGuide Guide;
            public readonly QuestGuideCatalog Catalog;
            public readonly List<DetectorWrite> Writes = new();

            public Rig(QuestGuide g)
            {
                Guide = g;
                Catalog = Gd.Catalog(g);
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

            public bool Mark(int i, out string reply) => QuestTrackerCommandService.TryMarkStep(Facts, Catalog, () => "v1|" + Guide.Id, Apply, i, null, out reply);
            public bool Unmark(int i, out string reply) => QuestTrackerCommandService.TryUnmarkStep(Facts, Catalog, () => "v1|" + Guide.Id, Apply, i, null, out reply);
        }

        [TestMethod]
        public void MarkingAGuidedStep_Skips_ASecondMarkIsRefused_AndUnmarkRestores()
        {
            var rig = new Rig(Chain());
            rig.Facts.Stamp("A");

            Assert.IsTrue(rig.Mark(1, out var reply));
            Assert.AreEqual("Skipped step 2: Step side", reply);

            var ev = QuestTrackerEvaluator.Evaluate(rig.Guide, rig.Facts);
            Assert.AreEqual(QuestStepState.Todo, State(ev, 1));
            Assert.IsFalse(Has(ev, 1, QuestStepFlags.Markable), "already skipped: no second mark is offered");

            Assert.IsFalse(rig.Mark(1, out reply));
            StringAssert.Contains(reply, "already skipped");

            Assert.IsTrue(rig.Unmark(1, out reply));
            Assert.AreEqual("Restored step 2: Step side", reply);
            Assert.AreEqual(1, QuestTrackerEvaluator.Evaluate(rig.Guide, rig.Facts).CurrentIndex);
        }

        [TestMethod]
        public void MarkingAPlainOptionalStep_StillSaysMarkedDone()
        {
            var rig = new Rig(Chain(guided: false));
            rig.Facts.Stamp("A");

            Assert.IsTrue(rig.Mark(1, out var reply));
            Assert.AreEqual("Marked step 2 done: Step side", reply);
            Assert.IsTrue(rig.Unmark(1, out reply));
            Assert.AreEqual("Unmarked step 2: Step side", reply);
        }

        [TestMethod]
        public void APassedOverGuidedStep_CanStillBeSkipped_AndItsSkipIsHonestlyNotDone()
        {
            var rig = new Rig(Chain());
            rig.Facts.Stamp("A").Stamp("B");

            Assert.IsTrue(rig.Mark(1, out _));
            var ev = QuestTrackerEvaluator.Evaluate(rig.Guide, rig.Facts);
            Assert.AreEqual(QuestStepState.Todo, State(ev, 1));
            Assert.IsTrue(Has(ev, 1, QuestStepFlags.Marked));
            Assert.IsTrue(rig.Unmark(1, out _), "unmark works on a skipped step even after a later step is done");
        }

        [TestMethod]
        public void QuestNext_SaysSkipForAGuidedStep()
        {
            var g = Chain();
            var said = new List<string>();
            var facts = new FakeTrackerFacts().Stamp("A");
            var env = new QuestTrackerCommandEnvironment
            {
                Facts = facts,
                Catalog = () => Gd.Catalog(g),
                ReadPrimary = () => "v1|G",
                Say = said.Add,
                Enabled = () => true,
                NowUnix = () => (uint)facts.NowUnix,
            };

            QuestTrackerCommandService.Run(env, "next", "");

            Assert.IsTrue(said.Contains("[>] Step side (optional) (skip with /quest mark 2)"), string.Join(" | ", said));

            facts.Stamp(g.MarkStamp(1));
            said.Clear();
            QuestTrackerCommandService.Run(env, "next", "");

            Assert.IsTrue(said.Any(l => l.StartsWith("[ ] Step side (optional) (skipped; undo with /quest unmark 2)", StringComparison.Ordinal)), string.Join(" | ", said));
        }

        // ------------------------------------------------------------------ detectors and latches behind a skipped step

        [TestMethod]
        public void ASkippedGuidedTalkStep_StillGetsItsRow_WhenThePlayerTalksForReal()
        {
            var g = Guide("G", new[]
            {
                Step("a", Stamp("A")),
                Side("hello", TalkDet(5001)),
                Step("b", Stamp("B")),
            });
            var f = Mark(g, 1, new FakeTrackerFacts().Stamp("A"));

            var writes = QuestTrackerDetectors.Plan(g, f, false, new DetectorTrigger.Talk(5001, 0));
            Assert.AreEqual(1, writes.Count, "a skipped step is not done, so its detector still fires");
            Assert.AreEqual(g.DetectorStamp(1), writes[0].Stamp);

            f.Stamp(g.DetectorStamp(1));
            var ev = QuestTrackerEvaluator.Evaluate(g, f);
            Assert.AreEqual(QuestStepState.Done, State(ev, 1), "talking for real reads done");
            Assert.IsFalse(Has(ev, 1, QuestStepFlags.Marked));
        }

        [TestMethod]
        public void ASkippedGuidedItemStep_IsLatchedWhenTheItemIsHeld_AndReadsDone()
        {
            var g = Guide("G", new[]
            {
                Step("a", Stamp("A")),
                Side("fetch", Item(77)),
                Step("b", Stamp("B")),
            });
            var f = Mark(g, 1, new FakeTrackerFacts().Stamp("A").Items(77, 1));

            var writes = QuestTrackerDetectors.Plan(g, f, false, new DetectorTrigger.Observe());
            Assert.IsTrue(writes.Any(w => w.Stamp == g.DetectorStamp(1)), "its own condition holds, so the latch row is written");
        }

        [TestMethod]
        public void AGuidedStep_BehindTheCurrentStep_IsNotReachableForADetector_UntilItsTurn_ButNeverBlocksTheOnesAfter()
        {
            var g = Chain();
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("A"));

            Assert.IsTrue(QuestTrackerDetectors.Reachable(g, ev, 1));
            Assert.IsTrue(QuestTrackerDetectors.Reachable(g, ev, 2), "b is reachable while the guided step is undone: it never blocks");
        }

        // ------------------------------------------------------------------ parse and lint

        private const string Text = """
        {
          "version": 1, "id": "GuidedGuide", "title": "Guided Guide", "tier": "A",
          "level": { "min": 1 },
          "steps": [
            { "id": "a", "text": "Start.", "done": { "stamp": "A" } },
            { "id": "side", "text": "Side task.", "done": { "stamp": "SideDone" }, "optional": true, "guided": true },
            { "id": "plain", "text": "Extra.", "done": { "stamp": "ExtraDone" }, "optional": true, "guided": false },
            { "id": "unset", "text": "Extra two.", "done": { "stamp": "ExtraTwo" }, "optional": true },
            { "id": "z", "text": "Finish.", "done": { "stamp": "Z" } }
          ],
          "complete": { "stamp": "Z" }
        }
        """;

        private static JsonObject Good() => JsonNode.Parse(Text) as JsonObject;

        private static QuestGuideCatalog.ParseResult Lint(JsonObject o) => QuestGuideCatalog.ParseAndLint(o.ToJsonString(), "GuidedGuide.json");

        [TestMethod]
        public void Parse_ReadsTheTriState()
        {
            var r = Lint(Good());

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            Assert.AreEqual(true, r.Guide.Steps[1].Guided);
            Assert.AreEqual(false, r.Guide.Steps[2].Guided);
            Assert.IsNull(r.Guide.Steps[3].Guided, "unset stays unset: the runtime default decides");
            Assert.IsNull(r.Guide.Steps[0].Guided);
        }

        [TestMethod]
        public void GuidedOnARequiredStep_IsALintError_TrueOrFalse()
        {
            foreach (var value in new[] { true, false })
            {
                var o = Good();
                o["steps"][0]["guided"] = value;
                var r = Lint(o);

                Assert.IsNull(r.Guide);
                Assert.IsTrue(r.Diagnostics.Any(d => d.Contains("$.steps[0].guided")), string.Join(" | ", r.Diagnostics));
            }
        }

        [TestMethod]
        public void GuidedTrue_OnAManualStep_IsALintError()
        {
            var o = Good();
            o["steps"][1]["done"] = JsonNode.Parse("""{ "manual": true }""");
            var r = Lint(o);

            Assert.IsNull(r.Guide);
            Assert.IsTrue(r.Diagnostics.Any(d => d.Contains("$.steps[1].guided")), string.Join(" | ", r.Diagnostics));

            o = Good();
            o["steps"][1]["done"] = JsonNode.Parse("""{ "manual": true }""");
            o["steps"][1]["guided"] = false;
            Assert.IsNotNull(Lint(o).Guide, "guided:false on a manual optional step is harmless");
        }

        [TestMethod]
        public void GuidedMustBeABool()
        {
            var o = Good();
            o["steps"][1]["guided"] = "yes";
            var r = Lint(o);

            Assert.IsNull(r.Guide);
            Assert.IsTrue(r.Diagnostics.Any(d => d.Contains("guided")), string.Join(" | ", r.Diagnostics));
        }

        [TestMethod]
        public void AGuidedOptionalStep_IsMarkable_AndItsMarkRowIsWatched()
        {
            var g = Lint(Good()).Guide;

            Assert.IsTrue(g.IsMarkable(1));
            Assert.IsTrue(g.WatchesStamp(g.MarkStamp(1)));
        }

        [TestMethod]
        public void ContractDoc_CarriesTheGuidedBit()
        {
            var doc = PooledLootSourceText.ReadRaw("Docs/WebClient/quest-tracker-v1.md").Replace("\r\n", "\n");

            StringAssert.Contains(doc, "bit7 Guided");
            StringAssert.Contains(doc, "Guided (bit7)");
            StringAssert.Contains(doc, "step flags bits 0 to 7");
            Assert.AreEqual(128, (byte)QuestStepFlags.Guided);
        }
    }
}
