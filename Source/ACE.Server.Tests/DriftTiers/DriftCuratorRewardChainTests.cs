using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The Drifted Curator shard turn-in on Morgethais (patches/drift_curator_reward.sql): a Refuse set keyed by the Drifted shard (a Give set
    /// would take the item before any emote ran, so nothing could be checked first). Pins the chain's order (pack room, then an ownership check,
    /// then the take, the rewards and the stamp), that there is NO turn-in timer (a shard in hand can always be turned in), the Summoning's
    /// placeholder amounts, that the retail shard's Refuse set (52008, emote 63327) is never touched, and the two quest rows.
    /// </summary>
    [TestClass]
    public class DriftCuratorRewardChainTests
    {
        // EmoteType / EmoteCategory ids, verified against ACE.Entity/Enum/EmoteType.cs and EmoteCategory.cs.
        private const int Tell = 10, TurnToTarget = 12, InqQuest = 21, StampQuest = 22, AwardDecayingLevelXP = 9007, TakeItems = 74, InqOwnsItems = 76,
            InqPackSpace = 89, AwardLuminance = 113, GiveFiber = 9005, Give = 3;
        private const int CatRefuse = 1, CatQuestSuccess = 12, CatQuestFailure = 13, CatTestSuccess = 22, CatTestFailure = 23;

        private const uint Shard = 1008802;
        private const uint StoneWcid = 1008803;
        private const string Timer = "DriftCuratorReward";
        private const string Room = "DriftCuratorRewardRoom";
        private const string Owns = "DriftCuratorRewardShard";

        private static string Root() => ClassAbilityAffinityDeclarationTests.RepoRoot();

        private static string PatchText() => File.ReadAllText(Path.Combine(Root(), "Content", "sql", "patches", "drift_curator_reward.sql")).Replace("\r\n", "\n");

        private static string QuestText() => File.ReadAllText(Path.Combine(Root(), "Content", "sql", "quests", "DriftCuratorReward.sql")).Replace("\r\n", "\n");

        private static List<DriftTierClaimChainTests.Set> Sets() => DriftTierClaimChainTests.Parse(PatchText());

        private static DriftTierClaimChainTests.Set Find(int category, string quest, long? wcid = null)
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

        [TestMethod]
        public void Refuse_KeyedOnTheDriftedShard_NoTurnInTimer()
        {
            var refuse = Find(CatRefuse, null, Shard);
            var a = Actions(refuse);

            CollectionAssert.AreEqual(new[] { TurnToTarget, InqPackSpace }, a.Select(x => x.Type).ToArray(), "TurnToTarget, then straight to the pack space check");
            Assert.AreEqual(Room, a[1].Message);
            Assert.AreEqual(2, a[1].Amount, "room for two items (the Fiber and the Drift Rynthid Stone)");

            Assert.AreEqual(1, Sets().Count(s => s.Category == CatRefuse), "one Refuse set in the patch");
            Assert.AreEqual(5, Sets().Count, "Refuse + 4 branch sets");
            Assert.IsFalse(Sets().SelectMany(s => s.Actions).Any(x => x.Type == InqQuest), "no quest is asked: a shard in hand can always be turned in");
            Assert.IsFalse(Sets().Any(s => s.Category == CatQuestSuccess || s.Category == CatQuestFailure), "no timer branch is left");

            // A live world DB holds the old timer branches: re-applying must still delete them.
            StringAssert.Contains(PatchText(), $"`category` IN (12, 13, 22, 23)\n   AND `quest` IN ('{Timer}', '{Room}', '{Owns}');");
        }

        [TestMethod]
        public void Order_OwnsThenTakeThenRewardsThenStamp()
        {
            var room = Actions(Find(CatTestSuccess, Room));

            CollectionAssert.AreEqual(new[] { InqOwnsItems }, room.Select(x => x.Type).ToArray(), "with room, the ownership guard runs before anything is taken");
            Assert.AreEqual(Owns, room[0].Message);
            Assert.AreEqual(Shard, (uint)room[0].Wcid.Value);
            Assert.AreEqual(1, room[0].Stack);

            var noRoom = Actions(Find(CatTestFailure, Room));

            CollectionAssert.AreEqual(new[] { Tell }, noRoom.Select(x => x.Type).ToArray());
            Assert.IsFalse(string.IsNullOrWhiteSpace(noRoom[0].Message), "a Tell carries text");

            var owns = Actions(Find(CatTestSuccess, Owns));

            CollectionAssert.AreEqual(new[] { TakeItems, AwardDecayingLevelXP, GiveFiber, Give, StampQuest, Tell }, owns.Select(x => x.Type).ToArray(),
                "take, then XP (which also pays the luminance), Fiber, the Drift Rynthid Stone, the turn-in stamp, the Tell");
            Assert.AreEqual(Shard, (uint)owns[0].Wcid.Value, "the take names the Drifted shard");
            Assert.AreEqual(1, owns[0].Stack, "one shard");
            Assert.AreEqual(StoneWcid, (uint)owns[3].Wcid.Value, "the Give hands over the Drift Rynthid Stone");
            Assert.AreEqual(1, owns[3].Stack, "one stone");
            Assert.AreEqual(Timer, owns[4].Message, "the turn-in is still stamped");
            Assert.IsFalse(string.IsNullOrWhiteSpace(owns[5].Message), "a Tell carries text");

            var notOwned = Actions(Find(CatTestFailure, Owns));

            CollectionAssert.AreEqual(new[] { Tell }, notOwned.Select(x => x.Type).ToArray(), "a shard that is gone pays nothing (TakeItems does not stop the chain on failure)");
            Assert.IsFalse(string.IsNullOrWhiteSpace(notOwned[0].Message), "a Tell carries text");
        }

        [TestMethod]
        public void PlaceholderAmounts_MatchSummoning()
        {
            var owns = Actions(Find(CatTestSuccess, Owns));

            Assert.AreEqual(300L, owns[1].Min, "decaying XP anchor level 300");
            Assert.AreEqual(1.008307, owns[1].Percent, "decaying XP growth per level above the anchor");
            Assert.IsNull(owns[1].Max64, "decaying XP uncapped");
            Assert.IsNull(owns[1].Min64);
            Assert.AreEqual(0.0002, owns[1].MaxDbl, "luminance opt-in: 0.02% of the XP credited");
            Assert.IsFalse(owns.Any(a => a.Type == AwardLuminance), "no flat AwardLuminance row (owner ruling 2026-12-04)");
        }

        [TestMethod]
        public void RetailShardRefuse_Untouched()
        {
            var sql = Regex.Replace(PatchText(), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);

            sql = Regex.Replace(sql, @"^[ \t]*--[^\n]*$", string.Empty, RegexOptions.Multiline);

            Assert.IsFalse(sql.Contains("52008"), "the patch never names the retail shard");
            Assert.IsFalse(sql.Contains("63327"), "nor the retail Refuse emote");
            Assert.IsFalse(Regex.IsMatch(sql, @"DELETE FROM `weenie_properties_emote`[^;]*(weenie_Class_Id`? *(=|IN)[^;]*5200)", RegexOptions.Singleline), "no delete reaches the retail shard's set");

            foreach (Match m in Regex.Matches(sql, @"DELETE FROM `weenie_properties_emote`.*?;", RegexOptions.Singleline))
            {
                StringAssert.Contains(m.Value, "`object_Id` = 51987", "every delete is on Morgethais");
                Assert.IsTrue(m.Value.Contains("1008802") || m.Value.Contains("DriftCuratorReward"), "every delete is keyed by the Drifted shard or this patch's quest names: " + m.Value);
            }

            StringAssert.Contains(PatchText(), "-- @invalidate: weenie:51987\n");
            StringAssert.Contains(PatchText(), "-- @depends-on: quests/DriftCuratorReward, weenies/1008802, weenies/1008803\n");
        }

        [TestMethod]
        public void QuestRows_PickupIsTheOnlyTimer()
        {
            Assert.IsTrue(Regex.IsMatch(QuestText(), @"INSERT INTO `quest`[^;]*'DriftCuratorReward', 0, -1,"), "the turn-in record has no timer (min_Delta 0)");

            var pickup = File.ReadAllText(Path.Combine(Root(), "Content", "sql", "quests", "DriftCuratorShardPickup.sql"));

            Assert.IsTrue(Regex.IsMatch(pickup, @"INSERT INTO `quest`[^;]*'DriftCuratorShardPickup', 72000, -1,"), "the pickup limiter stays at 20 h");
        }

        [TestMethod]
        public void Shard_IsBoundAndCarriesThePickupQuest()
        {
            var sql = File.ReadAllText(Directory.GetFiles(Path.Combine(Root(), "Content", "sql", "weenies"), Shard + " *.sql").Single());

            Assert.IsTrue(Regex.IsMatch(sql, $@"\({Shard},\s*33,\s*1\)"), "PropertyInt 33 Bonded = Bonded");
            Assert.IsTrue(Regex.IsMatch(sql, $@"\({Shard},\s*114,\s*1\)"), "PropertyInt 114 Attuned = Attuned (no trade, no give, no vault)");
            Assert.IsTrue(Regex.IsMatch(sql, $@"\({Shard},\s*33,\s*'DriftCuratorShardPickup'\)"), "PropertyString 33 Quest = the pickup limiter");
            Assert.IsFalse(Regex.IsMatch(sql, $@"\({Shard},\s*11,\s*\d+\)"), "PropertyInt 11 MaxStackSize: a second shard never merges into the first");
        }

        [TestMethod]
        public void Files_AreAscii()
        {
            foreach (var f in new[] { "Content/sql/patches/drift_curator_reward.sql", "Content/sql/quests/DriftCuratorReward.sql" })
            {
                var bytes = File.ReadAllBytes(Path.Combine(Root(), f));

                Assert.IsTrue(bytes.All(b => b == 9 || b == 10 || b == 13 || (b >= 32 && b < 127)), $"{f}: ASCII only");
            }
        }
    }
}
