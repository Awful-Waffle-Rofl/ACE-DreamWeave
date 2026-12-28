using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    [TestClass]
    public class QuestTrackerEvaluatorTests
    {
        private static QuestStepState[] States(QuestEvaluation ev) => ev.Steps.Select(s => s.State).ToArray();

        private static QuestEvaluation Eval(QuestGuide g, FakeTrackerFacts f) => QuestTrackerEvaluator.Evaluate(g, f);

        private static readonly QuestStepState Todo = QuestStepState.Todo, Cur = QuestStepState.Current, Done = QuestStepState.Done, Hid = QuestStepState.Hidden;

        // ------------------------------------------------------------------ step kinds

        [TestMethod]
        public void Stamp_ExistsOrNot()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")), Step("b", Stamp("B")) });

            CollectionAssert.AreEqual(new[] { Cur, Todo }, States(Eval(g, new FakeTrackerFacts())));
            CollectionAssert.AreEqual(new[] { Done, Cur }, States(Eval(g, new FakeTrackerFacts().Stamp("A"))));
        }

        [TestMethod]
        public void Stamp_WithMin_NeedsThatManySolves_AndLookupIsCaseInsensitive()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A", min: 3)) });

            Assert.AreEqual(Cur, Eval(g, new FakeTrackerFacts().Stamp("A", solves: 2)).Steps[0].State);
            Assert.AreEqual(Done, Eval(g, new FakeTrackerFacts().Stamp("a", solves: 3)).Steps[0].State);
        }

        [TestMethod]
        public void StampCount_ShowsHaveOverNeed_AndFlagsCounter()
        {
            var g = Guide("G", new[] { Step("kill", Count("Kills", 10)) });
            var ev = Eval(g, new FakeTrackerFacts().Stamp("Kills", solves: 4));

            var s = ev.Steps[0];
            Assert.AreEqual(Cur, s.State);
            Assert.AreEqual(QuestStepFlags.Counter, s.Flags);
            Assert.AreEqual((ushort)4, s.Have);
            Assert.AreEqual((ushort)10, s.Need);

            Assert.AreEqual(Done, Eval(g, new FakeTrackerFacts().Stamp("Kills", solves: 10)).Steps[0].State);
            Assert.AreEqual((ushort)0, Eval(g, new FakeTrackerFacts()).Steps[0].Have, "no row: 0 of 10");
        }

        [TestMethod]
        public void HasItem_NeedsTheCount()
        {
            var g = Guide("G", new[] { Step("a", Item(555, 3)) });

            Assert.AreEqual(Cur, Eval(g, new FakeTrackerFacts().Items(555, 2)).Steps[0].State);
            Assert.AreEqual(Done, Eval(g, new FakeTrackerFacts().Items(555, 3)).Steps[0].State);
        }

        [TestMethod]
        public void AllOf_AnyOf_Combine_AndNest()
        {
            var g = Guide("G", new[] { Step("a", All(Stamp("A"), Any(Stamp("B"), Item(7)))) });

            Assert.AreEqual(Cur, Eval(g, new FakeTrackerFacts().Stamp("A")).Steps[0].State);
            Assert.AreEqual(Done, Eval(g, new FakeTrackerFacts().Stamp("A").Stamp("B")).Steps[0].State);
            Assert.AreEqual(Done, Eval(g, new FakeTrackerFacts().Stamp("A").Items(7, 1)).Steps[0].State);
            Assert.AreEqual(Cur, Eval(g, new FakeTrackerFacts().Stamp("B")).Steps[0].State, "allOf needs A");
        }

        [TestMethod]
        public void Manual_IsNeverAutoDone_AndCarriesTheManualFlag()
        {
            var g = Guide("G", new[] { Step("m", Manual()) });
            var s = Eval(g, new FakeTrackerFacts()).Steps[0];

            Assert.AreEqual(Cur, s.State);
            Assert.AreEqual(QuestStepFlags.Manual, s.Flags);
        }

        [TestMethod]
        public void NpcAndOptional_AreFlagged()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A"), npc: 30991), Step("b", Stamp("B"), optional: true) });
            var ev = Eval(g, new FakeTrackerFacts());

            Assert.AreEqual(QuestStepFlags.Npc, ev.Steps[0].Flags);
            Assert.AreEqual(30991u, ev.Steps[0].NpcWcid);
            Assert.AreEqual(QuestStepFlags.Optional, ev.Steps[1].Flags);
        }

        // ------------------------------------------------------------------ done carries forward

        [TestMethod]
        public void DoneCarry_ALaterStepBeingDoneMakesAnEarlierOneDone_EvenWhenItsOwnConditionIsFalse()
        {
            // The Academy hive step: hasItem 29336, handed in at the next step, so the item is gone when the sentry step is done.
            // The complete condition is something else, so completion cannot be what makes the hive step done.
            var g = Academy(complete: Stamp("NeverSet"));
            var f = new FakeTrackerFacts()
                .Stamp("CallingStoneGiven").Stamp("CapAcademyPickup").Stamp("LeggingsAcademyPickUp").Stamp("GauntletsAcademyPickUp")
                .Stamp("WaspWingDone").Stamp("BellowsNewbieTurnedIn").Stamp("AcademyTokenGiven")
                .Stamp("SentryTaskComplete");

            var ev = Eval(g, f);

            Assert.IsFalse(ev.Complete);
            Assert.AreEqual(Done, ev.Steps[7].State, "hive: no item in the pack, but the sentry step after it is done");
            Assert.AreEqual(Done, ev.Steps[6].State, "the manual courtyard step before it too");
            Assert.AreEqual(9, ev.CurrentIndex, "the exit step (manual, last) is current: nothing after it is done");
            Assert.AreEqual(0, f.CountItems(29336));
        }

        [TestMethod]
        public void DoneCarry_TheAcademyWalkthrough_StepByStep()
        {
            var g = Academy();
            var f = new FakeTrackerFacts();

            Assert.AreEqual(0, Eval(g, f).CurrentIndex);

            f.Stamp("CallingStoneGiven");
            Assert.AreEqual(2, Eval(g, f).CurrentIndex, "the optional exit-token step never blocks, armor is next");

            f.Stamp("CapAcademyPickup").Stamp("LeggingsAcademyPickUp");
            Assert.AreEqual(2, Eval(g, f).CurrentIndex, "allOf: two of three armor stamps");

            f.Stamp("GauntletsAcademyPickUp").Stamp("WaspWingDone").Stamp("BellowsNewbieTurnedIn").Stamp("AcademyTokenGiven");
            Assert.AreEqual(6, Eval(g, f).CurrentIndex, "the courtyard step is manual and is current until a later step is done");

            f.Items(29336, 1);
            var ev = Eval(g, f);
            Assert.AreEqual(8, ev.CurrentIndex, "the orb in the pack: hive done, courtyard passed (a later step is done), sentry is current");
            Assert.AreEqual(Done, ev.Steps[6].State);
            Assert.AreEqual(Done, ev.Steps[7].State);

            f.Items(29336, 0).Stamp("SentryTaskComplete");
            ev = Eval(g, f);
            Assert.AreEqual(-1, ev.CurrentIndex);
            Assert.IsTrue(ev.Complete);
            Assert.IsTrue(ev.Steps.Where((s, i) => i != 1).All(s => s.State == Done), "every required step is done at completion, the manual exit step included");
            Assert.AreEqual(Todo, ev.Steps[1].State, "the optional exit-token shortcut, never taken, is not shown as done even though later required steps are");
        }

        [TestMethod]
        public void DoneCarry_AnEarlierStepIsNeverMadeDoneByALaterOptionalOne()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")), Step("b", Stamp("B"), optional: true) });
            var ev = Eval(g, new FakeTrackerFacts().Stamp("B"));

            Assert.AreEqual(Cur, ev.Steps[0].State, "a is required and nothing REQUIRED after it is done");
            Assert.AreEqual(Done, ev.Steps[1].State);
        }

        [TestMethod]
        public void DoneCarry_AManualStepIsPassedByAnyLaterDoneStep_OptionalIncluded()
        {
            var g = Guide("G", new[] { Step("m", Manual()), Step("o", Stamp("O"), optional: true), Step("z", Stamp("Z")) });

            Assert.AreEqual(Cur, Eval(g, new FakeTrackerFacts()).Steps[0].State);
            Assert.AreEqual(Done, Eval(g, new FakeTrackerFacts().Stamp("O")).Steps[0].State, "design 1: manual stops being current once any later step is done");
        }

        [TestMethod]
        public void DoneCarry_NeverReachesAnOptionalStep_ItIsDoneOnlyByItsOwnCondition()
        {
            var g = Guide("G", new[] { Step("o", Stamp("O"), optional: true), Step("om", Manual(), optional: true), Step("z", Stamp("Z")), Step("y", Stamp("Y")) });

            var ev = Eval(g, new FakeTrackerFacts().Stamp("Y"));
            CollectionAssert.AreEqual(new[] { Todo, Todo, Done, Done }, States(ev), "a later required step is done: the required z carries, the optional ones stay as they were");

            var taken = Eval(g, new FakeTrackerFacts().Stamp("Y").Stamp("O"));
            Assert.AreEqual(Done, taken.Steps[0].State, "an optional step whose own condition holds is done");
            Assert.AreEqual(Todo, taken.Steps[1].State, "an optional manual step has no condition of its own: it stays undone, shown as skipped");

            var complete = Eval(Guide("G", new[] { Step("o", Stamp("O"), optional: true), Step("z", Stamp("Z")) }, complete: Stamp("Fin")), new FakeTrackerFacts().Stamp("Fin"));
            CollectionAssert.AreEqual(new[] { Todo, Done }, States(complete), "completing the quest does not mark the optional step done either");
        }

        [TestMethod]
        public void DoneCarry_DoesNotDependOnTheOrderOfEvaluation_AChainOfCarriedStepsAllCarry()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")), Step("b", Stamp("B")), Step("c", Stamp("C")), Step("d", Stamp("D")) });
            var ev = Eval(g, new FakeTrackerFacts().Stamp("C"));

            CollectionAssert.AreEqual(new[] { Done, Done, Done, Cur }, States(ev));
        }

        // ------------------------------------------------------------------ optional, current, complete

        [TestMethod]
        public void OptionalSteps_NeverBlock_AndAreNeverCurrent()
        {
            var g = Guide("G", new[] { Step("o", Stamp("O"), optional: true), Step("a", Stamp("A")) });
            var ev = Eval(g, new FakeTrackerFacts());

            Assert.AreEqual(1, ev.CurrentIndex);
            CollectionAssert.AreEqual(new[] { Todo, Cur }, States(ev));
        }

        [TestMethod]
        public void Complete_NoCurrentStep_RequiredStepsDone_FlagSet()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")), Step("m", Manual()), Step("o", Stamp("O"), optional: true) }, complete: Stamp("Fin"));
            var ev = Eval(g, new FakeTrackerFacts().Stamp("Fin"));

            Assert.IsTrue(ev.Complete);
            Assert.AreEqual(-1, ev.CurrentIndex);
            CollectionAssert.AreEqual(new[] { Done, Done, Todo }, States(ev), "an optional step nobody did stays todo");
            Assert.AreEqual(QuestTrackerView.NoCurrentStep, ev.ToView(null).CurrentStep);
        }

        [TestMethod]
        public void Flags_ExclusiveAttributedTier_AndTheViewCarriesTheGuideStrings()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")) }, tier: QuestGuideTier.B, exclusive: true, attribution: "Fandom", title: "A Title", wiki: "https://w/x");
            var view = Eval(g, new FakeTrackerFacts()).ToView(null);

            Assert.AreEqual(QuestBlockFlags.HasQuest | QuestBlockFlags.Exclusive | QuestBlockFlags.Attributed, view.Flags);
            Assert.AreEqual(QuestTier.B, view.Tier);
            Assert.AreEqual("G", view.QuestId);
            Assert.AreEqual("A Title", view.Title);
            Assert.AreEqual("https://w/x", view.WikiUrl);
            Assert.AreEqual("Fandom", view.Attribution);
            Assert.AreEqual((byte)0, view.CurrentStep);
        }

        [TestMethod]
        public void HideFuture_HidesTodoStepsPastTheCurrentOne_NotDoneOnes()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")), Step("b", Stamp("B")), Step("c", Stamp("C")), Step("d", Stamp("D")) }, spoilers: QuestGuideSpoilers.HideFuture);
            var ev = Eval(g, new FakeTrackerFacts().Stamp("A"));

            CollectionAssert.AreEqual(new[] { Done, Cur, Hid, Hid }, States(ev));

            var all = Eval(Guide("G", new[] { Step("a", Stamp("A")), Step("b", Stamp("B")) }, spoilers: QuestGuideSpoilers.All), new FakeTrackerFacts());
            CollectionAssert.AreEqual(new[] { Cur, Todo }, States(all));
        }

        // ------------------------------------------------------------------ repeats and cooldown

        [TestMethod]
        public void Repeat_AStampFromBeforeTheRunStartDoesNotCount()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")), Step("k", Count("K", 5)) }, resetOn: "Run", complete: Stamp("Fin"));

            // Run started at 2000. A was stamped at 1500 (previous run): not done. K had 5 solves at 1500: a previous run's kills.
            var f = new FakeTrackerFacts().Stamp("Run", 1, last: 2000).Stamp("A", 1, last: 1500).Stamp("K", 5, last: 1500).Stamp("Fin", 1, last: 1500);
            var ev = Eval(g, f);

            CollectionAssert.AreEqual(new[] { Cur, Todo }, States(ev));
            Assert.AreEqual((ushort)0, ev.Steps[1].Have, "the counter reads 0 until the new run stamps it");
            Assert.IsFalse(ev.Complete, "the complete stamp is from the previous run");

            f.Stamp("A", 2, last: 2500);
            Assert.AreEqual(Done, Eval(g, f).Steps[0].State);
        }

        [TestMethod]
        public void Repeat_WithNoResetOn_EveryStampCounts()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")) });
            Assert.AreEqual(Done, Eval(g, new FakeTrackerFacts().Stamp("A", 1, last: 1)).Steps[0].State);
        }

        [TestMethod]
        public void Repeat_RunStartIsZeroWhenTheResetStampWasNeverSet()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")) }, resetOn: "Run");
            Assert.AreEqual(Done, Eval(g, new FakeTrackerFacts().Stamp("A", 1, last: 5)).Steps[0].State);
            Assert.AreEqual(0, QuestTrackerEvaluator.RunStart(g, new FakeTrackerFacts()));
        }

        [TestMethod]
        public void Cooldown_FlagAndAvailableAt_FromTheCompleteStamp_OrTheOverride()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")) }, complete: Stamp("Fin"));
            var f = new FakeTrackerFacts { NowUnix = 5000 }.WorldQuest("Fin", atUnix: 9000);
            var view = Eval(g, f).ToView(null);

            Assert.AreEqual(QuestBlockFlags.HasQuest | QuestBlockFlags.Cooldown, view.Flags);
            Assert.AreEqual(9000u, view.AvailableAtUnix);

            var over = Guide("G", new[] { Step("a", Stamp("A")) }, complete: Stamp("Fin"), cooldownStamp: "Cool");
            var f2 = new FakeTrackerFacts { NowUnix = 5000 }.WorldQuest("Fin", 9000).WorldQuest("Cool", 7000);
            Assert.AreEqual(7000u, Eval(over, f2).AvailableAtUnix, "cooldownStamp wins over the complete stamp");
        }

        [TestMethod]
        public void Cooldown_NotShownWhenReadyNowOrNeverOrUnknown()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")) }, complete: Stamp("Fin"));

            Assert.AreEqual(0u, Eval(g, new FakeTrackerFacts { NowUnix = 5000 }.WorldQuest("Fin", 0)).AvailableAtUnix, "can solve now");
            Assert.AreEqual(0u, Eval(g, new FakeTrackerFacts { NowUnix = 5000 }.WorldQuest("Fin", 5000)).AvailableAtUnix, "available exactly now");
            Assert.AreEqual(0u, Eval(g, new FakeTrackerFacts { NowUnix = 5000 }.MaxedOut("Fin")).AvailableAtUnix, "never again is not a cooldown");
            Assert.AreEqual(0u, Eval(g, new FakeTrackerFacts { NowUnix = 5000 }).AvailableAtUnix, "no world quest row (cold cache)");
        }

        [TestMethod]
        public void Cooldown_StampIsOnlyDerivedFromAPlainCompleteCondition()
        {
            Assert.AreEqual("Fin", QuestTrackerEvaluator.CooldownStamp(Guide("G", new[] { Step("a", Manual()) }, complete: Stamp("Fin"))));
            Assert.AreEqual("K", QuestTrackerEvaluator.CooldownStamp(Guide("G", new[] { Step("a", Manual()) }, complete: Count("K", 3))));
            Assert.IsNull(QuestTrackerEvaluator.CooldownStamp(Guide("G", new[] { Step("a", Manual()) }, complete: All(Stamp("X"), Stamp("Y")))));
        }

        // ------------------------------------------------------------------ the wire cap

        [TestMethod]
        public void OversizedGuide_IsClampedTo32Steps_AndEncodesWithoutThrowing()
        {
            var g = Oversized(40);
            var ev = Eval(g, new FakeTrackerFacts());

            Assert.AreEqual(QuestTrackerWire.MaxSteps, ev.Steps.Count);

            var body = QuestTrackerWire.EncodeTracker(QuestTrackerWireTests.Now, ev.ToView(null));
            Assert.AreEqual(QuestTrackerWire.MaxSteps, Decoded.Parse(body).Count);
        }

        [TestMethod]
        public void OversizedGuide_ACurrentStepPastTheCapHasNoIndex()
        {
            var steps = Enumerable.Range(0, 40).Select(i => Step("s" + i, Stamp("S" + i))).ToArray();
            var g = Guide("Big", steps);
            var f = new FakeTrackerFacts();

            for (var i = 0; i < 35; i++)
                f.Stamp("S" + i);

            var ev = Eval(g, f);

            Assert.AreEqual(-1, ev.CurrentIndex, "the current step (index 35) is not among the 32 steps the client can see");
            Assert.AreEqual(QuestTrackerView.NoCurrentStep, ev.ToView(null).CurrentStep);
            Assert.AreEqual(32, ev.Steps.Count);
        }

        [TestMethod]
        public void LongStrings_AreClampedByTheEncoder()
        {
            var g = Guide("G", new[] { Step("a", Manual()) }, title: new string('t', 200), wiki: "https://x/" + new string('w', 400));
            var d = Decoded.Parse(QuestTrackerWire.EncodeTracker(QuestTrackerWireTests.Now, Eval(g, new FakeTrackerFacts()).ToView(null)));

            Assert.AreEqual(QuestTrackerWire.MaxTitleBytes, d.Title.Length);
            Assert.AreEqual(QuestTrackerWire.MaxWikiUrlBytes, d.Wiki.Length);
        }

        [TestMethod]
        public void Started_IsSetWhenAnyOwnConditionHolds_OrTheQuestIsComplete()
        {
            var g = Guide("G", new[] { Step("a", Stamp("A")), Step("m", Manual()) }, complete: Stamp("Fin"));

            Assert.IsFalse(Eval(g, new FakeTrackerFacts()).Started);
            Assert.IsTrue(Eval(g, new FakeTrackerFacts().Stamp("A")).Started);
            Assert.IsTrue(Eval(g, new FakeTrackerFacts().Stamp("Fin")).Started);
        }
    }
}
