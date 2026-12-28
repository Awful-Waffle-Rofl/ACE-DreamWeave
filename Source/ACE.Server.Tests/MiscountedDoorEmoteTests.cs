using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database;
using ACE.Database.Models.World;
using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The Miscounted Door (Drift Network D5). Runs the SHIPPED emote rows of Census-Warden Hakim al-Sabri (1001434)
    /// and the Tally Stone (1001356) through the real EmoteManager and QuestManager, with the shipped quest
    /// definitions. The player is a bare Creature, whose quest registry is in memory, and kill credit goes through
    /// QuestManager.ApplyKillStamp (HandleKillTask itself needs a Player).
    ///
    /// Only the player-facing actions are swapped, so a branch can be observed without a session: every Tell,
    /// DirectBroadcast and Generate becomes a StampQuest of a marker quest, and TurnToTarget is dropped. Every quest
    /// inquiry, stamp, set and erase is the committed one.
    /// </summary>
    [TestClass]
    public class MiscountedDoorEmoteTests
    {
        private const uint Hakim = 1001434;
        private const uint TallyStone = 1001356;

        private const string Tally = "MiscountedDoorTally";
        private const string MarkedKill = "MiscountedDoorMarkedKill";
        private const string Complete = "MiscountedDoorComplete";

        private const string Offer = "The census on the Miscounted Door will not balance";
        private const string InProgress = "The order stands.";
        private const string Reward = "So it existed today.";
        private const string Cooldown = "The ledger says you have been through recently.";
        private const string StoneNoRun = "The stone holds no open count for you.";
        private const string Summon = "<summon>";

        private static readonly string[] Quests =
        {
            "MiscountedDoorAccepted", Complete, MarkedKill, "MiscountedDoorReward", Tally, "MiscountedDoorTallyStoneVisited"
        };

        private readonly Dictionary<string, string> markers = new Dictionary<string, string>();

        private double savedRate;

        [TestInitialize]
        public void SeedQuests()
        {
            savedRate = 1.0;    // the shipped default; CanSolve inside the 20h window reads it
            Assert.IsTrue(PropertyManager.ModifyDouble("quest_mindelta_rate", 1.0), "quest_mindelta_rate is missing from DefaultDoubleProperties");

            foreach (var name in Quests)
            {
                var file = Path.Combine(ClassAbilityAffinityDeclarationTests.RepoRoot(), "Content", "sql", "quests", name + ".sql");
                var maxSolves = EmoteSqlParser.ReadQuestMaxSolves(file, name);
                var minDelta = EmoteSqlParser.ReadQuestMinDelta(file, name);

                Assert.IsNotNull(maxSolves, $"{name}: no max_Solves in {file}");
                Assert.IsNotNull(minDelta, $"{name}: no min_Delta in {file}");

                DatabaseManager.World.AddCachedQuest(new Quest { Name = name, MaxSolves = maxSolves.Value, MinDelta = (uint)minDelta.Value });
            }
        }

        [TestCleanup]
        public void ClearQuests()
        {
            PropertyManager.ModifyDouble("quest_mindelta_rate", savedRate);

            foreach (var name in Quests.Concat(markers.Values))
                DatabaseManager.World.ClearCachedQuest(name);
        }

        [TestMethod]
        public void FirstTalk_OffersAndArmsBothCounters()
        {
            var warden = Npc(Hakim);
            var player = TestCreatures.CreateQuestBearer();

            Use(warden, player);

            AssertSaid(player, Offer);
            AssertArmed(player, Tally, 0);
            AssertArmed(player, MarkedKill, 0);
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(13)]
        [DataRow(24)]
        [DataRow(25)]
        public void TalkingAgain_WhileTheMiscountLives_ChangesNoCounter(int kills)
        {
            var warden = Npc(Hakim);
            var player = TestCreatures.CreateQuestBearer();
            Use(warden, player);
            KillTrash(player, kills);

            Use(warden, player);

            AssertArmed(player, Tally, kills);
            AssertArmed(player, MarkedKill, 0);
            AssertSaid(player, InProgress);
            Assert.IsFalse(Said(player, Offer), "the offer ran again mid-run");
        }

        [TestMethod]
        public void FinishedRun_LeavesNoCount_AndTheNextRunStartsAtZero()
        {
            var warden = Npc(Hakim);
            var stone = Npc(TallyStone);
            var player = TestCreatures.CreateQuestBearer();

            Use(warden, player);
            KillTrash(player, 24);
            Use(stone, player);
            Assert.IsFalse(Said(player, Summon), "the stone summoned at 24 of 25");

            KillTrash(player, 1);
            Use(stone, player);
            AssertSaid(player, Summon);

            KillBoss(player);
            Use(warden, player);
            AssertSaid(player, Reward);
            Assert.AreEqual(1, player.QuestManager.GetCurrentSolves(Complete));
            Assert.IsFalse(player.QuestManager.HasQuest(MarkedKill), "completion must erase the kill flag");
            Assert.IsFalse(player.QuestManager.HasQuest(Tally), "a finished run must not leave a census count");

            Use(stone, player);
            Assert.IsFalse(Said(player, Summon), "the stone summoned on the finished run's count");

            Use(warden, player);
            AssertSaid(player, Cooldown);
            Assert.IsFalse(player.QuestManager.HasQuest(Tally));
            Assert.IsFalse(player.QuestManager.HasQuest(MarkedKill));

            ExpireCooldown(player);
            Use(warden, player);
            AssertSaid(player, Offer);
            AssertArmed(player, Tally, 0);
            AssertArmed(player, MarkedKill, 0);
        }

        /// <summary>
        /// A character who finished a run before completion erased the Tally holds a count and no kill flag. The stone
        /// must not summon on that count, and the warden must give the offer: branching "in progress" on the Tally would
        /// leave The Miscount unable to credit them.
        /// </summary>
        [TestMethod]
        public void LeftoverCountWithNoKillFlag_SummonsNothing_GetsTheOfferAndStartsAtZero()
        {
            var warden = Npc(Hakim);
            var stone = Npc(TallyStone);
            var player = TestCreatures.CreateQuestBearer();
            player.QuestManager.Stamp("MiscountedDoorAccepted");    // without it the stone refuses at its first gate
            player.QuestManager.SetQuestCompletions(Tally, 25);
            player.QuestManager.Stamp(Complete);
            ExpireCooldown(player);

            Use(stone, player);
            Assert.IsFalse(Said(player, Summon), "the stone summoned on a leftover count with no open run");
            AssertSaid(player, StoneNoRun);
            AssertArmed(player, Tally, 25);

            Use(warden, player);

            AssertSaid(player, Offer);
            AssertArmed(player, Tally, 0);
            AssertArmed(player, MarkedKill, 0);
        }

        // ================= fixtures =================

        private Creature Npc(uint wcid)
        {
            var file = Directory.GetFiles(DriftTiers.DriftBossRoomContentTestKit.WeenieDir(), wcid + " *.sql").Single();
            var npc = TestCreatures.CreateQuestBearer("Test " + wcid);

            npc.Biota.PropertiesEmote = EmoteSqlParser.ParseEmoteSets(file).Select(set => new PropertiesEmote
            {
                Category = (EmoteCategory)set.Category,
                Probability = set.Probability,
                Quest = set.Quest,
                PropertiesEmoteAction = set.Actions
                    .Where(a => a.Type != (int)EmoteType.TurnToTarget)
                    .OrderBy(a => a.Order.Value)
                    .Select(Observable)
                    .ToList(),
            }).ToList();

            return npc;
        }

        private PropertiesEmoteAction Observable(EmoteSqlParser.EmoteAction action)
        {
            var type = (EmoteType)action.Type;
            var message = action.Message;

            if (type == EmoteType.Tell || type == EmoteType.DirectBroadcast || type == EmoteType.Generate)
            {
                type = EmoteType.StampQuest;
                message = Marker(action.Type == (int)EmoteType.Generate ? Summon : message);
            }

            return new PropertiesEmoteAction
            {
                Type = (uint)type,
                Message = message,
                Amount = action.Amount,
                Min = action.Min,
                Max = action.Max,
                WeenieClassId = action.WeenieClassId,
            };
        }

        private string Marker(string line)
        {
            if (!markers.TryGetValue(line, out var name))
            {
                name = "TestMiscountedDoorSaid" + markers.Count;
                markers.Add(line, name);
                DatabaseManager.World.AddCachedQuest(new Quest { Name = name, MaxSolves = -1, MinDelta = 0 });
            }

            return name;
        }

        private bool Said(Creature player, string prefix)
        {
            var lines = markers.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            Assert.AreEqual(1, lines.Count, $"expected exactly one line starting '{prefix}'");

            return player.QuestManager.HasQuest(markers[lines[0]]);
        }

        private void AssertSaid(Creature player, string prefix) => Assert.IsTrue(Said(player, prefix), $"did not hear '{prefix}'");

        private static void AssertArmed(Creature player, string quest, int solves)
        {
            Assert.IsTrue(player.QuestManager.HasQuest(quest), $"{quest} is not held");
            Assert.AreEqual(solves, player.QuestManager.GetCurrentSolves(quest), quest);
        }

        private void Use(Creature npc, Creature player)
        {
            foreach (var marker in markers.Values)
                player.QuestManager.Erase(marker);

            npc.EmoteManager.ExecuteEmoteSet(EmoteCategory.Use, null, player);

            Assert.IsFalse(npc.EmoteManager.IsBusy, "the emote chain did not finish synchronously");
        }

        private static void KillTrash(Creature player, int kills)
        {
            for (var i = 0; i < kills; i++)
                player.QuestManager.ApplyKillStamp(Tally, bootstrapRow: false);
        }

        private static void KillBoss(Creature player)
        {
            player.QuestManager.ApplyKillStamp(MarkedKill, bootstrapRow: false);
            Assert.AreEqual(1, player.QuestManager.GetCurrentSolves(MarkedKill), "The Miscount gave no kill credit");
        }

        private static void ExpireCooldown(Creature player) => player.QuestManager.GetQuest(Complete).LastTimeCompleted -= 72001;
    }
}
