using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>Design 4.1: reqHold at run start 0, Locked, and the firstOpen / direct walk (design section 6, character for character).</summary>
    [TestClass]
    public class QuestPrerequisitesTests
    {
        /// <summary>A guide that is done when its own "Done" stamp is held; every id in <paramref name="links"/> is a prerequisite it gates on.</summary>
        private static QuestGuide G(string id, params string[] links)
            => Guide(id, new[] { Step("a", Stamp(id + "A")) },
                requires: links.Length == 0 ? null : links.Select(l => (QuestCondition)Stamp(l + "Done")).ToList(),
                requiresGuides: links.Length == 0 ? null : links);

        /// <summary>G1 open, G2 needs G1, ... G(n) needs G(n-1).</summary>
        private static QuestGuide[] Chain(int n)
            => Enumerable.Range(1, n).Select(i => i == 1 ? G("G1") : G("G" + i, "G" + (i - 1))).ToArray();

        private static FakeTrackerFacts Done(params string[] ids)
        {
            var f = new FakeTrackerFacts();
            foreach (var id in ids)
                f.Stamp(id + "Done");
            return f;
        }

        private static string FirstOpen(QuestGuideCatalog c, string id, FakeTrackerFacts f) => QuestPrerequisites.FirstOpen(c.Get(id), c, f)?.Id;

        private static string Direct(QuestGuideCatalog c, string id, FakeTrackerFacts f) => QuestPrerequisites.Direct(c.Get(id), c, f)?.Id;

        // ---- reqHold and Locked ----------------------------------------------------------------------------------------

        [TestMethod]
        public void Holds_IsTrueWithNoRequires_AndFollowsTheStamps()
        {
            Assert.IsTrue(QuestPrerequisites.Holds(G("A"), new FakeTrackerFacts()));

            var b = G("B", "A");
            Assert.IsFalse(QuestPrerequisites.Holds(b, new FakeTrackerFacts()));
            Assert.IsTrue(QuestPrerequisites.Holds(b, Done("A")));
        }

        [TestMethod]
        public void Holds_UsesRunStartZero_NotTheGuidesOwnReset()
        {
            // The prerequisite stamp (500) is older than the guide's own reset stamp (900): about the past, so it still holds.
            var g = Guide("R", new[] { Step("a", Stamp("RA")) }, resetOn: "RunReset", requires: new QuestCondition[] { Stamp("Prereq") });
            var f = new FakeTrackerFacts().Stamp("Prereq", last: 500).Stamp("RunReset", last: 900);

            Assert.IsTrue(QuestPrerequisites.Holds(g, f));
        }

        [TestMethod]
        public void Locked_IsNotHoldingAndNotInProgress_OrComplete()
        {
            Assert.IsTrue(QuestPrerequisites.IsLocked(holds: false, started: false, complete: false));
            Assert.IsFalse(QuestPrerequisites.IsLocked(holds: false, started: true, complete: false), "in progress is never locked");
            Assert.IsTrue(QuestPrerequisites.IsLocked(holds: false, started: true, complete: true), "a complete repeatable guide can lock for its next run");
            Assert.IsFalse(QuestPrerequisites.IsLocked(holds: true, started: false, complete: false));
            Assert.IsFalse(QuestPrerequisites.IsLocked(holds: true, started: true, complete: true));
        }

        [TestMethod]
        public void IsLocked_OverFacts()
        {
            var b = G("B", "A");

            Assert.IsTrue(QuestPrerequisites.IsLocked(b, new FakeTrackerFacts()));
            Assert.IsFalse(QuestPrerequisites.IsLocked(b, Done("A")), "prerequisite held");
            Assert.IsFalse(QuestPrerequisites.IsLocked(b, new FakeTrackerFacts().Stamp("BA")), "partway through: Started, not Complete");
            Assert.IsTrue(QuestPrerequisites.IsLocked(b, Done("B")), "complete, and the prerequisite is gone");
        }

        // ---- the walk --------------------------------------------------------------------------------------------------

        [TestMethod]
        public void ChainOfFive_NamesTheDirectLink_AndTheFirstOpenOne()
        {
            var c = Catalog(Chain(5));
            var f = new FakeTrackerFacts();

            Assert.AreEqual("G4", Direct(c, "G5", f));
            Assert.AreEqual("G1", FirstOpen(c, "G5", f), "G1 is the only open link");

            f = Done("G1");
            Assert.AreEqual("G4", Direct(c, "G5", f));
            Assert.AreEqual("G2", FirstOpen(c, "G5", f));

            f = Done("G1", "G2", "G3");
            Assert.AreEqual("G4", FirstOpen(c, "G5", f), "G4 is open, so it is also the direct link");
            Assert.AreEqual("G4", Direct(c, "G5", f));
        }

        [TestMethod]
        public void ChainOfFive_EveryLinkOpen_HasNothingToStartFirst()
        {
            var c = Catalog(Chain(5));

            Assert.IsNull(FirstOpen(c, "G1", new FakeTrackerFacts()), "no links");
            Assert.AreEqual("G1", FirstOpen(c, "G2", new FakeTrackerFacts()));
            Assert.IsNull(FirstOpen(c, "G2", Done("G1")), "the only link is complete");
        }

        [TestMethod]
        public void Direct_FallsBackToTheFirstLinkInTheCatalog_WhenAllAreComplete()
        {
            var c = Catalog(Chain(3));

            Assert.AreEqual("G2", Direct(c, "G3", Done("G1", "G2")), "G2 is complete, but it is still the one link");
        }

        [TestMethod]
        public void Cycle_TerminatesAndFindsNothing()
        {
            // A <-> B, each locked by the other: the visited set stops the walk.
            var c = Catalog(G("A", "B"), G("B", "A"));
            var f = new FakeTrackerFacts();

            Assert.IsNull(FirstOpen(c, "A", f));
            Assert.IsNull(FirstOpen(c, "B", f));
            Assert.AreEqual("B", Direct(c, "A", f));
        }

        [TestMethod]
        public void MissingId_IsSkipped_AndNoLinkMeansNoDirect()
        {
            var c = Catalog(G("A", "Gone"), G("B", "Gone", "Real"), G("Real"));
            var f = new FakeTrackerFacts();

            Assert.IsNull(Direct(c, "A", f));
            Assert.IsNull(FirstOpen(c, "A", f));
            Assert.AreEqual("Real", Direct(c, "B", f), "the missing id is skipped, the next one is used");
            Assert.AreEqual("Real", FirstOpen(c, "B", f));
        }

        [TestMethod]
        public void AllOf_DirectIsTheFirstLinkNotComplete_InFileOrder()
        {
            var c = Catalog(G("A"), G("B"), G("C", "A", "B"));

            Assert.AreEqual("A", Direct(c, "C", new FakeTrackerFacts()));
            Assert.AreEqual("B", Direct(c, "C", Done("A")), "A is complete, B is next");
            Assert.AreEqual("B", FirstOpen(c, "C", Done("A")));
            Assert.AreEqual("A", FirstOpen(c, "C", Done("B")), "file order, not the order the player did them");
            Assert.IsTrue(QuestPrerequisites.IsLocked(c.Get("C"), Done("A")), "allOf: one of two held is still locked");
            Assert.IsFalse(QuestPrerequisites.IsLocked(c.Get("C"), Done("A", "B")));
        }

        [TestMethod]
        public void ALockedLinkIsRecursedInto_AndAnOpenOneAfterItIsUsed_WhenTheDeepWalkFindsNothing()
        {
            // C links [B, A]. B is locked by a flag nothing in the catalog can give (its own link is complete), so the walk moves on to A.
            var c = Catalog(G("A"), Guide("B", new[] { Step("a", Stamp("BA")) }, requires: new QuestCondition[] { Stamp("Flag") }, requiresGuides: new[] { "A2" }),
                G("A2"), G("C", "B", "A"));
            var f = Done("A2");

            Assert.AreEqual("A", FirstOpen(c, "C", f));
            Assert.AreEqual("B", Direct(c, "C", f), "direct is the first link not complete, locked or not");
        }

        [TestMethod]
        public void DepthCap_IsEight()
        {
            var c = Catalog(Chain(10));
            var f = new FakeTrackerFacts();

            Assert.AreEqual("G1", FirstOpen(c, "G9", f), "G1 is found at depth 7");
            Assert.IsNull(FirstOpen(c, "G10", f), "G1 would be nine levels down");
        }

        [TestMethod]
        public void TheGuideItselfIsInTheVisitedSet()
        {
            // Not lint-clean (a self link), but the walk must still end.
            var self = G("S", "S");
            var c = Catalog(self);

            Assert.IsNull(FirstOpen(c, "S", new FakeTrackerFacts()));
        }
    }
}
