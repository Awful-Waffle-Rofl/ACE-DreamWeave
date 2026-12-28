using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>Which guides are kill tasks (design "Which quests count as kill tasks"), over hand-built guides and the shipped ones.</summary>
    [TestClass]
    public class KillTaskCatalogTests
    {
        private static QuestGuideCatalog shipped;

        private static QuestGuideCatalog Shipped => shipped ??= QuestGuideCatalog.Load(ShippedGuides.Folder());

        private static QuestGuide Hunt(string id = "Hunt", bool? killTask = null, QuestCondition complete = null, params QuestGuideStep[] steps)
            => Guide(id, steps.Length > 0 ? steps : new[]
            {
                Step("start", Stamp(id + "Count"), npc: 5),
                Step("kill", Count(id + "Count", 50)),
                Step("return", Stamp(id + "Wait"), npc: 5),
            }, complete ?? Stamp(id + "Wait"), killTask: killTask);

        private static KillTask Only(QuestGuide g) => KillTaskCatalog.Of(Catalog(g)).Get(g.Id);

        [TestMethod]
        public void TheRule_DescribesTheTask()
        {
            var task = Only(Hunt());

            Assert.IsNotNull(task);
            Assert.AreEqual(1, task.CounterStep);
            Assert.AreEqual(2, task.LastStep);
            Assert.AreEqual(KillTaskEnd.FinishStamp, task.End);
            Assert.IsFalse(task.AnyCounter);
            CollectionAssert.AreEqual(new[] { new KillTaskCounterDef("HuntCount", 50) }, task.Counters.ToArray());
        }

        [TestMethod]
        public void TheRule_IndexesAreIntoAllSteps_OptionalStepsDoNotCount()
        {
            var task = Only(Hunt(steps: new[]
            {
                Step("extra", Stamp("X"), optional: true),
                Step("start", Stamp("HuntCount")),
                Step("side", Stamp("Y"), optional: true),
                Step("kill", Count("HuntCount", 50)),
                Step("totem", Stamp("Totem")),
                Step("return", Stamp("HuntWait")),
                Step("title", Stamp("Title"), optional: true),
            }));

            Assert.AreEqual(3, task.CounterStep);
            Assert.AreEqual(5, task.LastStep);
        }

        [TestMethod]
        public void TheRule_AnyCounterAndAllCounters()
        {
            var any = Only(Hunt(steps: new[] { Step("kill", Any(Count("A", 10), Count("B", 20))), Step("return", Stamp("HuntWait")) }));
            var all = Only(Hunt(steps: new[] { Step("kill", All(Count("A", 10), Count("B", 20))), Step("return", Stamp("HuntWait")) }));
            var doneStamps = Only(Hunt(steps: new[]
            {
                Step("kill", All(Any(Count("A", 10), Stamp("ADone")), Any(Count("B", 20), Stamp("BDone")))),
                Step("return", Stamp("HuntWait")),
            }));

            Assert.IsTrue(any.AnyCounter);
            Assert.IsFalse(all.AnyCounter);
            Assert.IsFalse(doneStamps.AnyCounter);
            CollectionAssert.AreEqual(new[] { "A", "B" }, doneStamps.Counters.Select(c => c.Stamp).ToArray());
        }

        [TestMethod]
        public void TheRule_Refuses()
        {
            var cases = new Dictionary<string, QuestGuide>
            {
                ["five required steps"] = Hunt(steps: new[] { Step("a", Stamp("a")), Step("b", Stamp("b")), Step("kill", Count("c", 5)), Step("d", Stamp("d")), Step("e", Stamp("HuntWait")) }),
                ["no counter"] = Hunt(steps: new[] { Step("a", Stamp("a")), Step("e", Stamp("HuntWait")) }),
                ["two counter steps"] = Hunt(steps: new[] { Step("k", Count("a", 5)), Step("l", Count("b", 5)), Step("e", Stamp("HuntWait")) }),
                ["counter last"] = Hunt(steps: new[] { Step("a", Stamp("a")), Step("k", Count("HuntWait", 5)) }),
                ["mixed counter step"] = Hunt(steps: new[] { Step("k", All(Count("a", 5), Item(7))), Step("e", Stamp("HuntWait")) }),
                ["kill detector beside the counter"] = Hunt(steps: new[] { Step("k", Any(Count("a", 5), KillDet(1, 9))), Step("e", Stamp("HuntWait")) }),
                ["talk between"] = Hunt(steps: new[] { Step("k", Count("a", 5)), Step("t", TalkDet(9)), Step("e", Stamp("HuntWait")) }),
                ["manual between"] = Hunt(steps: new[] { Step("k", Count("a", 5)), Step("m", Manual()), Step("e", Stamp("HuntWait")) }),
                ["finish not one stamp, no key"] = Hunt(complete: All(Stamp("HuntWait"), Stamp("Other"))),
                ["allSteps finish, no key"] = Hunt(complete: AllSteps()),
                ["killTask false"] = Hunt(killTask: false),
            };

            foreach (var (why, guide) in cases)
                Assert.IsNull(Only(guide), why);
        }

        [TestMethod]
        public void TheRule_HasItemAndStampMayStandBetween_DetectorsMayStandBefore()
        {
            Assert.IsNotNull(Only(Hunt(steps: new[]
            {
                Step("gate", TalkDet(9)), Step("k", Count("a", 5)), Step("i", All(Item(7), Stamp("s"))), Step("e", Stamp("HuntWait")),
            })));
        }

        [TestMethod]
        public void KillTaskFalse_TakesAGuideOut()
        {
            Assert.IsNotNull(Only(Hunt()));
            Assert.IsNull(Only(Hunt(killTask: false)));
        }

        [TestMethod]
        public void KillTaskTrue_EndsByCounterCleared_UnlessTheFinishIsOneStamp()
        {
            Assert.AreEqual(KillTaskEnd.CounterCleared, Only(Hunt(killTask: true, complete: AllSteps())).End);
            Assert.AreEqual(KillTaskEnd.FinishStamp, Only(Hunt(killTask: true)).End);
        }

        private static string Json(string killTask, string steps) => @"{ ""version"": 1, ""id"": ""K"", ""title"": ""K"", ""tier"": ""A"", " + killTask
            + @"""level"": { ""min"": 1 }, ""steps"": [" + steps + @"], ""complete"": { ""stamp"": ""Done"" } }";

        private const string CountStep = @"{ ""id"": ""k"", ""text"": ""Kill."", ""done"": { ""stampCount"": ""C"", ""need"": 5 } }";
        private const string LastStepJson = @"{ ""id"": ""r"", ""text"": ""Return."", ""done"": { ""stamp"": ""Done"" } }";

        [TestMethod]
        public void KillTaskTrue_NeedsOneCounterStepThatIsNotLast()
        {
            var ok = QuestGuideCatalog.ParseAndLint(Json(@"""killTask"": true, ", CountStep + "," + LastStepJson), "K.json");

            Assert.AreEqual(0, ok.Diagnostics.Count, string.Join("; ", ok.Diagnostics));
            Assert.AreEqual(true, ok.Guide.KillTask);

            var second = CountStep.Replace(@"""id"": ""k""", @"""id"": ""k2""");

            foreach (var steps in new[] { LastStepJson, LastStepJson + "," + CountStep, CountStep + "," + second + "," + LastStepJson })
            {
                var bad = QuestGuideCatalog.ParseAndLint(Json(@"""killTask"": true, ", steps), "K.json");

                Assert.IsNull(bad.Guide, steps);
                StringAssert.Contains(string.Join("; ", bad.Diagnostics), "$.killTask");
            }

            // false and absent need nothing.
            Assert.IsNotNull(QuestGuideCatalog.ParseAndLint(Json(@"""killTask"": false, ", LastStepJson), "K.json").Guide);
            Assert.IsNull(QuestGuideCatalog.ParseAndLint(Json("", LastStepJson), "K.json").Guide.KillTask);

            var notBool = QuestGuideCatalog.ParseAndLint(Json(@"""killTask"": ""yes"", ", CountStep + "," + LastStepJson), "K.json");
            Assert.IsNull(notBool.Guide);
        }

        [TestMethod]
        public void Get_IgnoresCase_AndOfIsBuiltOncePerCatalog()
        {
            var catalog = Catalog(Hunt(), Guide("Other", new[] { Step("a", Stamp("a")) }));
            var tasks = KillTaskCatalog.Of(catalog);

            Assert.AreSame(tasks, KillTaskCatalog.Of(catalog));
            Assert.AreEqual(1, tasks.Tasks.Count);
            Assert.AreEqual("Hunt", tasks.Get("hUNT").Guide.Id);
            Assert.IsNull(tasks.Get("Other"));
            Assert.IsNull(tasks.Get("Nothing"));
            Assert.IsNull(tasks.Get(null));
        }

        [TestMethod]
        public void Readers_CoverEveryStampAndItemAStateDependsOn()
        {
            var hunt = Guide("Hunt", new[]
            {
                Step("start", Stamp("Accept")),
                Step("kill", Count("HuntCount", 50)),
                Step("totem", Item(77)),
                Step("return", Stamp("HuntWait")),
            }, Stamp("HuntWait"), resetOn: "Reset", cooldownStamp: "Cool");
            var other = Guide("Other", new[] { Step("a", Stamp("OnlyOther")) });
            var catalog = Catalog(hunt, other);
            var tasks = KillTaskCatalog.Of(catalog);

            foreach (var stamp in new[] { "Accept", "huntcount", "HuntWait", "Reset", "Cool", hunt.RunMarkerStamp, hunt.CompletionStamp, hunt.LatchStamp(2) })
                Assert.AreEqual("Hunt", tasks.ReadersOfStamp(stamp).SingleOrDefault()?.Guide.Id, stamp);

            Assert.AreEqual(0, tasks.ReadersOfStamp("OnlyOther").Count);
            Assert.AreEqual(0, tasks.ReadersOfStamp(null).Count);
            Assert.AreEqual(1, tasks.ReadersOfItem(77).Count);
            Assert.AreEqual(0, tasks.ReadersOfItem(78).Count);
            Assert.IsTrue(tasks.AnyGuideReadsStamp("onlyother"), "a guide that is no kill task still reads it");
            Assert.IsTrue(tasks.AnyGuideReadsStamp("HuntCount"));
            Assert.IsFalse(tasks.AnyGuideReadsStamp("Loose"));
            Assert.IsFalse(tasks.AnyGuideReadsStamp(null));
        }

        // ---- the shipped guides ------------------------------------------------------------------------------------------

        [TestMethod]
        public void Shipped_HoldsTheAgreedTasks()
        {
            var ids = KillTaskCatalog.Of(Shipped).Tasks.Select(t => t.Guide.Id).ToList();

            var hunts = Shipped.Guides.Select(g => g.Id).Where(i => i.StartsWith("MaraeHunt", StringComparison.Ordinal)).ToList();
            Assert.IsTrue(hunts.Count > 0, "the control: there are Marae hunts");
            CollectionAssert.IsSubsetOf(hunts, ids, "every shipped Marae hunt is a kill task");
            Assert.IsNotNull(Shipped.Get("ZombieButler"));
            Assert.IsFalse(ids.Contains("ZombieButler"), "a crafting quest whose counters vanish midway");

            foreach (var id in new[] { "BluespireItDoesNotStop", "BluespireRosterOfTheDead", "BluespireThereWereNine", "BrokerContracts",
                "GearKnightConstruction", "TanadaSlaughter", "TownFounder" })
            {
                Assert.IsNotNull(Shipped.Get(id), id + " is a shipped guide");
                Assert.IsFalse(ids.Contains(id), id);
            }
        }

        [TestMethod]
        public void Shipped_EndByCounterCleared()
        {
            var cleared = KillTaskCatalog.Of(Shipped).Tasks.Where(t => t.End == KillTaskEnd.CounterCleared).Select(t => t.Guide.Id).ToArray();

            CollectionAssert.IsSubsetOf(new[]
            {
                "CopperGolemKingpinKillTask", "CoralGolemKillTask", "CoralGolemViceroyKillTask", "GlacialGolemMargraveKillTask", "GurogKillTask",
                "MoarsmenJailbreak", "MudGolemSludgeLordKillTask", "PlatinumGolemMountainKingKillTask", "PumpkinLordKillTask", "RuschkKillTask",
                "SnowTuskerKillTask", "TorgashsTasks",
            }, cleared);
        }

        /// <summary>Moarsmen Jailbreak's four bounties are turned in one at a time: a turned-in one reads done, not owed again.</summary>
        [TestMethod]
        public void Shipped_MoarsmenJailbreak_APartTurnIn_KeepsTheFinishedBountiesFull()
        {
            var task = KillTaskCatalog.Of(Shipped).Get("MoarsmenJailbreak");
            string[] counters = { "FreebooterKillTask0809", "FreebooterKillTaskBoss10809", "FreebooterKillTaskBoss20809", "FreebooterKillTaskBoss30809" };
            string[] waits = { "FreebooterKillTaskWait0809", "FreebooterKillTaskBoss1Wait0809", "FreebooterKillTaskBoss2Wait0809", "FreebooterKillTaskBoss3Wait0809" };
            var f = new FakeTrackerFacts { NowUnix = 2_000_000 };

            foreach (var wait in waits)
                f.WorldRow(wait, -1, 72000);

            foreach (var counter in counters)
                f.Stamp(counter, 0).WorldRow(counter, 100, 0);

            void Turn(int i)
            {
                f.Erase(counters[i]);
                f.Stamp(waits[i], 1).WorldQuest(waits[i], f.NowUnix + 72000);
            }

            string Read()
            {
                var s = KillTaskEvaluator.Evaluate(task, f);
                return s.State + " " + string.Join(" ", s.Counters.Select(c => $"{c.Have}/{c.Need}"));
            }

            Assert.AreEqual("InProgress 0/20 0/1 0/1 0/1", Read());
            f.Stamp(counters[0], 20).Stamp(counters[1], 1);
            Turn(0);
            Turn(1);
            Assert.AreEqual("InProgress 20/20 1/1 0/1 0/1", Read());
            f.Stamp(counters[2], 1).Stamp(counters[3], 1);
            Assert.AreEqual("Ready 20/20 1/1 1/1 1/1", Read());
        }

        /// <summary>
        /// A second run of a FinishStamp task must be visible to the evaluator: by repeat.resetOn, or every counter is a sign of a new run.
        /// A new task that fails this would never read InProgress again after its first turn-in.
        /// </summary>
        [TestMethod]
        public void Shipped_EverySecondRunCanBeSeen()
        {
            var blind = KillTaskCatalog.Of(Shipped).Tasks
                .Where(t => t.End == KillTaskEnd.FinishStamp && t.Guide.Repeat?.ResetOn == null && t.Guide.Repeat?.Kind != QuestGuideRepeat.Once)
                .Where(t => t.Guide.Complete is StampCondition { Min: null })
                .Where(t => t.Guide.RepeatFinishStamp == null
                    || !t.Counters.All(c => t.Guide.RepeatSignStamps.Contains(c.Stamp, StringComparer.OrdinalIgnoreCase)))
                .Select(t => t.Guide.Id).ToArray();

            Assert.AreEqual("", string.Join(",", blind));
        }

        [TestMethod]
        public void NoGuidesNextIsAKillTask()
        {
            var tasks = KillTaskCatalog.Of(Shipped);
            var chained = Shipped.Guides.Where(g => g.Next != null).SelectMany(g => g.Next.Guides.Select(c => c.Id)).ToList();

            Assert.IsTrue(chained.Count > 0, "the shipped guides chain somewhere");
            Assert.AreEqual("", string.Join(",", chained.Where(id => tasks.Get(id) != null)));
        }

        [TestMethod]
        public void EveryTaskHasAGiverOrFirstStepPlace()
        {
            var tasks = KillTaskCatalog.Of(Shipped).Tasks;
            var lost = tasks.Where(t => t.Guide.Giver == null && t.Guide.Steps.First(s => !s.Optional).EffectivePin == null).Select(t => t.Guide.Id);

            Assert.IsTrue(tasks.Count > 0);
            Assert.AreEqual("", string.Join(",", lost));
        }
    }
}
