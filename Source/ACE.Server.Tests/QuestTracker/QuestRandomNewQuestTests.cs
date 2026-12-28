using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Rule 3 of Docs/superpowers/specs/2026-12-26-quest-random-level-fit-design.md: when nothing fits the level, Random offers the highest
    /// quests the character has never completed. A guide's default complete stamp here is "&lt;id&gt;Done", which is also its cooldown stamp.
    /// </summary>
    [TestClass]
    public class QuestRandomNewQuestTests
    {
        private const int Level = 100;

        private static QuestGuide G(string id, int rec, int? recMax = null, bool exclusive = false, bool group = false, bool random = true)
            => Guide(id, new[] { Step("a", Stamp(id + "A")) }, levelRec: rec, levelRecMax: recMax, exclusive: exclusive, needsGroup: group, offeredByRandom: random);

        private static FakeTrackerFacts Facts(int level, IReadOnlyList<QuestGuide> guides)
        {
            var f = new FakeTrackerFacts { Level = level };

            foreach (var stamp in guides.Select(QuestTrackerEvaluator.CooldownStamp).Where(s => s != null))
                f.WorldQuest(stamp);

            return f;
        }

        private static string[] Pool(IReadOnlyList<QuestGuide> guides, IQuestTrackerFacts f, IReadOnlyList<string> skip = null,
            Func<QuestGuide, bool> filter = null, string primary = null, KillTaskCatalog killTasks = null)
            => QuestRandomPicker.Candidates(guides, f, primary, skip, filter: filter, killTasks: killTasks).Select(g => g.Id).ToArray();

        private static string[] Ids(params string[] ids) => ids.OrderBy(i => i, StringComparer.OrdinalIgnoreCase).ToArray();

        // ------------------------------------------------------------------ the pool

        [TestMethod]
        public void WhenNothingFits_TheTenHighestNewQuests_AndAllLevelWithTheTenth_CompletedNever()
        {
            var guides = new[]
            {
                G("N69", 69), G("N68", 68), G("Range", 10, recMax: 68), G("N67", 67), G("N66", 66), G("N65", 65), G("N64", 64), G("N63", 63),
                G("N62", 62), G("N61", 61), G("Tie61", 61), G("N60", 60), G("Done69", 69),
            };
            var f = Facts(Level, guides).Stamp("Done69Done");

            CollectionAssert.AreEqual(Ids("N69", "N68", "Range", "N67", "N66", "N65", "N64", "N63", "N62", "N61", "Tie61"), Pool(guides, f),
                "the top of a range is its level; the tie with the tenth is in; the completed one is not, though it is the highest and ready again");
        }

        [TestMethod]
        public void AFarHigherCharacter_GetsTheHighestQuests()
        {
            var guides = Enumerable.Range(1, 20).Select(i => G($"Q{i:00}", i * 10)).Append(G("Top", 5, recMax: 275)).ToArray();

            CollectionAssert.AreEqual(Ids("Top", "Q20", "Q19", "Q18", "Q17", "Q16", "Q15", "Q14", "Q13", "Q12"), Pool(guides, Facts(999, guides)));
        }

        [TestMethod]
        public void AQuestReadyAgainAtTheCurrentDifficulty_IsOfferedBeforeAnyNewQuest()
        {
            var guides = new[] { G("Repeat", 100), G("New", 60) };
            var f = Facts(Level, guides).Stamp("RepeatDone", last: 5);

            CollectionAssert.AreEqual(Ids("Repeat"), Pool(guides, f));
            CollectionAssert.AreEqual(Ids("New"), Pool(guides, f, skip: new[] { "Repeat" }), "just offered: the reroll moves on");
        }

        [TestMethod]
        public void AQuestOnCooldownAtTheCurrentDifficulty_DoesNotBlockTheNewOnes()
        {
            var guides = new[] { G("Cooling", 100), G("New", 60), G("Easier", 30) };
            var f = Facts(Level, guides).Stamp("CoolingDone").WorldQuest("CoolingDone", long.MaxValue);

            CollectionAssert.AreEqual(Ids("New", "Easier"), Pool(guides, f));
        }

        [TestMethod]
        public void TheQuestsThatStillPayAStampComeFirst_ElseAnyNeverCompleted()
        {
            var guides = new[] { G("High", 60), G("Paying", 50) };
            var f = Facts(Level, guides);

            CollectionAssert.AreEqual(Ids("High", "Paying"), Pool(guides, f), "neither pays");

            f.Pays("PayingDone");
            CollectionAssert.AreEqual(Ids("Paying"), Pool(guides, f), "the paying one, though it is lower");
            CollectionAssert.AreEqual(Ids("High"), Pool(guides, f, skip: new[] { "Paying" }), "the only paying one was just offered: any never completed");
        }

        [TestMethod]
        public void TheStampOfAGuide_IsItsCooldownStamp_OrALeafOfComplete_OrALeafOfAnyStep()
        {
            var cooldown = Guide("Cooldown", new[] { Step("a", Stamp("CooldownA")) }, AllSteps(), levelRec: 40, cooldownStamp: "CooldownWait");
            var leaf = Guide("Leaf", new[] { Step("a", Stamp("LeafA")) }, All(Stamp("LeafOne"), Any(Stamp("LeafTwo"))), levelRec: 30);
            var step = Guide("StepOnly", new[] { Step("a", Stamp("StepA")), Step("b", All(Any(Stamp("StepB"))), optional: true), Step("c", Manual()) }, AllSteps(), levelRec: 20);
            var none = Guide("None", new[] { Step("a", Manual()) }, AllSteps(), levelRec: 50);
            var guides = new[] { cooldown, leaf, step, none };

            foreach (var (name, expected) in new[]
            {
                ("CooldownWait", "Cooldown"), ("CooldownA", "Cooldown"), ("LeafTwo", "Leaf"), ("LeafA", "Leaf"), ("StepA", "StepOnly"), ("StepB", "StepOnly"),
            })
                CollectionAssert.AreEqual(Ids(expected), Pool(guides, Facts(Level, guides).Pays(name)), name);
        }

        [TestMethod]
        public void WithStampsInactive_EveryNeverCompletedQuestIsInThePool()
        {
            var guides = new[] { G("High", 60), G("Paying", 50) };
            var f = Facts(Level, guides).Pays("PayingDone");
            f.StampsActive = false;

            CollectionAssert.AreEqual(Ids("High", "Paying"), Pool(guides, f));
            Assert.AreEqual(0, f.WouldPayCalls, "a mule or a PvP template is not asked about names");
        }

        [TestMethod]
        public void WithNoNewQuestLeft_TheLowerStepsRun_ExclusiveFirst()
        {
            var guides = new[] { G("A69", 69), G("A60", 60), G("X60", 60, exclusive: true), G("A59", 59) };
            var f = Facts(Level, guides).Stamp("A69Done").Stamp("A60Done").Stamp("X60Done").Stamp("A59Done").Pays("A69Done");

            CollectionAssert.AreEqual(Ids("X60"), Pool(guides, f));
        }

        // ------------------------------------------------------------------ never completed

        /// <summary>
        /// The guide <c>Old</c> (the highest) beside <c>New</c>: without the rows both are offered, with them only New. Each case leaves one
        /// kind of trace of an earlier completion.
        /// </summary>
        private static void AssertNotNew(QuestGuide old, Action<FakeTrackerFacts> rows, string why)
        {
            var guides = new[] { old, G("New", 30) };
            CollectionAssert.AreEqual(Ids("Old", "New"), Pool(guides, Facts(Level, guides)), why + " (control: never done)");

            var f = Facts(Level, guides);
            rows(f);
            CollectionAssert.AreEqual(Ids("New"), Pool(guides, f), why);
        }

        [TestMethod]
        public void ARepeatableQuestCompletedInAnEarlierRun_IsNotNew()
        {
            var steps = new[] { Step("a", Stamp("OldA")) };

            // A new run has begun (the sign stamp OldA is newer than the finish), so the evaluation is not Complete: the finish row says it.
            var repeat = Guide("Old", steps, Stamp("OldDone"), levelRec: 60);
            var newRun = Facts(Level, new[] { repeat }).WorldRow("OldDone", -1, 100).Stamp("OldDone", last: 1_000).Stamp("OldA", last: 5_000);
            Assert.IsFalse(QuestTrackerEvaluator.Evaluate(repeat, newRun).Complete, "control: the evaluation alone would call it new");
            CollectionAssert.AreEqual(Ids("New"), Pool(new[] { repeat, G("New", 30) }, newRun.WorldQuest("NewDone")));

            // The cooldown stamp held, though the complete stamp has been erased.
            AssertNotNew(Guide("Old", steps, Stamp("OldDone"), levelRec: 60, cooldownStamp: "OldWait"), f => f.Stamp("OldWait"), "cooldown stamp");

            // resetOn: every row below is older than the run start.
            AssertNotNew(Guide("Old", steps, Manual(), levelRec: 60, resetOn: "Reset"),
                f => f.Stamp("QuestTracker:Old", last: 1_000).Stamp("Reset", last: 5_000), "completion row of a manual guide");

            AssertNotNew(Guide("Old", steps, All(Stamp("OldOne"), Stamp("OldTwo")), levelRec: 60, resetOn: "Reset"),
                f => f.Stamp("OldOne", last: 1_000).Stamp("OldTwo", last: 1_000).Stamp("Reset", last: 5_000), "composite complete");

            AssertNotNew(Guide("Old", steps, Stamp("OldDone"), levelRec: 60, resetOn: "Reset", cooldownStamp: "OldWait"),
                f => f.Stamp("OldDone", last: 1_000).Stamp("Reset", last: 5_000), "a complete stamp that is not the cooldown stamp");
        }

        [TestMethod]
        public void AQuestTheEvaluationCallsComplete_IsNotNew()
        {
            var handIn = Guide("Old", new[] { Step("a", HandInDet(new[] { 5 }, new[] { 6 })) }, AllSteps(), levelRec: 60);
            AssertNotNew(handIn, f => f.Stamp(handIn.DetectorStamp(0)), "detector row of the last step");

            var marked = Guide("Old", new[] { Bypass("a", Stamp("OldA")) }, AllSteps(), levelRec: 60);
            AssertNotNew(marked, f => f.Stamp(marked.MarkStamp(0)), "a mark on the last step");

            AssertNotNew(Guide("Old", new[] { Step("a", Stamp("OldA")) }, Item(77), levelRec: 60), f => f.Items(77, 1), "held item");
        }

        [TestMethod]
        public void AKillCounterCompletion_IsNotNew()
        {
            var counter = Guide("Old", new[] { Step("a", Count("OldCount", 30)) }, Count("OldCount", 30), levelRec: 60);
            AssertNotNew(counter, f => f.Stamp("OldCount", solves: 30), "the counter's row");
        }

        [TestMethod]
        public void ACompletionThatNeedsAStampSeveralTimes_IsNewUntilTheCountIsReached()
        {
            var steps = new[] { Step("a", Stamp("OldA")) };

            foreach (var complete in new QuestCondition[] { Stamp("Chain", 3), Count("Chain", 3) })
            {
                var guides = new[] { Guide("Old", steps, complete, levelRec: 60), G("New", 30) };

                CollectionAssert.AreEqual(Ids("Old", "New"), Pool(guides, Facts(Level, guides).Stamp("Chain", solves: 1)), $"{complete}: one solve of three");
                CollectionAssert.AreEqual(Ids("New"), Pool(guides, Facts(Level, guides).Stamp("Chain", solves: 3)), $"{complete}: three of three");
            }

            // A cooldown stamp of its own still says the guide was finished, whatever the count reads now.
            var waited = new[] { Guide("Old", steps, Stamp("Chain", 3), levelRec: 60, cooldownStamp: "OldWait"), G("New", 30) };
            CollectionAssert.AreEqual(Ids("New"), Pool(waited, Facts(Level, waited).Stamp("OldWait")));
        }

        [TestMethod]
        public void ACounterStamp_CountsForTheNewQuests_ButNotForTheStepIcon()
        {
            var inStep = Guide("InStep", new[] { Step("a", Count("StepKills", 10)) }, AllSteps(), levelRec: 40);
            // Inside an allOf the counter is no cooldown stamp, so only the walk over the completion finds it.
            var inComplete = Guide("InComplete", new[] { Step("a", Manual()) }, new AllOfCondition(new QuestCondition[] { Count("DoneKills", 10), Count("OtherKills", 5) }), levelRec: 30);
            var guides = new[] { G("High", 60), inStep, inComplete };

            CollectionAssert.AreEqual(Ids("High", "InStep", "InComplete"), Pool(guides, Facts(Level, guides)), "control: nothing pays");
            CollectionAssert.AreEqual(Ids("InStep"), Pool(guides, Facts(Level, guides).Pays("StepKills")));
            CollectionAssert.AreEqual(Ids("InComplete"), Pool(guides, Facts(Level, guides).Pays("DoneKills")));

            var flags = QuestTrackerEvaluator.Evaluate(inStep, Facts(Level, guides).Pays("StepKills")).Steps[0].Flags;
            Assert.IsFalse(flags.HasFlag(QuestStepFlags.EarnsStamp), "the step icon does not count a counter");
        }

        // ------------------------------------------------------------------ the hard rules

        [TestMethod]
        public void TheHardRules_HoldForNewQuests()
        {
            var hunt = Guide("Hunt", new[]
            {
                Step("start", Stamp("HuntCount")),
                Step("kill", Count("HuntCount", 50)),
                Step("return", Stamp("HuntWait")),
            }, Stamp("HuntWait"), levelRec: 69);
            var guides = new[] { hunt, G("Group", 68, group: true), G("Off", 67, random: false), G("Hard", 111), G("Plain", 60), G("Other", 50) };
            var tasks = KillTaskCatalog.Of(Catalog(guides));
            Assert.IsNotNull(tasks.Get("Hunt"), "control: Hunt is a kill task");
            var f = Facts(Level, guides);

            CollectionAssert.AreEqual(Ids("Hunt", "Plain", "Other"), Pool(guides, f, killTasks: tasks));
            CollectionAssert.AreEqual(Ids("Other"), Pool(guides, f, killTasks: tasks, filter: g => g.Id == "Other"));
            CollectionAssert.AreEqual(Ids("Hunt", "Other"), Pool(guides, f, killTasks: tasks, primary: "Plain"));

            f.InFellowship = true;
            CollectionAssert.AreEqual(Ids("Hunt", "Group", "Plain", "Other"), Pool(guides, f, killTasks: tasks));

            f.InFellowship = false;
            f.Stamp("HuntCount");
            CollectionAssert.AreEqual(Ids("Plain", "Other"), Pool(guides, f, killTasks: tasks), "a started kill task");
        }

        // ------------------------------------------------------------------ rerolls move on

        /// <summary>The pool after each of <paramref name="rolls"/> Randoms that always draw the first of the pool.</summary>
        private static List<string> Rolls(IReadOnlyList<QuestGuide> guides, FakeTrackerFacts f, int rolls, List<string[]> pools = null)
        {
            var history = new QuestRerollHistory();
            var picks = new List<string>();

            for (var i = 0; i < rolls; i++)
            {
                pools?.Add(Pool(guides, f, history.Snapshot()));
                var pick = QuestRandomPicker.Pick(guides, f, null, history.Snapshot(), () => 0).Id;
                history.Add(pick);
                picks.Add(pick);
            }

            return picks;
        }

        [TestMethod]
        public void OneLongRangeRepeatable_ThenTheHighestNewQuests_AndItReturnsOnlyOnceItLeftTheLastFive()
        {
            var news = Enumerable.Range(1, 12).Select(i => G($"N{i:00}", 271 - i)).ToArray();
            var guides = news.Append(G("Daily", 50, recMax: 500)).ToArray();
            var f = Facts(400, guides).Stamp("DailyDone", last: 5);
            var pools = new List<string[]>();

            var picks = Rolls(guides, f, 7, pools);

            CollectionAssert.AreEqual(new[] { "Daily", "N01", "N02", "N03", "N04", "N05", "Daily" }, picks);
            CollectionAssert.AreEqual(Ids("Daily"), pools[0]);
            CollectionAssert.AreEqual(news.Take(10).Select(g => g.Id).ToArray(), pools[1], "the ten highest new");
            CollectionAssert.AreEqual(news.Skip(1).Take(10).Select(g => g.Id).ToArray(), pools[2]);
        }

        [TestMethod]
        public void AFarHigherCharacter_GetsTheOneThatFits_ThenTheHighestNewQuests()
        {
            var lower = Enumerable.Range(1, 12).Select(i => G($"Q{i:00}", 301 - i)).ToArray();
            var guides = lower.Append(G("Golem", 740)).ToArray();
            var f = Facts(999, guides);

            CollectionAssert.AreEqual(Ids("Golem"), Pool(guides, f));
            CollectionAssert.AreEqual(lower.Take(10).Select(g => g.Id).ToArray(), Pool(guides, f, skip: new[] { "Golem" }));
            CollectionAssert.AreEqual(new[] { "Golem", "Q01", "Q02", "Q03", "Q04", "Q05", "Golem" }, Rolls(guides, f, 7));
        }

        [TestMethod]
        public void ThePayingNewQuests_AllOffered_GoOnToTheOthers()
        {
            var guides = new[] { G("Pay1", 40), G("Pay2", 30), G("High", 60), G("Low", 20) };
            var f = Facts(Level, guides).Pays("Pay1Done", "Pay2Done");

            CollectionAssert.AreEqual(Ids("Pay1", "Pay2"), Pool(guides, f));
            CollectionAssert.AreEqual(Ids("Pay2"), Pool(guides, f, skip: new[] { "Pay1" }), "the other paying one before any that does not pay");
            CollectionAssert.AreEqual(Ids("High", "Low"), Pool(guides, f, skip: new[] { "Pay1", "Pay2" }));
        }

        [TestMethod]
        public void WhenAllThreeStepsWereOffered_TheOneOfferedLongestAgoIsUsed_WhicheverStepHoldsIt()
        {
            var guides = new[] { G("Fit1", 100), G("Fit2", 100, exclusive: true), G("New1", 60), G("New2", 50) };
            var f = Facts(Level, guides).Stamp("Fit1Done").Stamp("Fit2Done").Pays("New1Done");

            CollectionAssert.AreEqual(Ids("New2"), Pool(guides, f, skip: new[] { "New2", "Fit1", "New1", "Fit2" }), "a new quest that pays nothing");
            CollectionAssert.AreEqual(Ids("New1"), Pool(guides, f, skip: new[] { "New1", "Fit2", "Fit1", "New2" }), "a new quest that pays");
            CollectionAssert.AreEqual(Ids("Fit1"), Pool(guides, f, skip: new[] { "Fit1", "Fit2", "New1", "New2" }), "a fitting one, though the other is exclusive");
        }

        [TestMethod]
        public void ThreeOfferedAtOneStep_GiveTheOldest()
        {
            var guides = new[] { G("A", 60), G("B", 60), G("C", 60) };
            var fresh = Facts(Level, guides);
            var done = Facts(Level, guides).Stamp("ADone").Stamp("BDone").Stamp("CDone");

            foreach (var (f, step) in new[] { (fresh, "the new quests"), (done, "a lower step") })
            {
                CollectionAssert.AreEqual(Ids("B"), Pool(guides, f, skip: new[] { "B", "C", "A" }), step);
                CollectionAssert.AreEqual(Ids("C"), Pool(guides, f, skip: new[] { "C", "A", "B" }), step);
            }
        }

        [TestMethod]
        [DataRow(1)]
        [DataRow(2)]
        public void FiveQuestsFittingAndNew_StayInRotation(int fitting)
        {
            var guides = Enumerable.Range(1, fitting).Select(i => G($"Daily{i}", 100))
                .Concat(Enumerable.Range(1, 5 - fitting).Select(i => G($"New{i}", 60 - i))).ToArray();
            var f = Facts(Level, guides);

            for (var i = 1; i <= fitting; i++)
                f.Stamp($"Daily{i}Done");

            var picks = Rolls(guides, f, 20);

            foreach (var g in guides)
                Assert.IsTrue(picks.Count(p => p == g.Id) >= 3, $"{g.Id}: {string.Join(",", picks)}");

            for (var i = 1; i < picks.Count; i++)
                Assert.AreNotEqual(picks[i - 1], picks[i], $"reroll {i}: {string.Join(",", picks)}");
        }

        [TestMethod]
        public void ASingleQuest_IsOfferedAgain()
        {
            var guides = new[] { G("Only", 100) };

            CollectionAssert.AreEqual(new[] { "Only", "Only", "Only" }, Rolls(guides, Facts(Level, guides), 3));
            CollectionAssert.AreEqual(new[] { "Only", "Only", "Only" }, Rolls(guides, Facts(Level, guides).Stamp("OnlyDone"), 3), "completed and ready again");
        }

        [TestMethod]
        public void AWhollyOfferedStep_IsRepeated_BeforeAnyLowerStep()
        {
            var guides = new[] { G("Fit", 100), G("Done60", 60), G("New", 30) };
            var f = Facts(Level, guides).Stamp("FitDone").Stamp("Done60Done");

            CollectionAssert.AreEqual(Ids("Fit"), Pool(guides, f, skip: new[] { "Fit", "New" }), "A");

            var noneFit = new[] { guides[1], guides[2] };
            CollectionAssert.AreEqual(Ids("New"), Pool(noneFit, f, skip: new[] { "New" }), "C");
            CollectionAssert.AreEqual(Ids("New"), Pool(noneFit, f.Pays("NewDone"), skip: new[] { "New" }), "B");
        }

        // ------------------------------------------------------------------ the history of the new quests

        [TestMethod]
        public void TheLatelyOfferedAreLeftOut_BeforeTheTenAreTaken()
        {
            var guides = Enumerable.Range(1, 12).Select(i => G($"Q{i:00}", 50 + i)).ToArray();
            var f = Facts(Level, guides);

            CollectionAssert.AreEqual(guides.Skip(2).Select(g => g.Id).ToArray(), Pool(guides, f), "control: the ten highest");
            CollectionAssert.AreEqual(guides.Take(10).Select(g => g.Id).ToArray(), Pool(guides, f, skip: new[] { "Q12", "Q11" }));
        }

        [TestMethod]
        public void Rerolls_WalkTheNewQuests_AndNeverOfferTheSameTwiceInARow()
        {
            var guides = new[] { G("A", 60), G("B", 50), G("C", 40) };
            var f = Facts(Level, guides);
            var history = new QuestRerollHistory();
            var picks = new List<string>();

            for (var i = 0; i < 12; i++)
            {
                var pick = QuestRandomPicker.Pick(guides, f, null, history.Snapshot(), () => 0).Id;
                history.Add(pick);
                picks.Add(pick);
            }

            CollectionAssert.AreEquivalent(new[] { "A", "B", "C" }, picks.Take(3).ToArray(), "each once before any repeats");

            for (var i = 1; i < picks.Count; i++)
                Assert.AreNotEqual(picks[i - 1], picks[i], $"reroll {i}");

            CollectionAssert.AreEqual(Ids("A"), Pool(new[] { guides[0] }, f, skip: new[] { "A" }), "a single one repeats");
        }

        [TestMethod]
        public void ExclusiveQuestsHaveNoPriority_HighestWins()
        {
            var guides = Enumerable.Range(1, 10).Select(i => G($"Q{i:00}", 50 + i)).Append(G("Ours", 30, exclusive: true)).ToArray();

            CollectionAssert.AreEqual(guides.Take(10).Select(g => g.Id).ToArray(), Pool(guides, Facts(Level, guides)), "an exclusive below the top ten is not offered");

            var high = guides.Append(G("OursHigh", 69, exclusive: true)).ToArray();
            CollectionAssert.AreEqual(Ids(high.Take(10).Skip(1).Select(g => g.Id).Append("OursHigh").ToArray()), Pool(high, Facts(Level, high)),
                "an exclusive inside the ten takes one place, not the pool");
        }

        // ------------------------------------------------------------------ cost

        private sealed class BatchCounting : FakeTrackerFacts, IQuestTrackerFacts
        {
            public int Batches;

            IQuestTrackerFacts IQuestTrackerFacts.BatchView()
            {
                Batches++;
                return this;
            }
        }

        [TestMethod]
        public void TheCharactersQuestsAreIndexedOnce_AndOnlyPastTheQuestsThatFit()
        {
            var guides = new[] { G("A", 60), G("B", 50) };
            var f = new BatchCounting { Level = 60 };
            f.WorldQuest("ADone").WorldQuest("BDone");

            CollectionAssert.AreEqual(Ids("A", "B"), Pool(guides, f));
            CollectionAssert.AreEqual(Ids("B"), Pool(guides, f, skip: new[] { "A" }));
            Assert.AreEqual(0, f.Batches, "a fitting quest not offered lately: nothing is evaluated");

            CollectionAssert.AreEqual(Ids("A"), Pool(guides, f, skip: new[] { "A", "B" }));
            Assert.AreEqual(1, f.Batches, "all that fits was offered");
            f.Batches = 0;

            f.Level = Level;
            CollectionAssert.AreEqual(Ids("A", "B"), Pool(guides, f));
            Assert.AreEqual(1, f.Batches);
        }
    }
}
