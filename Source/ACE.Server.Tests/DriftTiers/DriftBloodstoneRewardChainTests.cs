using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The Drift Master Bloodstone Shard turn-in on Sir Donovan 43804 (patches/drift_bloodstone_reward.sql): the boss-room claim chain the
    /// Nexus and Dravann tiers share (DriftBossRoomRewardChain). Sir Donovan's retail Give and Use sets belong to other content and are never written.
    /// </summary>
    [TestClass]
    public class DriftBloodstoneRewardChainTests
    {
        private static readonly DriftBossRoomRewardChain Chain = new DriftBossRoomRewardChain
        {
            Npc = 43804, Trophy = 1009334, RetailItem = 43826, Timer = "DriftBloodstoneReward", Owns = "DriftBloodstoneRewardShard", Room = "DriftBloodstoneRewardRoom", Unit = "drift_bloodstone_reward", QuestFile = "DriftBloodstoneReward.sql", Pickup = "DriftBloodstoneShardPickup",
            Success = "This is not like the shard of the Master Bloodstone. The power in it comes from somewhere else entirely. Take this, and be careful down there. If the Drift is making its own Bloodstones, we are going to need you again.",
            NoItem = "You no longer have the shard in your possession.",
        };

        [TestMethod] public void Refuse_KeyedOnTheDriftShard_NoTurnInTimer() => Chain.AssertRefuse_KeyedOnTheTrophy_NoTurnInTimer();

        [TestMethod] public void Order_OwnsThenTakeThenRewardThenStamp() => Chain.AssertOrder_OwnsThenTakeThenRewardThenStamp();

        [TestMethod] public void Amounts_MatchTheCurator() => Chain.AssertAmounts_MatchTheCurator();

        [TestMethod] public void RetailSets_Untouched() => Chain.AssertRetailSetUntouched();

        [TestMethod]
        public void NoGiveOrUseSet_IsWritten()
        {
            // EmoteCategory Give = 6, Use = 7: another patch edits Sir Donovan's retail sets of both.
            var sets = DriftTierClaimChainTests.Parse(Chain.PatchText());

            Assert.IsTrue(sets.Count > 0, "positive control: the patch's sets parse");
            Assert.IsFalse(sets.Any(s => s.Category == 6 || s.Category == 7));
            Assert.IsFalse(System.Text.RegularExpressions.Regex.IsMatch(Chain.PatchText(), @"`category`\s*(=\s*(6|7)\b|IN \([^)]*\b(6|7)\b)"), "no delete reaches a Give or Use set");
        }

        [TestMethod] public void QuestRows_PickupIsTheOnlyTimer() => Chain.AssertQuestRows_PickupIsTheOnlyTimer();

        [TestMethod] public void Trophy_IsBoundAndCarriesThePickupQuest() => Chain.AssertTrophy_IsBoundAndCarriesThePickupQuest();

        [TestMethod] public void Files_AreAscii() => Chain.AssertFilesAreAscii();
    }
}
