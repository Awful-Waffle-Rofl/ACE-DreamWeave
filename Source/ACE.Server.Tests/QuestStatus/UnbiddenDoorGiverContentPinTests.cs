using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.QuestStatus;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.EmoteSqlParser;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>
    /// Pins the shipped Edda Coleward (1000080) and Nadir ibn Hakam (1000130) weenie SQL: the files are PARSED
    /// (no hand-built mirror) and the parsed emotes run through QuestStatusEvaluator. The Use set asks
    /// InqQuestSolves on '&lt;Town&gt;UnbiddenDoorOffered@1' first, then InqQuest on the 20 hour timer
    /// '&lt;Town&gt;UnbiddenDoor' (picking up the token stamps the timer, so the order matters), and the token Give
    /// set erases the Offered flag. Characters holding the LEGACY '&lt;Town&gt;UnbiddenDoorAccepted' row are not stuck,
    /// because nothing reads that quest any more.
    /// </summary>
    [TestClass]
    public class UnbiddenDoorGiverContentPinTests
    {
        private sealed class Giver
        {
            public string Town;
            public string File;
            public uint Token;
        }

        private static readonly Giver[] Givers =
        {
            new Giver { Town = "Holtburg", File = "1000080 Edda Coleward.sql", Token = 1000084 },
            new Giver { Town = "Yaraq", File = "1000130 Nadir ibn Hakam.sql", Token = 1000137 },
        };

        private static string ContentDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "Content");

                if (Directory.Exists(Path.Combine(candidate, "sql", "weenies")))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Fail("Could not find Content/sql/weenies by walking up from " + AppContext.BaseDirectory);
            return null;
        }

        private static List<EmoteSet> Parse(Giver g) => ParseEmoteSets(Path.Combine(ContentDir(), "sql", "weenies", g.File));

        private static EmoteSet Find(List<EmoteSet> sets, EmoteCategory category, string quest, uint? wcid = null)
        {
            var hits = sets.Where(s => s.Category == (int)category && s.Quest == quest && s.WeenieClassId == wcid).ToList();
            Assert.AreEqual(1, hits.Count, $"exactly one {category} set keyed '{quest}' (wcid {wcid})");
            return hits[0];
        }

        private static EmoteAction Only(EmoteSet set, EmoteType type)
        {
            var hits = set.Actions.Where(a => a.Type == (int)type).ToList();
            Assert.AreEqual(1, hits.Count, $"exactly one {type} in the set");
            return hits[0];
        }

        private static List<PropertiesEmote> ToEmotes(List<EmoteSet> sets)
        {
            return sets.Select(s =>
            {
                var emote = new PropertiesEmote { Category = (EmoteCategory)s.Category, Quest = s.Quest, WeenieClassId = s.WeenieClassId, Probability = s.Probability };

                foreach (var a in s.Actions)
                {
                    emote.PropertiesEmoteAction.Add(new PropertiesEmoteAction
                    {
                        Type = (uint)a.Type,
                        Message = a.Message,
                        WeenieClassId = a.WeenieClassId,
                        Min = a.Min,
                        Max = a.Max,
                    });
                }

                return emote;
            }).ToList();
        }

        private static string QuestFile(string quest) => Path.Combine(ContentDir(), "sql", "quests", quest + ".sql");

        /// <summary>The 20 hour door timer's cooldown in seconds, read from the shipped quest SQL.</summary>
        private static long Cooldown(Giver g)
        {
            var minDelta = ReadQuestMinDelta(QuestFile(g.Town + "UnbiddenDoor"), g.Town + "UnbiddenDoor");
            Assert.IsNotNull(minDelta, g.Town + "UnbiddenDoor.sql must hold the timer row");
            return minDelta.Value;
        }

        // The Offered row and the door timer come from the shipped quest files, not hard-coded values.
        private static FakeQuestFacts Facts(Giver g)
        {
            var offeredName = g.Town + "UnbiddenDoorOffered";
            var offeredDelta = ReadQuestMinDelta(QuestFile(offeredName), offeredName);
            var offeredSolves = ReadQuestMaxSolves(QuestFile(offeredName), offeredName);
            Assert.IsNotNull(offeredDelta, offeredName + ".sql must hold the Offered row");
            Assert.IsNotNull(offeredSolves, offeredName + ".sql must hold the Offered row");

            return new FakeQuestFacts()
                .WorldQuest(g.Town + "UnbiddenDoor", minDelta: (uint)Cooldown(g))
                .WorldQuest(offeredName, minDelta: (uint)offeredDelta.Value, maxSolves: offeredSolves.Value)
                .WorldQuest(g.Town + "UnbiddenDoorAccepted");
        }

        [TestMethod]
        public void QuestUnits_OfferedIsFlagWithNoCooldownOrCap_AndTimerIsTwentyHours()
        {
            foreach (var g in Givers)
            {
                var offered = g.Town + "UnbiddenDoorOffered";
                Assert.AreEqual(0, ReadQuestMinDelta(QuestFile(offered), offered), offered + " min_Delta (a flag, no cooldown)");
                Assert.AreEqual(-1, ReadQuestMaxSolves(QuestFile(offered), offered), offered + " max_Solves (unlimited)");
                Assert.AreEqual(72000L, Cooldown(g), g.Town + "UnbiddenDoor min_Delta is 20 hours");
            }
        }

        [TestMethod]
        public void EverySet_HasProbabilityOne()
        {
            foreach (var g in Givers)
            {
                var sets = Parse(g);
                Assert.IsTrue(sets.Count > 0, g.File);
                foreach (var s in sets)
                    Assert.AreEqual(1f, s.Probability, $"{g.File}: a {(EmoteCategory)s.Category} set (quest '{s.Quest}') must have probability 1, or the branch can silently not fire");
            }
        }

        [TestMethod]
        public void UseTree_KeysSetsAndRangesAreExact_AndGiveErasesOffered()
        {
            foreach (var g in Givers)
            {
                var sets = Parse(g);
                var timer = g.Town + "UnbiddenDoor";
                var offered = g.Town + "UnbiddenDoorOffered";

                var use = Find(sets, EmoteCategory.Use, null);
                var solves = Only(use, EmoteType.InqQuestSolves);
                Assert.AreEqual(offered + "@1", solves.Message, g.File);
                Assert.AreEqual(1, solves.Min, g.File);
                Assert.AreEqual(2147483647, solves.Max, g.File);

                Find(sets, EmoteCategory.QuestSuccess, offered + "@1");
                var offeredFailure = Find(sets, EmoteCategory.QuestFailure, offered + "@1");
                Assert.AreEqual(timer, Only(offeredFailure, EmoteType.InqQuest).Message, g.File);

                Find(sets, EmoteCategory.QuestSuccess, timer);
                var timerFailure = Find(sets, EmoteCategory.QuestFailure, timer);
                Assert.AreEqual(offered, Only(timerFailure, EmoteType.StampQuest).Message, g.File);

                var give = Find(sets, EmoteCategory.Give, null, g.Token);
                Assert.AreEqual(offered, Only(give, EmoteType.EraseQuest).Message, g.File + ": the token hand-in must erase Offered");

                Assert.IsFalse(sets.SelectMany(s => s.Actions).Any(a => a.Message != null && a.Message.Contains("UnbiddenDoorAccepted")), g.File + ": the legacy Accepted quest is not read or written");
            }
        }

        [TestMethod]
        public void Fresh_IsAvailable()
        {
            foreach (var g in Givers)
                Assert.AreEqual(QuestMarker.Available, QuestStatusEvaluator.Evaluate(ToEmotes(Parse(g)), Facts(g), null).Status, g.File);
        }

        [TestMethod]
        public void OfferedHeld_NoToken_IsInProgress()
        {
            foreach (var g in Givers)
            {
                var facts = Facts(g).Row(g.Town + "UnbiddenDoorOffered", 1);

                Assert.AreEqual(QuestMarker.InProgress, QuestStatusEvaluator.Evaluate(ToEmotes(Parse(g)), facts, null).Status, g.File);
            }
        }

        [TestMethod]
        public void TokenHeld_IsTurnIn()
        {
            foreach (var g in Givers)
            {
                var facts = Facts(g);
                facts.AddToPack(g.Token, 1);

                Assert.AreEqual(QuestMarker.TurnIn, QuestStatusEvaluator.Evaluate(ToEmotes(Parse(g)), facts, null).Status, g.File + " fresh");

                facts.Row(g.Town + "UnbiddenDoorOffered", 1);
                Assert.AreEqual(QuestMarker.TurnIn, QuestStatusEvaluator.Evaluate(ToEmotes(Parse(g)), facts, null).Status, g.File + " offered");
            }
        }

        [TestMethod]
        public void AfterPayout_TimerOnCooldown_IsInProgress_AndFlipsToAvailable()
        {
            foreach (var g in Givers)
            {
                var facts = Facts(g);
                facts.Row(g.Town + "UnbiddenDoor", 1, lastCompleted: facts.NowUnix - 1000);

                var result = QuestStatusEvaluator.Evaluate(ToEmotes(Parse(g)), facts, null);

                Assert.AreEqual(QuestMarker.InProgress, result.Status, g.File);
                Assert.AreEqual(facts.NowUnix - 1000 + Cooldown(g), result.FlipAtUnix, g.File);
                Assert.AreEqual(QuestMarker.Available, result.FlipStatus, g.File);
            }
        }

        [TestMethod]
        public void TimerExpired_OfferedNotHeld_IsAvailable_WithNoFlip()
        {
            foreach (var g in Givers)
            {
                var facts = Facts(g);
                facts.Row(g.Town + "UnbiddenDoor", 1, lastCompleted: facts.NowUnix - Cooldown(g));

                var result = QuestStatusEvaluator.Evaluate(ToEmotes(Parse(g)), facts, null);

                Assert.AreEqual(QuestMarker.Available, result.Status, g.File);
                Assert.IsNull(result.FlipAtUnix, g.File);
            }
        }

        [TestMethod]
        public void OfferedHeld_TimerOnCooldown_IsInProgress_WithNoFlip()
        {
            // The token was picked up (which stamps the timer) and then dropped or sold.
            foreach (var g in Givers)
            {
                var facts = Facts(g).Row(g.Town + "UnbiddenDoorOffered", 1);
                facts.Row(g.Town + "UnbiddenDoor", 1, lastCompleted: facts.NowUnix - 1000);

                var result = QuestStatusEvaluator.Evaluate(ToEmotes(Parse(g)), facts, null);

                Assert.AreEqual(QuestMarker.InProgress, result.Status, g.File);
                Assert.IsNull(result.FlipAtUnix, g.File + ": Offered is held, so the expiry changes nothing");
                Assert.IsNull(result.FlipStatus, g.File);
            }
        }

        [TestMethod]
        public void LegacyAcceptedRow_TimerExpired_IsAvailable()
        {
            // Characters who talked to the NPC before the rename hold <Town>UnbiddenDoorAccepted; it must not matter.
            foreach (var g in Givers)
            {
                var facts = Facts(g).Row(g.Town + "UnbiddenDoorAccepted", 3);
                facts.Row(g.Town + "UnbiddenDoor", 1, lastCompleted: facts.NowUnix - Cooldown(g));

                Assert.AreEqual(QuestMarker.Available, QuestStatusEvaluator.Evaluate(ToEmotes(Parse(g)), facts, null).Status, g.File);

                Assert.AreEqual(QuestMarker.Available, QuestStatusEvaluator.Evaluate(ToEmotes(Parse(g)), Facts(g).Row(g.Town + "UnbiddenDoorAccepted", 3), null).Status, g.File + " (no timer row)");
            }
        }
    }
}
