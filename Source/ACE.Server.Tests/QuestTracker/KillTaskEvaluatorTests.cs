using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>The state of one kill task for one character (plan S1's table), over fake facts.</summary>
    [TestClass]
    public class KillTaskEvaluatorTests
    {
        private const long Now = 2_000_000;
        private const int Cooldown = 72000;
        private const int ThreeDays = 3 * 86400;
        private const long LongAgo = 1_000;

        private static KillTask Task(QuestGuide g)
        {
            var task = KillTaskCatalog.Of(Catalog(g)).Get(g.Id);
            Assert.IsNotNull(task, g.Id + " is a kill task");
            return task;
        }

        private static KillTask Hunt(string kind = null, string resetOn = null, string accept = "HuntCount") => Task(Guide("Hunt", new[]
        {
            Step("start", Stamp(accept)),
            Step("kill", Count("HuntCount", 50)),
            Step("return", Stamp("HuntWait")),
        }, Stamp("HuntWait"), kind: kind, resetOn: resetOn));

        /// <summary>A golem-shaped task: ends by the counter being cleared, the last step is a held trophy.</summary>
        private static KillTask Golem() => Task(Guide("Golem", new[]
        {
            Step("start", Stamp("OnGolem")),
            Step("kill", Count("GolemDead", 10)),
            Step("return", Item(27271)),
        }, AllSteps(), killTask: true));

        private static FakeTrackerFacts Facts() => new() { NowUnix = Now };

        /// <summary>A stamp on a quest with a timer: solved at <paramref name="at"/>, solvable again <paramref name="delta"/> later.</summary>
        private static FakeTrackerFacts Timed(FakeTrackerFacts f, string name, long at, int delta = Cooldown, int max = -1)
            => f.Stamp(name, 1, at).WorldRow(name, max, delta).WorldQuest(name, at + delta);

        private static FakeTrackerFacts Counter(FakeTrackerFacts f, string name, int solves, long at, int max = 50)
            => f.Stamp(name, solves, at).WorldRow(name, max, 0).WorldQuest(name, at);

        private static KillTaskStatus Eval(KillTask t, FakeTrackerFacts f, uint clearedAt = 0) => KillTaskEvaluator.Evaluate(t, f, clearedAt);

        private static void AssertStatus(KillTaskStatus s, KillTaskState state, int step, params (int, int)[] counters)
        {
            Assert.AreEqual(state, s.State);
            Assert.AreEqual(step, s.StepIndex, "step index");
            CollectionAssert.AreEqual(counters, s.Counters.Select(c => (c.Have, c.Need)).ToArray(), "counters: " + string.Join(" ", s.Counters));
        }

        // ---- the table ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void NotTaken()
        {
            var s = Eval(Hunt(), Facts());

            AssertStatus(s, KillTaskState.NotTaken, 0, (0, 50));
            Assert.AreEqual(0u, s.TouchedAtUnix);
            Assert.AreEqual(0u, s.TurnedInAtUnix);
            Assert.AreEqual(0u, s.AvailableAtUnix);
            Assert.AreEqual(0u, KillTaskEvaluator.NextChangeUnix(s));
        }

        [TestMethod]
        public void InProgress_ByACounterRow_AtZeroToo()
        {
            var s = Eval(Hunt(), Counter(Facts(), "HuntCount", 12, Now - 60));

            AssertStatus(s, KillTaskState.InProgress, 1, (12, 50));
            Assert.AreEqual((uint)(Now - 60), s.TouchedAtUnix);
            Assert.AreEqual(0u, KillTaskEvaluator.NextChangeUnix(s));

            AssertStatus(Eval(Hunt(accept: "Accept"), Counter(Facts(), "HuntCount", 0, Now - 5)), KillTaskState.InProgress, 1, (0, 50));
        }

        [TestMethod]
        public void InProgress_ByAStepsOwnCondition_WithNoCounterRow()
        {
            var s = Eval(Hunt(accept: "Accept"), Facts().Stamp("Accept", 1, Now - 30));

            AssertStatus(s, KillTaskState.InProgress, 1, (0, 50));
            Assert.AreEqual((uint)(Now - 30), s.TouchedAtUnix, "the held step stamp");
        }

        [TestMethod]
        public void Ready_AndACountAboveTheNeed()
        {
            AssertStatus(Eval(Hunt(), Counter(Facts(), "HuntCount", 50, Now)), KillTaskState.Ready, 2, (50, 50));
            AssertStatus(Eval(Hunt(), Counter(Facts(), "HuntCount", 63, Now)), KillTaskState.Ready, 2, (63, 50));
        }

        [TestMethod]
        public void TurnedIn_UntilSixtySeconds_ThenOnCooldown()
        {
            var inside = Eval(Hunt(), Timed(Facts(), "HuntWait", Now - 59));

            AssertStatus(inside, KillTaskState.TurnedIn, 0, (0, 50));
            Assert.AreEqual((uint)(Now - 59), inside.TurnedInAtUnix);
            Assert.AreEqual((uint)(Now - 59 + Cooldown), inside.AvailableAtUnix);
            Assert.AreEqual((uint)(Now + 1), KillTaskEvaluator.NextChangeUnix(inside));

            var after = Eval(Hunt(), Timed(Facts(), "HuntWait", Now - 60));

            AssertStatus(after, KillTaskState.OnCooldown, 0, (0, 50));
            Assert.AreEqual((uint)(Now - 60), after.TurnedInAtUnix);
            Assert.AreEqual(after.AvailableAtUnix, KillTaskEvaluator.NextChangeUnix(after));
        }

        [TestMethod]
        public void TurnedIn_TheTimerEdge_AndTheThreeDayEdge()
        {
            KillTaskStatus EndedAgo(long ago) => Eval(Hunt(), Timed(Facts(), "HuntWait", Now - ago - Cooldown));

            Assert.AreEqual(KillTaskState.OnCooldown, EndedAgo(-1).State);
            Assert.AreEqual(KillTaskState.ReadyAgain, EndedAgo(0).State);

            var again = EndedAgo(ThreeDays - 1);

            AssertStatus(again, KillTaskState.ReadyAgain, 0, (0, 50));
            Assert.AreEqual((uint)(Now - ThreeDays + 1), again.AvailableAtUnix);
            Assert.AreEqual((uint)(Now + 1), KillTaskEvaluator.NextChangeUnix(again));

            var gone = EndedAgo(ThreeDays);

            AssertStatus(gone, KillTaskState.Gone, -1, (0, 50));
            Assert.AreEqual(0u, KillTaskEvaluator.NextChangeUnix(gone));
        }

        [TestMethod]
        public void TurnedIn_WithNoTimerOrOnceOnly_IsGoneAfterSixtySeconds()
        {
            FakeTrackerFacts NoTimer(long at) => Timed(Facts(), "HuntWait", at, delta: 0);
            FakeTrackerFacts Once(long at) => Timed(Facts(), "HuntWait", at, max: 1);

            Assert.AreEqual(KillTaskState.TurnedIn, Eval(Hunt(), NoTimer(Now - 59)).State);
            Assert.AreEqual(0u, Eval(Hunt(), NoTimer(Now - 59)).AvailableAtUnix);
            Assert.AreEqual(KillTaskState.Gone, Eval(Hunt(), NoTimer(Now - 60)).State);
            Assert.AreEqual(KillTaskState.Gone, Eval(Hunt(), Once(Now - 60)).State);
            Assert.AreEqual(KillTaskState.Gone, Eval(Hunt(kind: "once"), Timed(Facts(), "HuntWait", Now - 60)).State);
        }

        [TestMethod]
        public void TurnedIn_WithTheTimersQuestRowNotLoaded_HasNoTimer()
        {
            var inside = Eval(Hunt(), Facts().Stamp("HuntWait", 1, Now - 10));

            Assert.AreEqual(KillTaskState.TurnedIn, inside.State);
            Assert.AreEqual(0u, inside.AvailableAtUnix);
            Assert.AreEqual(KillTaskState.Gone, Eval(Hunt(), Facts().Stamp("HuntWait", 1, Now - 61)).State);
        }

        [TestMethod]
        public void CounterCleared_TurnedInByClearedAt_AndOnlyWithNoCounterRow()
        {
            var s = Eval(Golem(), Facts(), (uint)(Now - 59));

            AssertStatus(s, KillTaskState.TurnedIn, 0, (0, 10));
            Assert.AreEqual((uint)(Now - 59), s.TurnedInAtUnix);
            Assert.AreEqual(KillTaskState.Gone, Eval(Golem(), Facts(), (uint)(Now - 60)).State, "no timer");
            AssertStatus(Eval(Golem(), Counter(Facts(), "GolemDead", 1, Now, 10), (uint)(Now - 5)), KillTaskState.InProgress, 1, (1, 10));
        }

        [TestMethod]
        public void CounterCleared_Ready_AndItsCounterRowSaysWhetherItIsTaken()
        {
            AssertStatus(Eval(Golem(), Counter(Facts(), "GolemDead", 10, Now, 10)), KillTaskState.Ready, 2, (10, 10));
            // The trophy (the last step) and the accept stamp are held, but no counter row: not taken.
            AssertStatus(Eval(Golem(), Facts().Items(27271, 1).Stamp("OnGolem", 1, Now)), KillTaskState.NotTaken, 0, (0, 10));
        }

        [TestMethod]
        public void CounterCleared_AKeptTrophyDoesNotFillTheCounter()
        {
            var f = Counter(Facts(), "GolemDead", 2, Now, 10).Items(27271, 1);

            AssertStatus(Eval(Golem(), f), KillTaskState.InProgress, 1, (2, 10));
        }

        [TestMethod]
        public void OnCooldownAndReadyAgain_WithoutATurnInSeen()
        {
            var g = Task(Guide("Golem", new[] { Step("kill", Count("GolemDead", 10)), Step("return", Stamp("Paid")) },
                All(Stamp("Paid"), Stamp("Other")), cooldownStamp: "Paid", killTask: true));

            var cooling = Eval(g, Timed(Facts(), "Paid", Now - 100));

            AssertStatus(cooling, KillTaskState.OnCooldown, 0, (0, 10));
            Assert.AreEqual((uint)(Now - 100), cooling.TurnedInAtUnix);
            Assert.AreEqual((uint)(Now - 100 + Cooldown), cooling.AvailableAtUnix);
            Assert.AreEqual(KillTaskState.ReadyAgain, Eval(g, Timed(Facts(), "Paid", Now - Cooldown - 5)).State);
            Assert.AreEqual(KillTaskState.NotTaken, Eval(g, Timed(Facts(), "Paid", Now - Cooldown - ThreeDays)).State);
            Assert.AreEqual(KillTaskState.NotTaken, Eval(g, Facts().Stamp("Paid", 1, Now - 100)).State, "timer row not loaded");
        }

        // ---- counters ----------------------------------------------------------------------------------------------------

        private static KillTask AnyOfTwo() => Task(Guide("Any", new[]
        {
            Step("kill", Any(Count("A", 10), Count("B", 10))), Step("return", Stamp("AnyWait")),
        }, Stamp("AnyWait")));

        [TestMethod]
        public void AnyCounter_WithOnlyOneRowHeld()
        {
            AssertStatus(Eval(AnyOfTwo(), Counter(Facts(), "A", 4, Now, 10)), KillTaskState.InProgress, 0, (4, 10));
            AssertStatus(Eval(AnyOfTwo(), Counter(Facts(), "A", 10, Now, 10)), KillTaskState.Ready, 1, (10, 10));
        }

        [TestMethod]
        public void TouchedAt_IsTheNewestCounterRow()
        {
            var f = Counter(Counter(Facts(), "A", 4, Now - 500, 10), "B", 1, Now - 100, 10);

            Assert.AreEqual((uint)(Now - 100), Eval(AnyOfTwo(), f).TouchedAtUnix);
        }

        private static KillTask Gurog() => Task(Guide("Gurog", new[]
        {
            Step("start", All(Stamp("A"), Stamp("B"))),
            Step("hunt", All(Any(Count("A", 20), Stamp("ADone")), Any(Count("B", 20), Stamp("BDone")))),
            Step("return", All(Stamp("ADone"), Stamp("BDone"))),
        }, All(Stamp("ADone"), Stamp("BDone")), cooldownStamp: "BDone", killTask: true));

        [TestMethod]
        public void AStampThatSaysThisOneIsDone_FillsItsCounter_WhileItsTimerRuns()
        {
            var f = Timed(Counter(Facts(), "B", 3, Now, 20), "ADone", Now - 100);

            AssertStatus(Eval(Gurog(), f), KillTaskState.InProgress, 1, (20, 20), (3, 20));
        }

        [TestMethod]
        public void APartTurnIn_ChangesByItself_WhenTheDoneStampsTimerEnds()
        {
            var f = Timed(Counter(Facts(), "B", 3, Now, 20), "ADone", Now - 100);
            var s = Eval(Gurog(), f);

            Assert.AreEqual((uint)(Now - 100 + Cooldown), KillTaskEvaluator.NextChangeUnix(s));

            f.NowUnix = Now - 100 + Cooldown;
            var after = Eval(Gurog(), f);

            AssertStatus(after, KillTaskState.InProgress, 1, (0, 20), (3, 20));
            Assert.AreEqual(0u, KillTaskEvaluator.NextChangeUnix(after));
        }

        [TestMethod]
        public void AStampOfAnEarlierRun_FillsNothing()
        {
            // Both done stamps stay in the registry after their timers end. Retaken: two fresh counters.
            var f = Counter(Counter(Facts(), "A", 0, Now - 10, 20), "B", 0, Now - 10, 20);
            Timed(f, "ADone", LongAgo);
            Timed(f, "BDone", LongAgo);

            AssertStatus(Eval(Gurog(), f), KillTaskState.InProgress, 1, (0, 20), (0, 20));
        }

        [TestMethod]
        public void ACounterStepDoneByALaterStep_ReadsFull()
        {
            var t = Task(Guide("Eye", new[]
            {
                Step("kill", Count("C", 50)), Step("eye", Item(9)), Step("return", Stamp("EyeWait")),
            }, Stamp("EyeWait")));

            AssertStatus(Eval(t, Counter(Facts(), "C", 12, Now).Items(9, 1)), KillTaskState.Ready, 2, (50, 50));
        }

        [TestMethod]
        public void ALatchedCounterStep_ReadsFull()
        {
            var t = Hunt(accept: "Accept");
            var f = Counter(Facts(), "HuntCount", 12, Now).Stamp(t.Guide.LatchStamp(1), 1, Now);

            AssertStatus(Eval(t, f), KillTaskState.Ready, 2, (50, 50));
        }

        [TestMethod]
        public void AStepBetweenCounterAndTurnIn_LeftOver_IsInProgressOnThatStep()
        {
            var t = Task(Guide("Ruschk", new[]
            {
                Step("start", Stamp("C")), Step("kill", Count("C", 30)), Step("totem", Stamp("Totem")), Step("return", Stamp("RuschkWait")),
            }, Stamp("RuschkWait")));

            AssertStatus(Eval(t, Counter(Facts(), "C", 30, Now, 30)), KillTaskState.InProgress, 2, (30, 30));
            AssertStatus(Eval(t, Counter(Facts(), "C", 30, Now, 30).Stamp("Totem", 1, Now)), KillTaskState.Ready, 3, (30, 30));
        }

        [TestMethod]
        public void AStepBeforeTheCounter_ThatIsNeverRecorded_IsNotTheCurrentStep()
        {
            var t = Task(Guide("Jail", new[]
            {
                Step("start", Stamp("C")), Step("gate", TalkDet(41178)), Step("kill", Count("C", 20)), Step("return", Stamp("JailWait")),
            }, Stamp("JailWait")));

            AssertStatus(Eval(t, Counter(Facts(), "C", 3, Now, 20)), KillTaskState.InProgress, 2, (3, 20));
        }

        // ---- a task finished long ago and retaken (plan "Review focus" 1) ---------------------------------------------------

        private static FakeTrackerFacts OldRunLeftovers(KillTask t, FakeTrackerFacts f)
        {
            for (var i = 0; i < t.Guide.Steps.Count; i++)
                f.Stamp(t.Guide.DetectorStamp(i), 99, LongAgo).Stamp(t.Guide.LatchStamp(i), 99, LongAgo);

            return f.Stamp(t.Guide.CompletionStamp, 1, LongAgo);
        }

        [TestMethod]
        public void Retaken_FinishStamp_IsInProgress()
        {
            var t = Hunt();
            var f = OldRunLeftovers(t, Timed(Facts(), "HuntWait", LongAgo));

            Assert.AreEqual(KillTaskState.Gone, Eval(t, f).State, "before the retake");

            var s = Eval(t, Counter(f, "HuntCount", 0, Now - 10));

            AssertStatus(s, KillTaskState.InProgress, 1, (0, 50));
            Assert.AreEqual((uint)(Now - 10), s.TouchedAtUnix);
            Assert.AreEqual((uint)LongAgo, s.TurnedInAtUnix, "the last turn-in is sent in progress too");
        }

        [TestMethod]
        public void Retaken_WithResetOn_IsInProgress()
        {
            var t = Hunt(resetOn: "Accept", accept: "Accept");
            var f = OldRunLeftovers(t, Timed(Counter(Facts(), "HuntCount", 50, LongAgo), "HuntWait", LongAgo + 5)).Stamp("Accept", 1, LongAgo);

            Assert.AreEqual(KillTaskState.Gone, Eval(t, f).State, "before the retake");

            f.Stamp("Accept", 2, Now - 10);
            AssertStatus(Eval(t, f), KillTaskState.InProgress, 1, (0, 50));
            AssertStatus(Eval(t, Counter(f, "HuntCount", 0, Now - 10)), KillTaskState.InProgress, 1, (0, 50));
        }

        [TestMethod]
        public void Retaken_CounterCleared_IsInProgress()
        {
            var t = Golem();
            var f = OldRunLeftovers(t, Counter(Facts(), "GolemDead", 0, Now - 10, 10));

            AssertStatus(Eval(t, f), KillTaskState.InProgress, 1, (0, 10));
        }

        [TestMethod]
        public void Ready_ByStepStamps_IsReadOverTheRun_NotTheLastStep()
        {
            // The last step's own stamp is still held from an earlier run (it has no timer): it must not fill the counter.
            var t = Task(Guide("Paid", new[] { Step("kill", Count("C", 5)), Step("return", Stamp("PaidFlag")) }, AllSteps(), killTask: true));

            AssertStatus(Eval(t, Counter(Facts(), "C", 1, Now, 5).Stamp("PaidFlag", 1, LongAgo)), KillTaskState.InProgress, 0, (1, 5));
        }
    }
}
