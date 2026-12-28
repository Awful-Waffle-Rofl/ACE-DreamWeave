using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>The /quests chat lines (retail and web share the command): counts, Received, Next, the packed ladder, the kill switch.</summary>
    [TestClass]
    public class QuestStampsChatTests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private static IReadOnlyList<MilestoneRow> Ladder() => QuestStampMilestones.Parse(PooledLootSourceText.ReadRaw("Content/quest-stamps/milestones.json"), out _);

        private static List<string> Lines(string arg, long own, long account, long hw, bool enabled = true, params string[] claimed)
            => QuestStampMilestones.CommandLines(Ladder(), enabled, arg, own, account, hw, new HashSet<string>(claimed).Contains);

        private static void AssertAllShort(IEnumerable<string> lines)
        {
            foreach (var l in lines)
                Assert.IsTrue(l.Length < 255, $"{l.Length} chars: {l}");
        }

        [TestMethod]
        public void ZeroStamps_CountsThenNext_NothingReceived()
        {
            CollectionAssert.AreEqual(new[]
            {
                "Quest stamps: 0 on this character, 0 on your account.",
                "Next at 100 (100 to go): Portal gem: Marketplace, Market listings +5.",
                "Full list: /quests ladder",
            }, Lines(null, 0, 0, 0));
        }

        [TestMethod]
        public void MidLadder_ReceivedNamesGemsWaiting_AndTheBestMarkWhenItDiffers()
        {
            // 5 gems reached by the mark of 1312, 3 claimed; the live total 900 only reaches 4 gems, so 1 waiting
            var lines = Lines(null, 20, 900, 1312, true, "QuestStampTier1", "QuestStampTier2", "QuestStampTier3");

            CollectionAssert.AreEqual(new[]
            {
                "Quest stamps: 20 on this character, 900 on your account (milestones count your best: 1,312).",
                "Received: 3 portal gems (1 waiting at Deed-Counter Watari Jun), 0 reward crates (5 waiting at Deed-Counter Watari Jun), 0 Drift Packs (1 waiting), Mule +300, Market listings +30, Buff duration +10%, Pickup speed cap +0.20.",
                "Next at 1,400 (88 to go): Buff duration +5%.",
                "Full list: /quests ladder",
            }, lines);
            AssertAllShort(lines);
        }

        [TestMethod]
        public void NoParenthesis_WhenTheMarkEqualsTheAccountTotal()
        {
            Assert.AreEqual("Quest stamps: 5 on this character, 700 on your account.", Lines(null, 5, 700, 700)[0]);
        }

        [TestMethod]
        public void ZeroTerms_AreOmitted_AndSoIsTheWaitingClause()
        {
            // 450: gems 100, 250 reached and claimed, mule +100 (200), market +10 (100, 300), buff +5% (400); no pickup yet
            var lines = Lines(null, 3, 450, 450, true, "QuestStampTier1", "QuestStampTier2");

            Assert.AreEqual("Received: 2 portal gems, 0 reward crates (1 waiting at Deed-Counter Watari Jun), Mule +100, Market listings +10, Buff duration +5%.", lines[1]);
            Assert.AreEqual("Next at 500 (50 to go): Portal gem: Drift, Pickup speed cap +0.10, Low reward crate.", lines[2]);
        }

        [TestMethod]
        public void OnlyPlainEffects_NoGemTerm()
        {
            var ladder = new List<MilestoneRow> { new MilestoneRow(10, new[] { new MilestoneEffect("market", 5) }, null, "Market listings +5") };
            var lines = QuestStampMilestones.SummaryLines(ladder, true, 10, 10, 10, _ => false);

            Assert.AreEqual("Received: Market listings +5.", lines[1]);
            Assert.AreEqual("All milestones reached.", lines[2]);
        }

        [TestMethod]
        public void AllReached_SaysSo_AndWaitingGemsStillShow()
        {
            var lines = Lines(null, 4200, 5000, 5000, true, "QuestStampTier1", "QuestStampTier2", "QuestStampTier3", "QuestStampTier4");

            Assert.AreEqual("Received: 4 portal gems (1 waiting at Deed-Counter Watari Jun), 0 reward crates (20 waiting at Deed-Counter Watari Jun), 0 Drift Packs (5 waiting), Mule +1,000, Market listings +100, Buff duration +50%, Pickup speed cap +1.00.", lines[1]);
            Assert.AreEqual("All milestones reached.", lines[2]);
            AssertAllShort(lines);
        }

        [TestMethod]
        public void ASingleGem_IsSingular()
        {
            Assert.AreEqual("Received: 1 portal gem, Market listings +5.", Lines(null, 100, 100, 100, true, "QuestStampTier1")[1]);
            Assert.AreEqual("Received: 0 portal gems (1 waiting at Deed-Counter Watari Jun), Market listings +5.", Lines(null, 100, 100, 100)[1]);
        }

        [TestMethod]
        public void KillSwitchOff_SaysSo_InPlaceOfReceivedAndNext()
        {
            CollectionAssert.AreEqual(new[]
            {
                "Quest stamps: 1,312 on this character, 1,312 on your account.",
                "Quest stamp milestones are turned off on this server.",
            }, Lines(null, 1312, 1312, 1312, false));

            CollectionAssert.AreEqual(Lines(null, 1312, 1312, 1312, false), Lines("ladder", 1312, 1312, 1312, false));
        }

        [TestMethod]
        public void Ladder_ListsEveryRung_PackedIntoFewLines_EachUnder255()
        {
            var lines = Lines("ladder", 0, 1312, 1312);
            AssertAllShort(lines);

            var entries = string.Join("; ", lines).Split("; ");
            Assert.AreEqual(60, entries.Length);
            Assert.AreEqual("[x] 100 Portal gem: Marketplace, Market listings +5", entries[0]);
            Assert.AreEqual("[x] 1,300 Market listings +5", entries[15]);
            Assert.AreEqual("[ ] 1,400 Buff duration +5%", entries[16]);
            Assert.AreEqual(entries.Length, entries.Distinct().Count());

            // as few lines as possible: the first entry of line n+1 would not have fitted on line n
            for (var i = 0; i + 1 < lines.Count; i++)
            {
                var next = lines[i + 1].Split("; ")[0];
                Assert.IsTrue(lines[i].Length + 2 + next.Length > QuestStampMilestones.MaxChatLineLength, $"line {i} had room for '{next}'");
            }

            Assert.IsTrue(lines.Count < 60);
        }

        [TestMethod]
        public void Ladder_LongLabelsNeverBreakTheLimit()
        {
            var rows = Enumerable.Range(1, 60).Select(i => new MilestoneRow((uint)i, new[] { new MilestoneEffect("mule", 1) }, null, new string('x', 120))).ToList();
            AssertAllShort(QuestStampMilestones.LadderLines(rows, 30));

            var huge = new List<MilestoneRow> { new MilestoneRow(1, new[] { new MilestoneEffect("mule", 1) }, null, new string('y', 400)) };
            AssertAllShort(QuestStampMilestones.LadderLines(huge, 0));
        }

        [TestMethod]
        public void NoLadder_SaysUnavailable()
        {
            var none = new List<MilestoneRow>();
            CollectionAssert.AreEqual(new[] { QuestStampMilestones.UnavailableLine }, QuestStampMilestones.CommandLines(none, true, "ladder", 5, 5, 5, _ => false));
        }

        [TestMethod]
        public void TheCommand_KeepsItsClassificationRow()
        {
            var tsv = PooledLootSourceText.ReadRaw("Source/ACE.Server/command-classification.tsv");
            Assert.IsTrue(tsv.Replace("\r\n", "\n").Split('\n').Any(l => l.StartsWith("quests\tACE.Server.Command.Handlers.PlayerCommands.HandleQuestStamps\t", StringComparison.Ordinal)));
        }
    }
}
