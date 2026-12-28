using System.Collections.Generic;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>The pure chain resolver (guide field <c>next</c>): which guide starts, and the chat lines.</summary>
    [TestClass]
    public class QuestTrackerChainTests
    {
        private const ushort Academy = 0x7202;
        private const ushort Holtburg = 0xA9B4;
        private const ushort Shoushi = 0xDA55;
        private const ushort Elsewhere = 0x1234;

        private static Dictionary<string, IReadOnlyList<ushort>> Sets() => new()
        {
            ["academy"] = new ushort[] { Academy },
            ["holtburg"] = new ushort[] { Holtburg },
            ["shoushi"] = new ushort[] { Shoushi },
        };

        private static QuestGuideNextCandidate C(string id, string at = null) => new(id, at);

        private static QuestGuide From(QuestGuideNextOn on, params QuestGuideNextCandidate[] candidates)
            => Guide("Ac", new[] { Step("s", Stamp("AcStep")) }, complete: Stamp("AcDone"), title: "Training Academy", sets: Sets(),
                untrackOnLeave: "academy", next: new QuestGuideNext(on, candidates));

        private static QuestGuide Target(string id, int? levelMin = 1, string untrackOnLeave = null, Dictionary<string, IReadOnlyList<ushort>> sets = null, string title = null)
            => Guide(id, new[] { Step("s", Stamp(id + "Step")) }, complete: Stamp(id + "Done"), levelMin: levelMin, title: title, sets: sets, untrackOnLeave: untrackOnLeave);

        private static string Pick(QuestGuide from, QuestGuideNextOn on, ushort lb, FakeTrackerFacts f, params QuestGuide[] others)
            => QuestTrackerChain.NextPrimary(from, on, lb, Catalog(others.Prepend(from).ToArray()), f);

        [TestMethod]
        public void ALockedCandidate_IsSkipped_LikeACompleteOne()
        {
            var from = From(QuestGuideNextOn.Complete, C("Locked"), C("Open"));
            var locked = Guide("Locked", new[] { Step("s", Stamp("LockedStep")) }, levelMin: 1, requires: new QuestCondition[] { Stamp("Flag") });
            var open = Target("Open");

            Assert.AreEqual("v1|Open", Pick(from, QuestGuideNextOn.Complete, Elsewhere, new FakeTrackerFacts(), locked, open));
            Assert.AreEqual("v1|Locked", Pick(from, QuestGuideNextOn.Complete, Elsewhere, new FakeTrackerFacts().Stamp("Flag"), locked, open), "unlocked, first in file order");
            Assert.IsNull(Pick(From(QuestGuideNextOn.Complete, C("Locked")), QuestGuideNextOn.Complete, Elsewhere, new FakeTrackerFacts(), locked), "all locked: nothing chains");
        }

        [TestMethod]
        public void AtSet_PicksTheCandidateWhoseSetHoldsTheLandblock()
        {
            var from = From(QuestGuideNextOn.Leave, C("PH", "holtburg"), C("PS", "shoushi"));
            var others = new[] { Target("PH"), Target("PS") };

            Assert.AreEqual("v1|PH", Pick(from, QuestGuideNextOn.Leave, Holtburg, new FakeTrackerFacts(), others));
            Assert.AreEqual("v1|PS", Pick(from, QuestGuideNextOn.Leave, Shoushi, new FakeTrackerFacts(), others));
        }

        [TestMethod]
        public void NoSetMatches_ReturnsNull_ForALandblockOutsideEverySet()
        {
            var from = From(QuestGuideNextOn.Leave, C("PH", "holtburg"), C("PS", "shoushi"));

            Assert.IsNull(Pick(from, QuestGuideNextOn.Leave, Elsewhere, new FakeTrackerFacts(), Target("PH"), Target("PS")));
        }

        [TestMethod]
        public void ACandidateWithNoAt_IsACatchAll_InListOrder()
        {
            var from = From(QuestGuideNextOn.Leave, C("PH", "holtburg"), C("Any"), C("Later"));
            var others = new[] { Target("PH"), Target("Any"), Target("Later") };

            Assert.AreEqual("v1|PH", Pick(from, QuestGuideNextOn.Leave, Holtburg, new FakeTrackerFacts(), others), "the first that qualifies wins");
            Assert.AreEqual("v1|Any", Pick(from, QuestGuideNextOn.Leave, Elsewhere, new FakeTrackerFacts(), others), "a candidate with no at qualifies anywhere");
        }

        [TestMethod]
        public void OnlyTheMatchingTrigger_Chains()
        {
            var leave = From(QuestGuideNextOn.Leave, C("PH"));
            var complete = From(QuestGuideNextOn.Complete, C("PH"));

            Assert.IsNull(Pick(leave, QuestGuideNextOn.Complete, Holtburg, new FakeTrackerFacts(), Target("PH")), "a leave chain does not fire on complete");
            Assert.IsNull(Pick(complete, QuestGuideNextOn.Leave, Holtburg, new FakeTrackerFacts(), Target("PH")), "a complete chain does not fire on leave");
            Assert.AreEqual("v1|PH", Pick(complete, QuestGuideNextOn.Complete, Holtburg, new FakeTrackerFacts(), Target("PH")));
        }

        [TestMethod]
        public void AGuideWithNoNextBlock_NeverChains()
        {
            var plain = Target("Plain");

            Assert.IsNull(QuestTrackerChain.NextPrimary(plain, QuestGuideNextOn.Leave, Holtburg, Catalog(plain, Target("PH")), new FakeTrackerFacts()));
            Assert.IsNull(QuestTrackerChain.NextPrimary(null, QuestGuideNextOn.Leave, Holtburg, Catalog(plain), new FakeTrackerFacts()));
        }

        [TestMethod]
        public void ACandidateMissingFromTheCatalog_IsSkipped()
        {
            var from = From(QuestGuideNextOn.Leave, C("Gone"), C("PH"));

            Assert.AreEqual("v1|PH", Pick(from, QuestGuideNextOn.Leave, Holtburg, new FakeTrackerFacts(), Target("PH")));
            Assert.IsNull(Pick(From(QuestGuideNextOn.Leave, C("Gone")), QuestGuideNextOn.Leave, Holtburg, new FakeTrackerFacts()));
        }

        [TestMethod]
        public void TheGuideItself_IsSkipped_EvenWhenAHandBuiltFileNamesIt()
        {
            // the lint refuses a self candidate; a hand-built guide skips it, so the resolver is safe on its own
            var from = From(QuestGuideNextOn.Leave, C("Ac"), C("PH"));

            Assert.AreEqual("v1|PH", Pick(from, QuestGuideNextOn.Leave, Holtburg, new FakeTrackerFacts(), Target("PH")));
        }

        [TestMethod]
        public void ACompleteCandidate_IsSkipped_BySamePlayersStamps_OrItsCompletionRow()
        {
            var from = From(QuestGuideNextOn.Complete, C("A"), C("B"), C("C"));
            var others = new[] { Target("A"), Target("B"), Target("C") };

            Assert.AreEqual("v1|A", Pick(from, QuestGuideNextOn.Complete, Holtburg, new FakeTrackerFacts(), others));
            Assert.AreEqual("v1|B", Pick(from, QuestGuideNextOn.Complete, Holtburg, new FakeTrackerFacts().Stamp("ADone"), others), "A finished by its stamp");
            Assert.AreEqual("v1|C", Pick(from, QuestGuideNextOn.Complete, Holtburg, new FakeTrackerFacts().Stamp("ADone").Stamp("QuestTracker:B"), others), "B finished by its completion row");
            Assert.IsNull(Pick(from, QuestGuideNextOn.Complete, Holtburg, new FakeTrackerFacts().Stamp("ADone").Stamp("QuestTracker:B").Stamp("CDone"), others), "all finished: no chain");
        }

        [TestMethod]
        public void AnAreaBoundCandidate_IsSkipped_FromOutsideItsSet_AndChosenFromInside()
        {
            var bound = Target("Bound", untrackOnLeave: "hall", sets: new() { ["hall"] = new ushort[] { 0x0101 } });
            var from = From(QuestGuideNextOn.Leave, C("Bound"), C("PH"));

            Assert.AreEqual("v1|PH", Pick(from, QuestGuideNextOn.Leave, Holtburg, new FakeTrackerFacts(), bound, Target("PH")), "outside its area");
            Assert.AreEqual("v1|Bound", Pick(from, QuestGuideNextOn.Leave, 0x0101, new FakeTrackerFacts(), bound, Target("PH")), "inside its area");
        }

        [TestMethod]
        public void TheChain_NeverBlocksOnLevel()
        {
            var from = From(QuestGuideNextOn.Complete, C("Hard"));

            Assert.AreEqual("v1|Hard", Pick(from, QuestGuideNextOn.Complete, Holtburg, new FakeTrackerFacts { Level = 1 }, Target("Hard", levelMin: 10)));
        }

        // ---------------------------------------------------------------- lines

        [TestMethod]
        public void Lines_ReportTheFinishedGuide_ThenTheNewOne()
        {
            var from = Target("Ac", title: "Training Academy");
            var to = Target("PH", title: "Pathwarden (Holtburg)", levelMin: 1);

            CollectionAssert.AreEqual(new[] { "Training Academy complete. Now tracking: Pathwarden (Holtburg)." }, QuestTrackerChain.Lines(from, to, 5, fromComplete: true));
            CollectionAssert.AreEqual(new[] { "Now tracking: Pathwarden (Holtburg)." }, QuestTrackerChain.Lines(from, to, 5, fromComplete: false), "a leave without completion does not claim a finish");
        }

        [TestMethod]
        public void Lines_AddTheUnderLevelWarning_OnlyBelowTheMinimum()
        {
            var from = Target("Pw", title: "Pathwarden (Holtburg)");
            var door = Target("UD", title: "The Unbidden Door (Holtburg)", levelMin: 10);

            var under = QuestTrackerChain.Lines(from, door, 3, fromComplete: true);
            Assert.AreEqual(2, under.Count);
            Assert.AreEqual("Pathwarden (Holtburg) complete. Now tracking: The Unbidden Door (Holtburg).", under[0]);
            Assert.AreEqual("The Unbidden Door (Holtburg) is meant for level 10+. You can start it now, but it will be dangerous.", under[1]);

            Assert.AreEqual(1, QuestTrackerChain.Lines(from, door, 10, fromComplete: true).Count, "at the minimum: no warning");
            Assert.AreEqual(1, QuestTrackerChain.Lines(from, door, 40, fromComplete: true).Count);
            Assert.AreEqual(1, QuestTrackerChain.Lines(from, Target("NoMin", levelMin: null), 1, fromComplete: true).Count, "no level.min: no warning");
        }

        [TestMethod]
        public void Lines_AreAsciiAndUnderTheChatLimit()
        {
            var from = Target("Pw", title: "Pathwarden (Holtburg)");
            var door = Target("UD", title: "The Unbidden Door (Holtburg)", levelMin: 10);

            foreach (var line in QuestTrackerChain.Lines(from, door, 1, fromComplete: true))
            {
                Assert.IsTrue(line.Length < 255, line);
                Assert.IsTrue(line.All(c => c >= 0x20 && c <= 0x7E), "ASCII only: " + line);
            }
        }
    }
}
