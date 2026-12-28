using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.QuestStatus;
using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestStatus.RewardKit;
using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>
    /// A guide whose allSteps finish ends on a hand-in has no stamp leaf, so the reward anchor falls back to the cooldown stamp. When that stamp is an
    /// item pickup no emote writes, no writer exists; the hand-in itself still pays and is where the reward is read from. Pure; no database.
    /// </summary>
    [TestClass]
    public class QuestRewardCooldownFallbackTests
    {
        private const uint Giver = 9001;
        private const uint HandedItem = 7001;
        private const string Pickup = "SomeItemPickup";

        /// <summary>An item-pickup step (stamp leaf, but not the last step), then the hand-in to the giver; the cooldown stamp is the pickup.</summary>
        private static QuestGuide PickupGuide(string cooldown = Pickup)
            => Guide("PickupHandIn", new[] { Step("pick", Stamp(Pickup)), Step("return", HandInDet(new[] { (int)HandedItem }, new[] { (int)Giver }), npc: (int)Giver) },
                complete: AllSteps(), giver: new QuestGuideGiver((int)Giver, "Giver"), cooldownStamp: cooldown);

        private static PropertiesEmote HandInPays(long xp) => ForItem(EmoteCategory.Give, HandedItem, Act(EmoteType.TakeItems, wcid: HandedItem, stack: 1), Xp(xp));

        [TestMethod]
        public void A_cooldown_anchor_with_no_writer_derives_from_the_completing_hand_in()
        {
            var world = new FakeRewardWorld().Npc(Giver, false, HandInPays(5_000));
            var guide = PickupGuide();

            CollectionAssert.AreEquivalent(new[] { Pickup }, QuestRewardSummary.Anchors(guide).ToList(), "the anchor is the cooldown stamp");

            var block = QuestRewardSummary.Derive(guide, world, null, out var walked);

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status, string.Join(" | ", block.Lines));
            CollectionAssert.AreEqual(new[] { "5,000 XP" }, block.Lines.ToList());
            Assert.IsNotNull(walked);
        }

        [TestMethod]
        public void The_hand_in_fallback_also_runs_when_the_reverse_index_finds_no_writer()
        {
            var world = new FakeRewardWorld().Npc(Giver, false, HandInPays(5_000));
            var calls = 0;

            var block = QuestRewardSummary.Derive(PickupGuide(), world, () => { calls++; return world.Reverse; });

            Assert.AreEqual(1, calls, "the reverse index is still consulted first");
            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            CollectionAssert.AreEqual(new[] { "5,000 XP" }, block.Lines.ToList());
        }

        [TestMethod]
        public void A_cooldown_anchor_that_a_candidate_writes_still_derives_from_the_writer_not_the_hand_in()
        {
            // The Use set stamps the cooldown stamp and pays 9 XP; the Give set would pay 1,000. The writer wins, as before.
            var world = new FakeRewardWorld().Npc(Giver, false, Set(EmoteCategory.Use, null, Stmp(Pickup), Xp(9)), HandInPays(1_000));

            var block = QuestRewardSummary.Derive(PickupGuide(), world, null);

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            CollectionAssert.AreEqual(new[] { "9 XP" }, block.Lines.ToList());
        }

        [TestMethod]
        public void A_cooldown_anchor_written_by_a_reverse_index_wcid_still_derives_from_that_writer()
        {
            var world = new FakeRewardWorld().Npc(Giver, false, HandInPays(1_000)).Npc(50, false, Set(EmoteCategory.Use, null, Stmp(Pickup), Xp(77)));
            world.Reverse[Pickup] = new uint[] { 50 };

            var block = QuestRewardSummary.Derive(PickupGuide(), world, () => world.Reverse);

            CollectionAssert.AreEqual(new[] { "77 XP" }, block.Lines.ToList());
        }

        [TestMethod]
        public void A_cooldown_anchor_with_no_writer_and_a_hand_in_that_pays_nothing_stays_unknown()
        {
            var world = new FakeRewardWorld().Npc(Giver, false, ForItem(EmoteCategory.Give, HandedItem, Act(EmoteType.TakeItems, wcid: HandedItem, stack: 1), Tell("Thanks")));

            var block = QuestRewardSummary.Derive(PickupGuide(), world, null);

            Assert.AreEqual(QuestRewardStatus.Unknown, block.Status);
            Assert.AreEqual(0, block.Lines.Count);
            Assert.AreEqual((QuestRewardFlags)0, block.Flags);
        }

        [TestMethod]
        public void A_cooldown_anchor_with_no_writer_and_no_hand_in_npc_emotes_stays_unknown()
        {
            Assert.AreEqual(QuestRewardStatus.Unknown, QuestRewardSummary.Derive(PickupGuide(), new FakeRewardWorld(), null).Status);
        }

        [TestMethod]
        public void A_manual_finish_with_a_cooldown_stamp_and_no_writer_stays_unknown()
        {
            // No hand-in or talk step ends the quest, so there is nothing to fall back to.
            var guide = Guide("ManualWithCooldown", new[] { Step("a", Stamp(Pickup)) }, complete: new ManualCondition(), giver: new QuestGuideGiver((int)Giver, "Giver"), cooldownStamp: Pickup);
            var world = new FakeRewardWorld().Npc(Giver, false, HandInPays(5_000));

            Assert.AreEqual(QuestRewardStatus.Unknown, QuestRewardSummary.Derive(guide, world, null).Status);
        }

        [TestMethod]
        public void A_guide_naming_its_own_completion_stamp_that_nothing_writes_does_not_fall_back()
        {
            // The anchor is the guide's own complete stamp, not the cooldown fallback: an unwritten completion stamp is still Unknown.
            var guide = Guide("OwnStamp", new[] { Step("a", Stamp("Other")) }, complete: Stamp("Finished"), giver: new QuestGuideGiver((int)Giver, "Giver"));
            var world = new FakeRewardWorld().Npc(Giver, false, HandInPays(5_000));

            Assert.AreEqual(QuestRewardStatus.Unknown, QuestRewardSummary.Derive(guide, world, null).Status);
        }

        [TestMethod]
        public void An_allSteps_guide_whose_last_step_names_an_unwritten_completion_stamp_and_a_hand_in_stays_unknown()
        {
            // The anchor is the step's own stamp, not the cooldown fallback, and RootsOf is non-null here: only the flag keeps this Unknown.
            var guide = Guide("OwnStampAndHandIn",
                new[] { Step("return", All(Stamp("Written"), HandInDet(new[] { (int)HandedItem }, new[] { (int)Giver })), npc: (int)Giver) },
                complete: AllSteps(), giver: new QuestGuideGiver((int)Giver, "Giver"), cooldownStamp: Pickup);
            var world = new FakeRewardWorld().Npc(Giver, false, HandInPays(5_000));

            CollectionAssert.AreEquivalent(new[] { "Written" }, QuestRewardSummary.Anchors(guide).ToList());
            Assert.AreEqual(QuestRewardStatus.Unknown, QuestRewardSummary.Derive(guide, world, null).Status);
        }

        [TestMethod]
        public void A_cooldown_stamp_shared_by_more_than_three_writers_derives_from_the_hand_in()
        {
            // Four wcids write the stamp, so the reverse index treats it as shared and ignores them (as before); the roots come from the guide's own
            // hand-in step, so that is now the answer instead of Unknown.
            var world = new FakeRewardWorld().Npc(Giver, false, HandInPays(5_000));

            for (uint w = 50; w < 54; w++)
                world.Npc(w, false, Set(EmoteCategory.Use, null, Stmp(Pickup), Xp(77)));

            world.Reverse[Pickup] = new uint[] { 50, 51, 52, 53 };

            var block = QuestRewardSummary.Derive(PickupGuide(), world, () => world.Reverse);

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            CollectionAssert.AreEqual(new[] { "5,000 XP" }, block.Lines.ToList());
        }
    }
}
