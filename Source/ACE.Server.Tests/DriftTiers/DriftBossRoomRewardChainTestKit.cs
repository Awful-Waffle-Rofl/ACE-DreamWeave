using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The shared checks for a boss-room tier's trophy turn-in (the Curator's DriftCuratorRewardChainTests shape, less the Drift Rynthid Stone: the reward is
    /// the decaying XP and luminance plus one Fiber). One Refuse set keyed by the Drifted trophy; the chain's order; the
    /// Curator's amounts; the retail Give set untouched; no turn-in timer (a trophy in hand can always be turned in) and the pickup quest as the only limit.
    /// </summary>
    internal sealed class DriftBossRoomRewardChain
    {
        // EmoteType / EmoteCategory ids, verified against ACE.Entity/Enum/EmoteType.cs and EmoteCategory.cs.
        internal const int Tell = 10, TurnToTarget = 12, InqQuest = 21, StampQuest = 22, AwardDecayingLevelXP = 9007, TakeItems = 74, InqOwnsItems = 76,
            InqPackSpace = 89, AwardLuminance = 113, GiveFiber = 9005, Give = 3, DirectBroadcast = 18;
        internal const int CatRefuse = 1, CatQuestSuccess = 12, CatQuestFailure = 13, CatTestSuccess = 22, CatTestFailure = 23;

        internal uint Npc, Trophy, RetailItem;
        internal string Timer, Owns, Room, Unit, QuestFile, Pickup, Success, NoItem;

        /// <summary>Dialogue between the turn-in stamp and the closing Tell (<see cref="Success"/>); none by default.</summary>
        internal (int Type, double Delay, string Message)[] Dialogue = Array.Empty<(int, double, string)>();

        /// <summary>The closing Tell's delay; unchecked when null.</summary>
        internal double? SuccessDelay;

        private static string Root() => ClassAbilityAffinityDeclarationTests.RepoRoot();

        internal string PatchText() => File.ReadAllText(Path.Combine(Root(), "Content", "sql", "patches", Unit + ".sql")).Replace("\r\n", "\n");

        internal string QuestText() => File.ReadAllText(Path.Combine(Root(), "Content", "sql", "quests", QuestFile)).Replace("\r\n", "\n");

        private List<DriftTierClaimChainTests.Set> Sets() => DriftTierClaimChainTests.Parse(PatchText());

        private DriftTierClaimChainTests.Set Find(int category, string quest, long? wcid = null)
        {
            var found = Sets().Where(s => s.Category == category && s.Quest == quest && s.Wcid == wcid).ToList();

            Assert.AreEqual(1, found.Count, $"exactly one set (category {category}, quest {quest ?? "NULL"}, wcid {wcid?.ToString() ?? "NULL"})");
            return found[0];
        }

        private static List<DriftTierClaimChainTests.Act> Actions(DriftTierClaimChainTests.Set set)
        {
            var got = set.Actions.OrderBy(a => a.Order).ToList();

            for (var i = 0; i < got.Count; i++)
                Assert.AreEqual(i, got[i].Order, $"cat {set.Category} {set.Quest}: orders run 0..n");

            return got;
        }

        internal void AssertRefuse_KeyedOnTheTrophy_NoTurnInTimer()
        {
            var a = Actions(Find(CatRefuse, null, Trophy));

            CollectionAssert.AreEqual(new[] { TurnToTarget, InqPackSpace }, a.Select(x => x.Type).ToArray(), "TurnToTarget, then straight to the pack space check");
            Assert.AreEqual(Room, a[1].Message);
            Assert.AreEqual(1, a[1].Amount, "room for one item: the Fiber (the Curator asks for 2 because it also gives a stone)");
            Assert.AreEqual(1, Sets().Count(s => s.Category == CatRefuse), "one Refuse set in the patch");

            Assert.IsFalse(Sets().SelectMany(s => s.Actions).Any(x => x.Type == InqQuest), "no quest is asked: a trophy in hand can always be turned in");
            Assert.IsFalse(Sets().Any(s => s.Category == CatQuestSuccess || s.Category == CatQuestFailure), "no timer branch is left");

            // A live world DB holds the old timer branches: re-applying must still delete them.
            StringAssert.Contains(PatchText(), $"`category` IN (12, 13, 22, 23)\n   AND `quest` IN ('{Timer}', '{Room}', '{Owns}');");
        }

        internal void AssertOrder_OwnsThenTakeThenRewardThenStamp()
        {
            var room = Actions(Find(CatTestSuccess, Room));

            CollectionAssert.AreEqual(new[] { InqOwnsItems }, room.Select(x => x.Type).ToArray(), "with room, the ownership guard runs before anything is taken");
            Assert.AreEqual(Owns, room[0].Message);
            Assert.AreEqual(Trophy, (uint)room[0].Wcid.Value);
            Assert.AreEqual(1, room[0].Stack);

            var noRoom = Actions(Find(CatTestFailure, Room));

            CollectionAssert.AreEqual(new[] { Tell }, noRoom.Select(x => x.Type).ToArray());
            Assert.AreEqual("Make some room in your pack first.", noRoom[0].Message);

            var owns = Actions(Find(CatTestSuccess, Owns));

            // The Curator's order with no stone: take, XP (which also pays the luminance), the Fiber, the timer stamp, the Tell. No item Give.
            var expected = new[] { TakeItems, AwardDecayingLevelXP, GiveFiber, StampQuest }.Concat(Dialogue.Select(d => d.Type)).Append(Tell).ToArray();

            CollectionAssert.AreEqual(expected, owns.Select(x => x.Type).ToArray(), "take, XP, Fiber, the turn-in stamp, any extra dialogue, the Tell");
            Assert.AreEqual(Trophy, (uint)owns[0].Wcid.Value, "the take names the Drifted trophy");
            Assert.AreEqual(1, owns[0].Stack, "one trophy");
            Assert.AreEqual(Timer, owns[3].Message, "the turn-in is still stamped");
            for (var i = 0; i < Dialogue.Length; i++)
            {
                Assert.AreEqual(Dialogue[i].Message, owns[4 + i].Message, $"dialogue line {i}");
                Assert.AreEqual(Dialogue[i].Delay, owns[4 + i].Delay, $"dialogue line {i} delay");
            }

            Assert.AreEqual(Success, owns[^1].Message);

            if (SuccessDelay.HasValue)
                Assert.AreEqual(SuccessDelay.Value, owns[^1].Delay, "closing Tell delay");

            var notOwned = Actions(Find(CatTestFailure, Owns));

            CollectionAssert.AreEqual(new[] { Tell }, notOwned.Select(x => x.Type).ToArray(), "a trophy that is gone pays nothing (TakeItems does not stop the chain on failure)");
            Assert.AreEqual(NoItem, notOwned[0].Message);

            Assert.AreEqual(5, Sets().Count, "Refuse + 4 branch sets");
            Assert.AreEqual(1, Sets().SelectMany(s => s.Actions).Count(a => a.Type == GiveFiber), "exactly one Fiber");
            Assert.IsFalse(Sets().SelectMany(s => s.Actions).Any(a => a.Type == Give), "no item Give");
        }

        internal void AssertAmounts_MatchTheCurator()
        {
            var owns = Actions(Find(CatTestSuccess, Owns));

            Assert.AreEqual(300L, owns[1].Min, "decaying XP anchor level 300");
            Assert.AreEqual(1.008307, owns[1].Percent, "decaying XP growth per level above the anchor");
            Assert.IsNull(owns[1].Max64, "decaying XP uncapped");
            Assert.IsNull(owns[1].Min64);
            Assert.AreEqual(0.0002, owns[1].MaxDbl, "luminance opt-in: 0.02% of the XP credited");
            Assert.IsFalse(owns.Any(a => a.Type == AwardLuminance), "no flat AwardLuminance row (owner ruling 2026-12-04)");
        }

        internal void AssertRetailSetUntouched()
        {
            var sql = Regex.Replace(PatchText(), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);

            sql = Regex.Replace(sql, @"^[ \t]*--[^\n]*$", string.Empty, RegexOptions.Multiline);

            Assert.IsFalse(sql.Contains(RetailItem.ToString()), "the patch never names the retail item");
            Assert.IsFalse(Regex.IsMatch(sql, @"INSERT INTO `weenie_properties_emote` \(.*?VALUES \(" + Npc + @",\s+6\b", RegexOptions.Singleline), "no Give-category set is inserted");

            // Every delete is exactly one of two whole statements, so none can reach a retail set (Presk's retail turn-in is itself a category 1
            // set, keyed by the retail item): the Refuse set keyed by the Drifted trophy, or this chain's own three branch sets by quest name.
            var refuseDelete = $@"^DELETE FROM `weenie_properties_emote`\s+WHERE `object_Id` = {Npc} AND `category` = {CatRefuse} AND `weenie_Class_Id` = {Trophy};$";
            var branchDelete = $@"^DELETE FROM `weenie_properties_emote`\s+WHERE `object_Id` = {Npc} AND `category` IN \(12, 13, 22, 23\)\s+AND `quest` IN \((?<quests>'\w+'(?:, '\w+')*)\);$";
            var deletes = Regex.Matches(sql, @"DELETE\b[^;]*\bweenie_properties_emote\b[^;]*;", RegexOptions.IgnoreCase);

            Assert.IsTrue(deletes.Count > 0, "positive control: the patch's deletes are read");

            foreach (Match m in deletes)
            {
                var branch = Regex.Match(m.Value, branchDelete);

                Assert.IsTrue(Regex.IsMatch(m.Value, refuseDelete) ^ branch.Success, "a delete of an unexpected shape: " + m.Value);

                if (branch.Success)
                    CollectionAssert.AreEquivalent(new[] { Timer, Room, Owns }, branch.Groups["quests"].Value.Split(", ").Select(q => q.Trim('\'')).ToArray(), "exactly this chain's quest names");
            }

            StringAssert.Contains(PatchText(), $"-- @invalidate: weenie:{Npc}\n");
            StringAssert.Contains(PatchText(), $"-- @depends-on: quests/{Path.GetFileNameWithoutExtension(QuestFile)}, weenies/{Trophy}\n");
        }

        internal void AssertQuestRows_PickupIsTheOnlyTimer()
        {
            Assert.IsTrue(Regex.IsMatch(QuestText(), $@"INSERT INTO `quest`[^;]*'{Timer}', 0, -1,"), "the turn-in record has no timer (min_Delta 0)");

            var pickup = File.ReadAllText(Path.Combine(Root(), "Content", "sql", "quests", Pickup + ".sql"));

            Assert.IsTrue(Regex.IsMatch(pickup, $@"INSERT INTO `quest`[^;]*'{Pickup}', 72000, -1,"), "the pickup limiter stays at 20 h");
        }

        /// <summary>With no turn-in timer the trophy itself has to be bound to the looter: Bonded, Attuned, unstackable, and limited by its own pickup quest.</summary>
        internal void AssertTrophy_IsBoundAndCarriesThePickupQuest()
        {
            var file = Directory.GetFiles(Path.Combine(Root(), "Content", "sql", "weenies"), Trophy + " *.sql").Single();
            var sql = File.ReadAllText(file);

            Assert.IsTrue(Regex.IsMatch(sql, $@"\({Trophy},\s*33,\s*1\)"), "PropertyInt 33 Bonded = Bonded");
            Assert.IsTrue(Regex.IsMatch(sql, $@"\({Trophy},\s*114,\s*1\)"), "PropertyInt 114 Attuned = Attuned (no trade, no give, no vault)");
            Assert.IsTrue(Regex.IsMatch(sql, $@"\({Trophy},\s*33,\s*'{Pickup}'\)"), "PropertyString 33 Quest = the pickup limiter");
            Assert.IsFalse(Regex.IsMatch(sql, $@"\({Trophy},\s*11,\s*\d+\)"), "PropertyInt 11 MaxStackSize: a second trophy never merges into the first");
        }

        internal void AssertFilesAreAscii()
        {
            DriftBossRoomContentTestKit.AssertFilesAreAscii(new[] { "Content/sql/patches/" + Unit + ".sql", "Content/sql/quests/" + QuestFile });
        }
    }

    [TestClass]
    public class DriftNexusRewardChainTests
    {
        private static readonly DriftBossRoomRewardChain Chain = new DriftBossRoomRewardChain
        {
            Npc = 40807, Trophy = 1009203, RetailItem = 40804, Timer = "DriftNexusReward", Owns = "DriftNexusRewardMask", Room = "DriftNexusRewardRoom", Unit = "drift_nexus_reward", QuestFile = "DriftNexusReward.sql", Pickup = "DriftNexusMaskPickup",
            Success = "Ned turns the mask over slowly. 'This one has been through the Drift. Whatever wore it was more than the Master ever was. Take this, with my thanks.'",
            NoItem = "You do not have a Drifted mask.",
        };

        [TestMethod] public void Refuse_KeyedOnTheDriftedMask_NoTurnInTimer() => Chain.AssertRefuse_KeyedOnTheTrophy_NoTurnInTimer();

        [TestMethod] public void Order_OwnsThenTakeThenRewardThenStamp() => Chain.AssertOrder_OwnsThenTakeThenRewardThenStamp();

        [TestMethod] public void Amounts_MatchTheCurator() => Chain.AssertAmounts_MatchTheCurator();

        [TestMethod] public void RetailGiveSet_Untouched() => Chain.AssertRetailSetUntouched();

        [TestMethod] public void QuestRows_PickupIsTheOnlyTimer() => Chain.AssertQuestRows_PickupIsTheOnlyTimer();

        [TestMethod] public void Trophy_IsBoundAndCarriesThePickupQuest() => Chain.AssertTrophy_IsBoundAndCarriesThePickupQuest();

        [TestMethod] public void Files_AreAscii() => Chain.AssertFilesAreAscii();
    }

    [TestClass]
    public class DriftDravannRewardChainTests
    {
        private static readonly DriftBossRoomRewardChain Chain = new DriftBossRoomRewardChain
        {
            Npc = 45865, Trophy = 1009226, RetailItem = 45858, Timer = "DriftDravannReward", Owns = "DriftDravannRewardEssence", Room = "DriftDravannRewardRoom", Unit = "drift_dravann_reward", QuestFile = "DriftDravannReward.sql", Pickup = "DriftDravannEssencePickup",
            Success = "Omarah draws the essence close. 'Dravann, unmade twice. The Drift took him further than we feared. Take this, with our thanks.'",
            NoItem = "You do not carry the Drifted essence.",
        };

        [TestMethod] public void Refuse_KeyedOnTheDriftedEssence_NoTurnInTimer() => Chain.AssertRefuse_KeyedOnTheTrophy_NoTurnInTimer();

        [TestMethod] public void Order_OwnsThenTakeThenRewardThenStamp() => Chain.AssertOrder_OwnsThenTakeThenRewardThenStamp();

        [TestMethod] public void Amounts_MatchTheCurator() => Chain.AssertAmounts_MatchTheCurator();

        [TestMethod] public void RetailGiveSet_Untouched() => Chain.AssertRetailSetUntouched();

        [TestMethod] public void QuestRows_PickupIsTheOnlyTimer() => Chain.AssertQuestRows_PickupIsTheOnlyTimer();

        [TestMethod] public void Trophy_IsBoundAndCarriesThePickupQuest() => Chain.AssertTrophy_IsBoundAndCarriesThePickupQuest();

        [TestMethod] public void Files_AreAscii() => Chain.AssertFilesAreAscii();
    }

    [TestClass]
    public class DriftKeesonRewardChainTests
    {
        private static readonly DriftBossRoomRewardChain Chain = new DriftBossRoomRewardChain
        {
            Npc = 51897, Trophy = 1009307, RetailItem = 51921, Timer = "DriftKeesonReward", Owns = "DriftKeesonRewardLink", Room = "DriftKeesonRewardRoom", Unit = "drift_keeson_reward", QuestFile = "DriftKeesonReward.sql", Pickup = "DriftKeesonLinkPickup",
            Dialogue = new[]
            {
                (DriftBossRoomRewardChain.DirectBroadcast, 1.0, "Commander Presk turns the link over in one hand, then looks past you at the door."),
                (DriftBossRoomRewardChain.Tell, 0.0, "Rynthid work, and heavy enough for Keeson. My captain wears no chain, little messenger. Yours did, and still he guarded my door."),
                (DriftBossRoomRewardChain.Tell, 0.0, "So that is the bunker where I waited too long. I will not wait. Tell no one in Linvak that I needed to be shown."),
            },
            Success = "If he walks out of the Drift again, put him down again. Take this fiber for your trouble, and begone.",
            SuccessDelay = 0.0,
            NoItem = "You have no link for me. Speak quickly, or begone.",
        };

        [TestMethod] public void Refuse_KeyedOnTheDriftedLink_NoTurnInTimer() => Chain.AssertRefuse_KeyedOnTheTrophy_NoTurnInTimer();

        [TestMethod] public void Order_OwnsThenTakeThenRewardThenStampThenDialogue() => Chain.AssertOrder_OwnsThenTakeThenRewardThenStamp();

        [TestMethod] public void Amounts_MatchTheCurator() => Chain.AssertAmounts_MatchTheCurator();

        [TestMethod] public void RetailRefuseSet_Untouched() => Chain.AssertRetailSetUntouched();

        [TestMethod] public void QuestRows_PickupIsTheOnlyTimer() => Chain.AssertQuestRows_PickupIsTheOnlyTimer();

        [TestMethod] public void Trophy_IsBoundAndCarriesThePickupQuest() => Chain.AssertTrophy_IsBoundAndCarriesThePickupQuest();

        [TestMethod] public void Files_AreAscii() => Chain.AssertFilesAreAscii();
    }
}
