using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Entity;
using ACE.Server.Managers;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The quest stamp milestone ladder: loader validation, the pure totals/next lookups, the high-water rule, the /quests
    /// text, and the shipped content (milestones.json against the Deed-Counter NPC SQL).
    /// </summary>
    [TestClass]
    public class QuestStampMilestonesTests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private const string Gem = "\"gem\": {\"claimQuest\": \"Q1\", \"wcid\": 5}";

        private static string RepoFile(string relative)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, relative.Replace('/', Path.DirectorySeparatorChar));

                if (File.Exists(candidate))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Fail($"Could not find {relative} by walking up from {AppContext.BaseDirectory}.");
            return null;
        }

        private static IReadOnlyList<MilestoneRow> Shipped()
        {
            var rows = QuestStampMilestones.Parse(File.ReadAllText(RepoFile("Content/quest-stamps/milestones.json")), out var errors);
            Assert.IsNotNull(rows, string.Join("; ", errors));
            return rows;
        }

        private static List<string> ParseErrors(string json)
        {
            Assert.IsNull(QuestStampMilestones.Parse(json, out var errors));
            return errors;
        }

        // ---- loader ----

        [TestMethod]
        public void ShippedJson_Loads_AscendingAndSummingToTheDesignTotals()
        {
            var rows = Shipped();

            Assert.AreEqual(60, rows.Count);
            Assert.AreEqual(100u, rows[0].Threshold);
            Assert.AreEqual(5000u, rows[rows.Count - 1].Threshold);
            Assert.AreEqual(5, rows.Count(r => r.Gem != null));
        }

        [TestMethod]
        public void Parse_AcceptsCommentsAndTrailingCommas()
        {
            var rows = QuestStampMilestones.Parse("[ // c\n {\"threshold\": 10, \"effects\": [{\"kind\": \"mule\", \"amount\": 1},], \"label\": \"x\"}, ]", out var errors);

            Assert.IsNotNull(rows, string.Join("; ", errors));
            Assert.AreEqual(1, rows.Count);
        }

        [TestMethod]
        public void Parse_RejectsBrokenFiles()
        {
            StringAssert.Contains(ParseErrors("{")[0], "not valid JSON");
            StringAssert.Contains(ParseErrors("{}")[0], "array");
            StringAssert.Contains(ParseErrors("[{\"threshold\": 0, \"effects\": [{\"kind\":\"mule\",\"amount\":1}], \"label\": \"x\"}]")[0], "threshold");
            StringAssert.Contains(ParseErrors("[{\"threshold\": 5, \"effects\": [{\"kind\":\"mule\",\"amount\":1}]}]")[0], "label");

            var notAscending = ParseErrors("[{\"threshold\": 5, \"effects\": [{\"kind\":\"mule\",\"amount\":1}], \"label\": \"a\"}, {\"threshold\": 5, \"effects\": [{\"kind\":\"mule\",\"amount\":1}], \"label\": \"b\"}]");
            Assert.IsTrue(notAscending.Any(e => e.Contains("strictly ascending")));

            var unknownKind = ParseErrors("[{\"threshold\": 5, \"effects\": [{\"kind\":\"title\",\"amount\":1}], \"label\": \"a\"}]");
            Assert.IsTrue(unknownKind.Any(e => e.Contains("effect kind")));

            var zeroAmount = ParseErrors("[{\"threshold\": 5, \"effects\": [{\"kind\":\"mule\",\"amount\":0}], \"label\": \"a\"}]");
            Assert.IsTrue(zeroAmount.Any(e => e.Contains("positive")));

            var fractionalMule = ParseErrors("[{\"threshold\": 5, \"effects\": [{\"kind\":\"mule\",\"amount\":1.5}], \"label\": \"a\"}]");
            Assert.IsTrue(fractionalMule.Any(e => e.Contains("whole")));

            var empty = ParseErrors("[{\"threshold\": 5, \"effects\": [], \"label\": \"a\"}]");
            Assert.IsTrue(empty.Any(e => e.Contains("at least one")));

            var badGem = ParseErrors("[{\"threshold\": 5, \"effects\": [], \"gem\": {\"claimQuest\": \"\", \"wcid\": 5}, \"label\": \"a\"}]");
            Assert.IsTrue(badGem.Any(e => e.Contains("gem needs")));
        }

        [TestMethod]
        public void Parse_GemOnlyRowIsValid()
        {
            var rows = QuestStampMilestones.Parse("[{\"threshold\": 5, \"effects\": [], " + Gem + ", \"label\": \"a\"}]", out var errors);

            Assert.IsNotNull(rows, string.Join("; ", errors));
            Assert.AreEqual("Q1", rows[0].Gem.ClaimQuest);
            Assert.AreEqual(5u, rows[0].Gem.Wcid);
        }

        // ---- totals and next ----

        [TestMethod]
        public void TotalsAt_MatchesTheLadder()
        {
            var rows = Shipped();

            Assert.AreEqual(new MilestoneTotals(0, 0, 0, 0), QuestStampMilestones.TotalsAt(rows, 0));
            Assert.AreEqual(new MilestoneTotals(0, 0, 0, 0), QuestStampMilestones.TotalsAt(rows, 99));
            Assert.AreEqual(new MilestoneTotals(0, 5, 0, 0), QuestStampMilestones.TotalsAt(rows, 100));
            Assert.AreEqual(new MilestoneTotals(100, 5, 0, 0), QuestStampMilestones.TotalsAt(rows, 200));
            Assert.AreEqual(new MilestoneTotals(300, 30, 0.10, 0.20), QuestStampMilestones.TotalsAt(rows, 1312));
            Assert.AreEqual(new MilestoneTotals(1000, 100, 0.50, 1.00), QuestStampMilestones.TotalsAt(rows, 5000));
            Assert.AreEqual(new MilestoneTotals(1000, 100, 0.50, 1.00), QuestStampMilestones.TotalsAt(rows, 99999));
        }

        [TestMethod]
        public void TotalsAt_UsesTheLiveLadder()
        {
            var prior = QuestStampMilestones.Rows;

            try
            {
                QuestStampMilestones.SetRows(Shipped());
                Assert.AreEqual(300, QuestStampMilestones.TotalsAt(1312).Mule);
                Assert.AreEqual(1400u, QuestStampMilestones.NextAfter(1312).Threshold);
            }
            finally
            {
                QuestStampMilestones.SetRows(prior);
            }
        }

        [TestMethod]
        public void NextAfter_StrictlyAbove_AndNullAtTheTop()
        {
            var rows = Shipped();

            Assert.AreEqual(100u, QuestStampMilestones.NextAfter(rows, 0).Threshold);
            Assert.AreEqual(200u, QuestStampMilestones.NextAfter(rows, 100).Threshold);
            Assert.AreEqual(1400u, QuestStampMilestones.NextAfter(rows, 1312).Threshold);
            Assert.AreEqual(5000u, QuestStampMilestones.NextAfter(rows, 4999).Threshold);
            Assert.IsNull(QuestStampMilestones.NextAfter(rows, 5000));
            Assert.IsNull(QuestStampMilestones.NextAfter(rows, 6000));
        }

        [TestMethod]
        public void CrossedBetween_ReturnsRungsPassed()
        {
            var rows = Shipped();

            CollectionAssert.AreEqual(new[] { 400u, 500u }, QuestStampMilestones.CrossedBetween(rows, 399, 500).Select(r => r.Threshold).ToList());
            Assert.AreEqual(0, QuestStampMilestones.CrossedBetween(rows, 500, 500).Count);
        }

        // ---- high water ----

        [TestMethod]
        public void HighWater_NeverDecreasesWhenTheLiveTotalDrops()
        {
            Assert.AreEqual(1312L, QuestStampMilestones.HighWater(new long[] { 1312 }, 900));
            Assert.AreEqual(1312L, QuestStampMilestones.HighWater(new long[] { 0 }, 1312));
        }

        [TestMethod]
        public void HighWater_TakesTheMaxAcrossCharacters()
        {
            Assert.AreEqual(700L, QuestStampMilestones.HighWater(new long[] { 100, 700, 250 }, 400));
            Assert.AreEqual(0L, QuestStampMilestones.HighWater(new long[] { }, -5));
        }

        // ---- text ----

        private static List<string> Summary(long own, long account, long hw, int claimedCount, bool enabled = true)
        {
            var claimed = new HashSet<string>(Shipped().Where(r => r.Gem != null).Take(claimedCount).Select(r => r.Gem.ClaimQuest));
            return QuestStampMilestones.SummaryLines(Shipped(), enabled, own, account, hw, claimed.Contains);
        }

        [TestMethod]
        public void Summary_1312_OneGemUnclaimed()
        {
            var lines = Summary(1312, 1312, 1312, 4);

            CollectionAssert.AreEqual(new[]
            {
                "Quest stamps: 1,312 on this character, 1,312 on your account.",
                "Received: 4 portal gems (1 waiting at Deed-Counter Watari Jun), 0 reward crates (5 waiting at Deed-Counter Watari Jun), 0 Drift Packs (1 waiting), Mule +300, Market listings +30, Buff duration +10%, Pickup speed cap +0.20.",
                "Next at 1,400 (88 to go): Buff duration +5%.",
                "Full list: /quests ladder",
            }, lines);
        }

        [TestMethod]
        public void Summary_Zero()
        {
            CollectionAssert.AreEqual(new[]
            {
                "Quest stamps: 0 on this character, 0 on your account.",
                "Next at 100 (100 to go): Portal gem: Marketplace, Market listings +5.",
                "Full list: /quests ladder",
            }, Summary(0, 0, 0, 0));
        }

        [TestMethod]
        public void Summary_5000()
        {
            CollectionAssert.AreEqual(new[]
            {
                "Quest stamps: 4,200 on this character, 5,000 on your account.",
                "Received: 5 portal gems, 0 reward crates (20 waiting at Deed-Counter Watari Jun), 0 Drift Packs (5 waiting), Mule +1,000, Market listings +100, Buff duration +50%, Pickup speed cap +1.00.",
                "All milestones reached.",
                "Full list: /quests ladder",
            }, Summary(4200, 5000, 5000, 5));
        }

        [TestMethod]
        public void Summary_KillSwitchOff_CountLineThenTheOffLine()
        {
            CollectionAssert.AreEqual(new[] { "Quest stamps: 1,312 on this character, 1,312 on your account.", "Quest stamp milestones are turned off on this server." },
                Summary(1312, 1312, 1312, 4, enabled: false));
        }

        [TestMethod]
        public void Summary_UsesHighWaterNotLiveTotal()
        {
            var lines = Summary(10, 900, 1312, 5);

            Assert.AreEqual("Quest stamps: 10 on this character, 900 on your account (milestones count your best: 1,312).", lines[0]);
            StringAssert.Contains(lines[1], "Mule +300");
            StringAssert.StartsWith(lines[2], "Next at 1,400 (88 to go)");
        }

        [TestMethod]
        public void LadderLines_MarkReachedByHighWater()
        {
            var entries = string.Join("; ", QuestStampMilestones.LadderLines(Shipped(), 1312)).Split("; ");

            Assert.AreEqual(60, entries.Length);
            Assert.AreEqual("[x] 100 Portal gem: Marketplace, Market listings +5", entries[0]);
            Assert.AreEqual("[x] 1,250 Medium reward crate", entries[14]);
            Assert.AreEqual("[x] 1,300 Market listings +5", entries[15]);
            Assert.AreEqual("[ ] 1,400 Buff duration +5%", entries[16]);
            Assert.AreEqual("[ ] 5,000 Pickup speed cap +0.10, High reward crate, Drift Pack", entries[59]);
        }

        [TestMethod]
        public void CrossingLine_PlainAndGem()
        {
            var rows = Shipped();

            Assert.AreEqual("Quest stamp milestone 400 reached: Buff duration +5%.", QuestStampMilestones.CrossingLine(rows.First(r => r.Threshold == 400)));
            Assert.AreEqual("Quest stamp milestone 100 reached: Portal gem: Marketplace, Market listings +5. Claim it at Deed-Counter Watari Jun.", QuestStampMilestones.CrossingLine(rows[0]));
        }

        [TestMethod]
        public void EveryLabelAndLineFitsInChat()
        {
            var rows = Shipped();

            foreach (var r in rows)
                Assert.IsTrue(QuestStampMilestones.CrossingLine(r).Length < 255, r.Label);

            foreach (var l in Summary(5000, 5000, 5000, 0))
                Assert.IsTrue(l.Length < 255, l);
        }

        [TestMethod]
        public void Enabled_FollowsTheKillSwitch()
        {
            var prior = PropertyManager.GetBool("quest_stamp_milestones_enabled").Item;

            try
            {
                PropertyManager.ModifyBool("quest_stamp_milestones_enabled", false);
                Assert.IsFalse(QuestStampMilestones.Enabled);
                PropertyManager.ModifyBool("quest_stamp_milestones_enabled", true);
                Assert.IsTrue(QuestStampMilestones.Enabled);
            }
            finally
            {
                PropertyManager.ModifyBool("quest_stamp_milestones_enabled", prior);
            }
        }

        // ---- empty ladder ----

        [TestMethod]
        public void Parse_RejectsAnEmptyLadder()
        {
            Assert.IsTrue(ParseErrors("[]").Any(e => e.Contains("no rows")));
        }

        [TestMethod]
        public void NoLadder_QuestsAndLadderSayUnavailable()
        {
            var none = new List<MilestoneRow>();

            CollectionAssert.AreEqual(new[] { "Quest stamps: 5 on this character, 5 on your account.", QuestStampMilestones.UnavailableLine },
                QuestStampMilestones.CommandLines(none, true, null, 5, 5, 5, _ => false));
            CollectionAssert.AreEqual(new[] { QuestStampMilestones.UnavailableLine },
                QuestStampMilestones.CommandLines(none, true, "ladder", 5, 5, 5, _ => false));
        }

        // ---- /quests handler output ----

        [TestMethod]
        public void CommandLines_Ladder_AndDefault_AndKillSwitch()
        {
            var rows = Shipped();
            Func<string, bool> none = _ => false;

            var ladder = QuestStampMilestones.CommandLines(rows, true, "LADDER", 1, 1312, 1312, none);
            Assert.IsTrue(ladder.Count >= 1 && ladder.Count <= 12, "60 rungs pack into a few lines");
            StringAssert.StartsWith(ladder[0], "[x] 100 Portal gem: Marketplace, Market listings +5; [x] 200 ");

            Assert.AreEqual(4, QuestStampMilestones.CommandLines(rows, true, null, 1, 1312, 1312, none).Count);
            Assert.AreEqual(4, QuestStampMilestones.CommandLines(rows, true, "bogus", 1, 1312, 1312, none).Count);

            // kill switch off: "ladder" is the count line and the off line
            Assert.AreEqual(2, QuestStampMilestones.CommandLines(rows, false, "ladder", 1, 1312, 1312, none).Count);
        }

        // ---- waiting gems use the live total (the NPC's gate) ----

        [TestMethod]
        public void Summary_WaitingGemNeedsTheLiveTotal()
        {
            // high-water 1000 but live 900 (a character was deleted): 5 gems reached by mark, only 3 claimable now
            var claimed = new HashSet<string> { "QuestStampTier1" };
            var lines = QuestStampMilestones.SummaryLines(Shipped(), true, 10, 900, 1000, claimed.Contains);

            StringAssert.Contains(lines[1], "1 portal gem (3 waiting at Deed-Counter Watari Jun)");
            StringAssert.Contains(lines[1], "Mule +200");
        }

        // ---- PlanRaise ----

        private static IReadOnlyList<long> L(params long[] v) => v;

        [TestMethod]
        public void PlanRaise_LoginIsSilentButWritesTheMark()
        {
            var plan = QuestStampMilestones.PlanRaise(Shipped(), L(0), 0, 1312, true, silent: true);

            Assert.AreEqual(1312L, plan.NewStored);
            Assert.AreEqual(0, plan.Crossed.Count);
            Assert.IsFalse(plan.SendChat);
            Assert.IsTrue(plan.Refreshed);
        }

        [TestMethod]
        public void PlanRaise_IncrementAnnouncesEachCrossedRowOnce()
        {
            var plan = QuestStampMilestones.PlanRaise(Shipped(), L(99), 99, 100, true, silent: false);

            CollectionAssert.AreEqual(new[] { 100u }, plan.Crossed.Select(r => r.Threshold).ToList());
            Assert.IsTrue(plan.SendChat);
            Assert.IsFalse(plan.Refreshed);
            Assert.AreEqual(100L, plan.NewStored);

            // the next stamp crosses nothing, and a second character holding 100 does not refire it
            Assert.AreEqual(0, QuestStampMilestones.PlanRaise(Shipped(), L(100), 100, 101, true, false).Crossed.Count);
            Assert.AreEqual(0, QuestStampMilestones.PlanRaise(Shipped(), L(0, 100), 0, 100, true, false).Crossed.Count);
        }

        [TestMethod]
        public void PlanRaise_KillSwitchOff_NoChatButHookRowsStillReturned()
        {
            var plan = QuestStampMilestones.PlanRaise(Shipped(), L(399), 399, 400, false, silent: false);

            Assert.IsFalse(plan.SendChat);
            CollectionAssert.AreEqual(new[] { 400u }, plan.Crossed.Select(r => r.Threshold).ToList());
            Assert.AreEqual(400L, plan.NewStored);
        }

        [TestMethod]
        public void PlanRaise_MidSessionEnable_SilentThenNoBurst()
        {
            // stale stored 0, live 600: the enable pass is silent and writes 600
            var enable = QuestStampMilestones.PlanRaise(Shipped(), L(0), 0, 600, true, silent: true);
            Assert.AreEqual(600L, enable.NewStored);
            Assert.AreEqual(0, enable.Crossed.Count);

            // the next increment, against the written mark, crosses nothing
            Assert.AreEqual(0, QuestStampMilestones.PlanRaise(Shipped(), L(600), 600, 601, true, false).Crossed.Count);
        }

        [TestMethod]
        public void PlanRaise_NeverLowersTheMark()
        {
            var plan = QuestStampMilestones.PlanRaise(Shipped(), L(1312), 1312, 900, true, silent: false);

            Assert.AreEqual(1312L, plan.NewStored);
            Assert.AreEqual(0, plan.Crossed.Count);
        }

        [TestMethod]
        public void DeletedHighestCharacter_SurvivorStillReportsTheMark()
        {
            // A (deleted or pending) stored 1000, B stored 0 and has a live total of 0: while A is readable the mark counts ...
            var plan = QuestStampMilestones.PlanRaise(Shipped(), L(1000, 0), 0, 0, true, silent: true);
            Assert.AreEqual(1000L, plan.NewStored);

            // ... and at deletion the mark is copied onto survivors, so after A is purged B alone still says 1000
            var carry = QuestStampMilestones.CarryOver(new List<(uint, long)> { (1, 1000), (2, 0), (3, 1000) }, deletedGuid: 1, floor: 0);
            CollectionAssert.AreEqual(new List<(uint, long)> { (2, 1000) }, carry);

            // a character whose 9031 was never recorded still carries its stamps: the live distinct-stamp floor (1000) lifts the mark
            var floored = QuestStampMilestones.CarryOver(new List<(uint, long)> { (1, 0), (2, 0) }, deletedGuid: 1, floor: 1000);
            CollectionAssert.AreEqual(new List<(uint, long)> { (2, 1000) }, floored);
        }

        // ---- shipped content: the NPC SQL against the JSON ----

        [TestMethod]
        public void DeedCounterSql_GemGatesMatchTheJsonGemRows()
        {
            var sql = File.ReadAllText(RepoFile("Content/sql/weenies/1000310 Deed-Counter Watari Jun.sql"));
            var gems = Shipped().Where(r => r.Gem != null).ToList();

            // the InqInt64Stat rows on stat 9019: their min_64 values, in file order
            var gates = Regex.Matches(sql, @"114 /\* InqInt64Stat \*/, 0, 1, NULL, '(QuestStampTier\d)@count', NULL, NULL, NULL, (\d+), NULL, NULL, NULL, 9019 ")
                .Select(m => (Quest: m.Groups[1].Value, Min: uint.Parse(m.Groups[2].Value)))
                .ToList();

            Assert.AreEqual(gems.Count, gates.Count, "one InqInt64Stat 9019 gate per gem row");

            foreach (var g in gems)
                Assert.IsTrue(gates.Contains((g.Gem.ClaimQuest, g.Threshold)), $"{g.Gem.ClaimQuest} gate {g.Threshold}");

            // each claim quest is stamped and each gem wcid is the Give in the same unit
            foreach (var g in gems)
            {
                StringAssert.Contains(sql, $"'{g.Gem.ClaimQuest}'");
                Assert.IsTrue(Regex.IsMatch(sql, $@"\b{g.Gem.Wcid}, 1, 0 /\* Undef \*/"), $"Give of wcid {g.Gem.Wcid}");
            }

            // thresholds written into the Tell text are hand-typed: every "N deeds" number must be a gem threshold
            var tellNumbers = Regex.Matches(sql, @"'[^']*?(\d+) deeds[^']*'").Select(m => uint.Parse(m.Groups[1].Value)).Distinct().ToList();
            var gemThresholds = gems.Select(g => g.Threshold).ToList();

            Assert.IsTrue(tellNumbers.Count > 0);
            CollectionAssert.IsSubsetOf(tellNumbers, gemThresholds);
        }
    }
}
