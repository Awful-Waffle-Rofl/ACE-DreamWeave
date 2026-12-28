using System.Linq;

using ACE.Server.QuestTracker;

using static ACE.Server.Tests.QuestTracker.Gd;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The guide key <c>repeat.untimedFinish</c>, on the shipped Drifted Curator guide: the turn-in has no timer, so the countdown a player sees is
    /// the shard's pickup timer, and a new run still begins with the next shard.
    /// </summary>
    [TestClass]
    public class QuestTrackerUntimedFinishTests
    {
        private const string Pickup = "DriftCuratorShardPickup";
        private const string Turnin = "DriftCuratorReward";
        private const int Day = 72000;
        private const long Loot = 1_000_000;

        private static QuestGuide Curator
            => QuestGuideCatalog.Load(ShippedGuides.Folder()).Guides.Single(g => g.Id == "DriftedCurator");

        /// <summary>The two world rows as content ships them, and the shard looted at <paramref name="looted"/>.</summary>
        private static FakeTrackerFacts Looted(long now, long looted = Loot)
            => new FakeTrackerFacts { NowUnix = now }
                .Stamp(Pickup, 1, looted).WorldRow(Pickup, -1, Day).WorldQuest(Pickup, looted + Day)
                .WorldRow(Turnin, -1, 0);

        private static FakeTrackerFacts TurnedIn(FakeTrackerFacts f, long at) => f.Stamp(Turnin, 1, at).WorldQuest(Turnin, at);

        private static QuestStepState Step(QuestEvaluation ev, QuestGuide g, string id)
            => ev.Steps[g.Steps.ToList().FindIndex(s => s.Id == id)].State;

        [TestMethod]
        public void TurnedInTheSameDay_CountsDownFromTheLoot_NotFromTheTurnIn()
        {
            var f = TurnedIn(Looted(Loot + 7_200), Loot + 3_600);
            var ev = QuestTrackerEvaluator.Evaluate(Curator, f);

            Assert.IsTrue(ev.Complete);
            Assert.IsTrue(ev.Cooldown);
            Assert.AreEqual((uint)(Loot + Day), ev.AvailableAtUnix, "the countdown ends 20 h after the loot");
        }

        [TestMethod]
        public void TurnedInTheNextDay_ShowsNoCountdown()
        {
            var f = TurnedIn(Looted(Loot + Day + 7_200), Loot + Day + 3_600);
            var ev = QuestTrackerEvaluator.Evaluate(Curator, f);

            Assert.IsTrue(ev.Complete);
            Assert.IsFalse(ev.Cooldown, "the next shard can be looted now, whatever the turn-in time");
            Assert.AreEqual(QuestKind.Daily, QuestKindResolver.Resolve(Curator, f));
        }

        [TestMethod]
        public void HoldingAShard_IsNotComplete()
        {
            var g = Curator;
            var ev = QuestTrackerEvaluator.Evaluate(g, Looted(Loot + 60));

            Assert.IsFalse(ev.Complete);
            Assert.AreEqual(QuestStepState.Done, Step(ev, g, "shard"));
            Assert.AreEqual(QuestStepState.Current, Step(ev, g, "turnin"));
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void TheNextShard_BeginsANewRun(bool latched)
        {
            var g = Curator;
            var second = Loot + Day + 100;
            var f = TurnedIn(Looted(second + 60, looted: second), Loot + 3_600);

            var ev = QuestTrackerEvaluator.Evaluate(g, f, latched);

            Assert.IsFalse(ev.Complete, "the last turn-in does not finish the new run, latched or not");
            Assert.AreEqual(QuestStepState.Done, Step(ev, g, "shard"));
            Assert.AreEqual(QuestStepState.Current, Step(ev, g, "turnin"));
            Assert.AreEqual((uint)(second + Day), ev.AvailableAtUnix);
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void Random_CountsItAsDoneOnlyOnceTurnedIn(bool turnedIn)
        {
            // Far above both recommended levels, so random asks which quests were never completed.
            var lower = Guide("Lower", new[] { Gd.Step("a", Stamp("LowerA")) }, levelRec: 5);
            var f = Looted(Loot + Day + 100).WorldQuest(Turnin).WorldQuest("LowerDone");
            f.Level = 999;

            if (turnedIn)
                TurnedIn(f, Loot + 3_600);

            var pool = QuestRandomPicker.Candidates(new[] { Curator, lower }, f, null, null).Select(g => g.Id).ToArray();

            CollectionAssert.AreEqual(turnedIn ? new[] { "Lower" } : new[] { "DriftedCurator", "Lower" }, pool, string.Join(", ", pool));
        }

        [TestMethod]
        public void TheRunWarmsBothWorldRows()
            => CollectionAssert.IsSubsetOf(new[] { Pickup, Turnin }, Curator.WarmStamps.ToArray());

        [DataTestMethod]
        [DataRow("{ \"untimedFinish\": true }", "{ \"stamp\": \"Turnin\" }")]
        [DataRow("{ \"untimedFinish\": true, \"cooldownStamp\": \"Turnin\" }", "{ \"stamp\": \"Turnin\" }")]
        [DataRow("{ \"untimedFinish\": true, \"cooldownStamp\": \"Loot\" }", "{ \"allSteps\": true }")]
        [DataRow("{ \"untimedFinish\": true, \"cooldownStamp\": \"Loot\" }", "{ \"stamp\": \"Turnin\", \"min\": 2 }")]
        [DataRow("{ \"untimedFinish\": true, \"cooldownStamp\": \"Loot\", \"resetOn\": \"Run\" }", "{ \"stamp\": \"Turnin\" }")]
        [DataRow("{ \"untimedFinish\": true, \"cooldownStamp\": \"Loot\", \"kind\": \"once\" }", "{ \"stamp\": \"Turnin\" }")]
        public void Lint_RefusesUntimedFinishWithoutItsShape(string repeat, string complete)
        {
            var r = Lint(repeat, complete);

            Assert.IsNull(r.Guide);
            Assert.IsTrue(r.Diagnostics.Any(d => d.Contains("$.repeat.untimedFinish")), string.Join(" | ", r.Diagnostics));
        }

        [TestMethod]
        public void Lint_AcceptsItsShape()
        {
            var r = Lint("{ \"untimedFinish\": true, \"cooldownStamp\": \"Loot\" }", "{ \"stamp\": \"Turnin\" }");

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            Assert.AreEqual("Turnin", r.Guide.RepeatFinishStamp);
        }

        private static QuestGuideCatalog.ParseResult Lint(string repeat, string complete)
            => QuestGuideCatalog.ParseAndLint("{ \"version\": 1, \"id\": \"G\", \"title\": \"G\", \"tier\": \"A\", \"level\": { \"min\": 1 }, "
                + "\"repeat\": " + repeat + ", \"steps\": [ { \"id\": \"one\", \"text\": \"Do it.\", \"done\": { \"stamp\": \"Loot\" } } ], "
                + "\"complete\": " + complete + " }", "G.json");
    }
}
