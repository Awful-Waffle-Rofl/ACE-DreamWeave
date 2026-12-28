using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.QuestStatus;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestStatus
{
    [TestClass]
    public class QuestStatusIndexTests
    {
        [TestMethod]
        public void Index_IsPerListInstance_SoAReloadedListIsNeverStale()
        {
            var original = E.List(E.Use(E.Tell()));
            var sameContentNewInstance = E.List(E.Use(E.Tell()));

            Assert.AreSame(QuestStatusIndex.For(original), QuestStatusIndex.For(original));
            Assert.AreNotSame(QuestStatusIndex.For(original), QuestStatusIndex.For(sameContentNewInstance));

            // An @import-sql reload hands the NPC a NEW list: the evaluator must see the new tree at once.
            var facts = new FakeQuestFacts().WorldQuest("Reloaded");
            Assert.AreEqual(QuestMarker.None, QuestStatusEvaluator.Evaluate(original, facts, null).Status);

            var reloaded = E.List(
                E.Use(E.InqQuest("Reloaded")),
                E.On(EmoteCategory.QuestFailure, "Reloaded", E.Stamp("Reloaded")));

            Assert.AreEqual(QuestMarker.Available, QuestStatusEvaluator.Evaluate(reloaded, facts, null).Status);
            Assert.AreEqual(QuestMarker.None, QuestStatusEvaluator.Evaluate(original, facts, null).Status, "the old instance keeps its own index");
        }

        [TestMethod]
        public void OwnedQuests_AreThePlayerQuestWrites_CommentStripped_CaseInsensitive()
        {
            var index = QuestStatusIndex.For(E.List(
                E.Use(E.InqQuest("ReadOnly"), E.A(EmoteType.StampMyQuest, "NpcOwnFlag"), E.A(EmoteType.StampFellowQuest, "FellowFlag")),
                E.On(EmoteCategory.QuestFailure, "ReadOnly", E.A(EmoteType.SetQuestCompletions, "Written@reset", amount: 0))));

            CollectionAssert.AreEquivalent(new[] { "Written" }, index.OwnedQuests.ToList());
            Assert.IsTrue(index.OwnedQuests.Contains("WRITTEN"));
        }

        [TestMethod]
        public void ErasedQuests_AreTheEraseQuestTargetsOnly_CommentStripped_CaseInsensitive()
        {
            var index = QuestStatusIndex.For(E.List(
                E.Use(E.InqQuest("Deed"), E.Stamp("StampedOnly"), E.A(EmoteType.EraseMyQuest, "NpcOwnFlag")),
                E.On(EmoteCategory.QuestSuccess, "Deed", E.Erase("Deed@payout"), E.AwardXP())));

            CollectionAssert.AreEquivalent(new[] { "Deed" }, index.ErasedQuests.ToList());
            Assert.IsTrue(index.ErasedQuests.Contains("DEED"));
            Assert.IsTrue(index.OwnedQuests.Contains("StampedOnly"), "owned, but never erased");
        }

        [TestMethod]
        public void Select_ShadowsLaterSetsOfTheSameProbability()
        {
            // GetEmoteSet sorts by Probability (stable) and takes the first set over the roll: of two Use sets at
            // probability 1, only the first can ever run.
            var first = E.Set(EmoteCategory.Use, null, null, 1f, E.Tell("first"));
            var second = E.Set(EmoteCategory.Use, null, null, 1f, E.Tell("second"));
            var index = QuestStatusIndex.For(E.List(first, second));

            var sets = index.Select(EmoteCategory.Use, null, null, out var mayBeNone);

            CollectionAssert.AreEqual(new[] { first }, sets.ToList());
            Assert.IsFalse(mayBeNone);
        }

        [TestMethod]
        public void Select_KeepsEverySetTheRollCanReach()
        {
            var rare = E.Set(EmoteCategory.Use, null, null, 0.2f, E.Tell("rare"));
            var common = E.Set(EmoteCategory.Use, null, null, 0.7f, E.Tell("common"));
            var never = E.Set(EmoteCategory.Use, null, null, 0f, E.Tell("never"));
            var index = QuestStatusIndex.For(E.List(common, never, rare));

            var sets = index.Select(EmoteCategory.Use, null, null, out var mayBeNone);

            CollectionAssert.AreEqual(new[] { common, rare }, sets.ToList(), "list order; the probability-0 set cannot be rolled");
            Assert.IsTrue(mayBeNone, "a roll of 0.7 or more selects nothing");
        }

        [TestMethod]
        public void ShadowedSet_DoesNotProduceAnOffer_ButItsStampMakesTheNpcGrey()
        {
            var npc = E.List(
                E.Use(E.Tell("greeting")),
                E.Use(E.InqQuest("Hidden")),
                E.On(EmoteCategory.QuestFailure, "Hidden", E.Stamp("Hidden")));

            Assert.AreEqual(QuestMarker.InProgress, QuestStatusEvaluator.Evaluate(npc, new FakeQuestFacts().WorldQuest("Hidden"), null).Status);
        }

        [TestMethod]
        public void ItemCount_IsMainPackPlusSidePacksPlusEquipped_SummingStacks()
        {
            const uint wcid = 7_000_002;

            var pack = FakeQuestFacts.MakePack(102, 7);
            var side = FakeQuestFacts.MakePack(24, 0);

            Assert.IsTrue(pack.TryAddToInventory(FakeVaultWorld.MakeStack(wcid, 6, 100)));
            Assert.IsTrue(pack.TryAddToInventory(FakeVaultWorld.MakeStack(9, 50, 100)), "another wcid never counts");
            Assert.IsTrue(pack.TryAddToInventory(side));
            Assert.IsTrue(side.TryAddToInventory(FakeVaultWorld.MakeStack(wcid, 4, 100)));

            var equipped = new List<WorldObject> { FakeVaultWorld.MakeStack(wcid, 2, 100), FakeVaultWorld.MakeStack(9, 1, 100) };

            Assert.AreEqual(12, QuestStatusItemCount.Count(pack, equipped, wcid));
            Assert.AreEqual(10, QuestStatusItemCount.Count(pack, null, wcid));
            Assert.AreEqual(2, QuestStatusItemCount.Count(null, equipped, wcid));
        }

        private static void AssertReadOnly<T>(IEnumerable<T> collection, string name)
        {
            Assert.IsNotNull(collection, name);
            Assert.IsNotInstanceOfType(collection, typeof(T[]), name + " must not be a writable array");
            Assert.IsNotInstanceOfType(collection, typeof(List<T>), name);
            Assert.IsNotInstanceOfType(collection, typeof(HashSet<T>), name);
            Assert.IsNotInstanceOfType(collection, typeof(SortedSet<T>), name);

            if (collection is ICollection<T> asCollection)
                Assert.IsTrue(asCollection.IsReadOnly, name + " is a mutable ICollection");
        }

        [TestMethod]
        public void ExposedCollections_AreReadOnly()
        {
            var npc = E.List(
                E.Give(55, E.AwardXP()),
                E.Use(E.InqQuest("Q")),
                E.On(EmoteCategory.QuestFailure, "Q", E.Stamp("Q"), E.InqOwns("I", 66, 1)));

            var index = QuestStatusIndex.For(npc);
            var result = QuestStatusEvaluator.Evaluate(npc, new FakeQuestFacts(), null);

            AssertReadOnly(QuestStatusEvaluator.MirroredBranchTypes, "MirroredBranchTypes");
            AssertReadOnly(QuestStatusEvaluator.UndecidableBranchTypes, "UndecidableBranchTypes");
            AssertReadOnly(QuestStatusEvaluator.BranchTargets(EmoteType.InqQuest), "BranchTargets");
            AssertReadOnly(index.OwnedQuests, "OwnedQuests");
            AssertReadOnly(index.ErasedQuests, "ErasedQuests");
            AssertReadOnly(index.ItemEntryWcids, "ItemEntryWcids");
            AssertReadOnly(index.QuestDependencies, "QuestDependencies");
            AssertReadOnly(index.WcidDependencies, "WcidDependencies");
            AssertReadOnly(index.Select(EmoteCategory.Use, null, null, out _), "Select");
            AssertReadOnly(result.QuestDependencies, "result.QuestDependencies");
            AssertReadOnly(result.WcidDependencies, "result.WcidDependencies");
        }

        [TestMethod]
        public void Select_IsCachedInTheIndex()
        {
            var index = QuestStatusIndex.For(E.List(E.Use(E.Tell())));

            Assert.AreSame(index.Select(EmoteCategory.Use, null, null), index.Select(EmoteCategory.Use, null, null));
        }

        [TestMethod]
        public void ItemEntries_OnlyCountTheWcidsTheNpcTakes()
        {
            var npc = E.List(E.Give(55, E.AwardXP()), E.Refuse(66, E.Tell()), E.Use(E.Tell()));
            var facts = new FakeQuestFacts();

            QuestStatusEvaluator.Evaluate(npc, facts, null);

            CollectionAssert.AreEquivalent(new uint[] { 55, 66 }, facts.CountCalls.Distinct().ToList());
        }
    }
}
