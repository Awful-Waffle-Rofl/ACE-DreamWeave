using System.Collections.Generic;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// A step done by a kill OR by holding an item (<c>anyOf</c>). The item half latches under its own row, never the kill row, and the kill
    /// keeps being counted while only the item makes the step read done. A stamp half is left alone.
    /// </summary>
    [TestClass]
    public class QuestTrackerKillOrKeyTests
    {
        private const uint Key = 500;
        private const int Boss = 900, After = 901;
        private const string KillRow = "QuestTracker:G:boss";
        private const string LatchRow = "QuestTracker:G:boss:latch";

        private static readonly DetectorTrigger Observe = new DetectorTrigger.Observe();
        private static readonly DetectorTrigger KillBoss = new DetectorTrigger.Kill(Boss);
        private static readonly DetectorTrigger KillAfter = new DetectorTrigger.Kill(After);

        private static QuestCondition KeyOrKill(int need = 1) => Any(Item((int)Key), KillDet(need, Boss));

        /// <summary>boss (key or kill) -> after (kill).</summary>
        private static QuestGuide KeyGuide(string resetOn = null)
            => Guide("G", new[] { Step("boss", KeyOrKill()), Step("after", KillDet(1, After)) }, resetOn: resetOn);

        private static string[] Stamps(IEnumerable<DetectorWrite> writes) => writes.Select(w => w.Stamp).ToArray();

        private static string[] Plan(QuestGuide g, FakeTrackerFacts facts, DetectorTrigger trigger)
        {
            var writes = QuestTrackerDetectors.Plan(g, facts, false, trigger);

            foreach (var w in writes)
            {
                if (w.EraseFirst)
                    facts.Erase(w.Stamp);

                if (w.Update)
                    facts.Stamp(w.Stamp, (facts.HasQuest(w.Stamp) ? facts.GetQuestSolves(w.Stamp) : 0) + 1, facts.NowUnix);
            }

            return Stamps(writes);
        }

        private static QuestStepState Boss0(QuestGuide g, FakeTrackerFacts facts) => QuestTrackerEvaluator.Evaluate(g, facts).Steps[0].State;

        [TestMethod]
        public void AHeldKeyTicks_AndUsingItLeavesTheStepDone()
        {
            var g = KeyGuide();
            var facts = new FakeTrackerFacts().Items(Key, 1);

            CollectionAssert.AreEqual(new[] { LatchRow }, Plan(g, facts, Observe), "latched under its own row, never the kill row");
            facts.Items(Key, 0); // used on the door

            Assert.AreEqual(QuestStepState.Done, Boss0(g, facts));
            Assert.IsFalse(facts.HasQuest(KillRow), "no kill was made up");
            CollectionAssert.AreEqual(new[] { "QuestTracker:G:after" }, Plan(g, facts, KillAfter), "the next detector is reachable");
        }

        [TestMethod]
        public void AKillWhileTheKeyIsHeld_IsRecorded_AndUsingTheKeyLeavesTheStepDone()
        {
            foreach (var latchedFirst in new[] { true, false })
            {
                var g = KeyGuide();
                var facts = new FakeTrackerFacts().Items(Key, 1);

                if (latchedFirst)
                    Plan(g, facts, Observe);

                CollectionAssert.AreEqual(new[] { KillRow }, Plan(g, facts, KillBoss), "latched first: " + latchedFirst);
                facts.Items(Key, 0);

                Assert.AreEqual(QuestStepState.Done, Boss0(g, facts), "latched first: " + latchedFirst);
                Assert.AreEqual(1, facts.GetQuestSolves(KillRow));
            }
        }

        [TestMethod]
        public void AKillAlone_CountsUpToNeedAndStops_AndWritesNoLatchRow()
        {
            var g = Guide("G", new[] { Step("boss", KeyOrKill(2)), Step("after", KillDet(1, After)) });
            var facts = new FakeTrackerFacts();

            CollectionAssert.AreEqual(new[] { KillRow }, Plan(g, facts, KillBoss));
            Assert.AreEqual(QuestStepState.Current, Boss0(g, facts));
            CollectionAssert.AreEqual(new[] { KillRow }, Plan(g, facts, KillBoss));
            Assert.AreEqual(QuestStepState.Done, Boss0(g, facts));

            Assert.AreEqual(0, Plan(g, facts, KillBoss).Length, "the kill half is met: no more writes");
            Assert.AreEqual(0, Plan(g, facts, Observe).Length, "the other half does not hold, so nothing latches");

            facts.Items(Key, 1);
            Assert.AreEqual(0, Plan(g, facts, KillBoss).Length, "a key in the pack does not restart the count");
        }

        [TestMethod]
        public void EveryFellowInRange_GetsTheKill_WhateverTheyHold()
        {
            var fellows = new[] { "alice", "bob", "cara" };
            var credited = KillCreditRecipients.Resolve(new[] { ("alice", 10f) }, p => fellows.Where(f => f != p).ToArray());
            CollectionAssert.AreEquivalent(fellows, credited.ToArray());

            var g = KeyGuide();
            var packs = new Dictionary<string, FakeTrackerFacts>
            {
                ["alice"] = new FakeTrackerFacts().Items(Key, 1),              // looted the key
                ["bob"] = new FakeTrackerFacts().Stamp(LatchRow),              // held it once and used it
                ["cara"] = new FakeTrackerFacts(),                             // never had it
            };

            foreach (var who in credited)
            {
                CollectionAssert.AreEqual(new[] { KillRow }, Plan(g, packs[who], KillBoss), who);
                Assert.AreEqual(QuestStepState.Done, Boss0(g, packs[who]), who);
            }
        }

        [TestMethod]
        public void ACharacterSavedBeforeTheLatchRow_ReadsAsItDid()
        {
            var g = KeyGuide();

            var killed = new FakeTrackerFacts().Stamp(KillRow);
            Assert.AreEqual(QuestStepState.Done, Boss0(g, killed));
            Assert.AreEqual(0, Plan(g, killed, Observe).Length);

            var fresh = new FakeTrackerFacts();
            Assert.AreEqual(QuestStepState.Current, Boss0(g, fresh));
            Assert.AreEqual(0, Plan(g, fresh, Observe).Length);

            var holding = new FakeTrackerFacts().Items(Key, 1);
            Assert.AreEqual(QuestStepState.Done, Boss0(g, holding));
            CollectionAssert.AreEqual(new[] { LatchRow }, Plan(g, holding, Observe), "latched on the first look");
        }

        [TestMethod]
        public void AKillIsNotCounted_WhereAKillStepWouldNotCountIt()
        {
            // a later required step carries it
            var carried = Guide("G", new[] { Step("boss", KeyOrKill()), Step("after", Stamp("Later")) });
            Assert.AreEqual(0, Plan(carried, new FakeTrackerFacts().Stamp("Later"), KillBoss).Length, "carried");

            // an optional step is not carried, so its kill still counts while the key is held
            var optional = Guide("G", new[] { Side("boss", KeyOrKill()), Step("after", Stamp("Later")) });
            CollectionAssert.AreEqual(new[] { KillRow }, Plan(optional, new FakeTrackerFacts().Stamp("Later").Items(Key, 1), KillBoss), "optional");

            // the player ticked the step by hand
            var marked = Guide("G", new[] { Bypass("boss", KeyOrKill()), Step("after", KillDet(1, After)) });
            Assert.AreEqual(0, Plan(marked, new FakeTrackerFacts().Stamp(marked.MarkStamp(0)), KillBoss).Length, "marked");

            // an earlier required step still blocks it, key in the pack or not (an optional step carries nothing back)
            var blocked = Guide("G", new[] { Step("first", Item(1)), Side("boss", KeyOrKill()) });
            Assert.AreEqual(0, Plan(blocked, new FakeTrackerFacts().Items(Key, 1), KillBoss).Length, "blocked");
        }

        [TestMethod]
        public void AStampHalf_HasNoLatch_AndRecordsNoKillWhileTheStampMakesItDone()
        {
            // the shipped Bluespire shapes, and a step that mixes an item with a stamp
            var shapes = new (string Name, QuestCondition Done, int Solves)[]
            {
                ("kill or stampCount", Any(KillDet(1, Boss), new StampCountCondition("Task", 12)), 12),
                ("kill or stamp", Any(KillDet(1, Boss), Stamp("Task")), 1),
                ("kill, item or stamp", Any(Item((int)Key), KillDet(1, Boss), Stamp("Task")), 1),
            };

            foreach (var (name, done, solves) in shapes)
            {
                var g = Guide("G", new[] { Step("boss", done), Step("after", KillDet(1, After)) });
                Assert.IsFalse(g.IsLatchable(0), name);

                CollectionAssert.AreEqual(new[] { KillRow }, Plan(g, new FakeTrackerFacts(), KillBoss), name + ": control, the kill counts");

                var facts = new FakeTrackerFacts().Stamp("Task", solves);
                Assert.AreEqual(QuestStepState.Done, Boss0(g, facts), name);
                Assert.AreEqual(0, Plan(g, facts, Observe).Length, name + ": nothing latches");
                Assert.AreEqual(0, Plan(g, facts, KillBoss).Length, name + ": no kill while the stamp makes it done");

                facts.Erase("Task");
                Assert.AreEqual(QuestStepState.Current, Boss0(g, facts), name + ": the erased stamp undoes the step");
            }

            var mixed = Guide("G", new[] { Step("boss", shapes[2].Done), Step("after", KillDet(1, After)) });
            var holding = new FakeTrackerFacts().Items(Key, 1);
            Assert.AreEqual(0, Plan(mixed, holding, Observe).Length, "mixed: the item does not latch either");
            Assert.AreEqual(0, Plan(mixed, holding, KillBoss).Length, "mixed: nor is a kill recorded while it is held");
        }

        [TestMethod]
        public void TheLatchRowBelongsToTheRun_AndIsErasedWithIt()
        {
            var g = KeyGuide();
            var facts = new FakeTrackerFacts().Items(Key, 1);
            Plan(g, facts, Observe);
            Plan(g, facts, KillBoss);
            Plan(g, facts, KillAfter);

            Assert.IsTrue(g.WatchesStamp(LatchRow));
            facts.Stamp("GDone");
            CollectionAssert.Contains(Stamps(QuestTrackerDetectors.RetrackErase(null, "v1|G", Catalog(g), facts)), LatchRow, "a re-track starts clean");

            var open = new FakeTrackerFacts().Stamp(LatchRow);
            CollectionAssert.DoesNotContain(Stamps(QuestTrackerDetectors.RetrackErase(null, "v1|G", Catalog(g), open)), LatchRow, "an unfinished run keeps its rows");
            CollectionAssert.Contains(Stamps(QuestTrackerDetectors.RetrackErase("v1|G|done", "v1|G", Catalog(g), open)), LatchRow, "re-tracked from the done latch");

            var reset = KeyGuide(resetOn: "Daily");
            var stale = new FakeTrackerFacts().Stamp(LatchRow, 1, 100).Stamp("Daily", 1, 200);
            Assert.AreEqual(QuestStepState.Current, Boss0(reset, stale), "a row from the last run does not count");
        }

        [TestMethod]
        public void ATalkOrEnterBesideAStamp_WritesNothing_OnceTheStampMadeItDone()
        {
            var sets = new Dictionary<string, IReadOnlyList<ushort>> { ["cave"] = new ushort[] { 0x1234 } };
            var talk = Guide("G", new[] { Step("boss", Any(TalkDet(7), Stamp("Said"))) });
            var enter = Guide("G", new[] { Step("boss", Any(EnterDet("cave"), Stamp("Said"))) }, sets: sets);

            foreach (var (g, trigger) in new (QuestGuide, DetectorTrigger)[] { (talk, new DetectorTrigger.Talk(7, 0)), (enter, new DetectorTrigger.Enter(0x1234, 0)) })
            {
                CollectionAssert.AreEqual(new[] { KillRow }, Plan(g, new FakeTrackerFacts(), trigger), "control: the detector does fire before");
                Assert.AreEqual(0, Plan(g, new FakeTrackerFacts().Stamp("Said"), trigger).Length, "done by the stamp: nothing to record");
            }
        }

        [TestMethod]
        public void StepsOfOtherShapes_AreUnchanged()
        {
            var g = Guide("G", new[]
            {
                Step("plain", Item((int)Key)),
                Step("kill", KillDet(1, Boss)),
                Step("both", All(Item((int)Key), KillDet(1, Boss))),
                Step("talk", Any(TalkDet(7), Stamp("Said"))),
            });

            CollectionAssert.AreEquivalent(new[] { "QuestTracker:G:plain" }, g.LatchStamps.ToArray(), "only the plain step latches, under its own step row");
        }
    }
}
