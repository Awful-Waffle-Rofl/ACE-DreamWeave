using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;

namespace ACE.Server.Tests
{
    /// <summary>The crate and pack columns of the quest stamp ladder: parse rules, claim keys, text and the wire flags. Synthetic ladders only.</summary>
    [TestClass]
    public class QuestStampRewardLadderTests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private const string Effect = "\"effects\": [{\"kind\": \"mule\", \"amount\": 100}]";
        private const string Crate = "\"crate\": {\"tier\": \"medium\", \"profile\": \"stamp_crate_medium\", \"wcid\": 1000317}";

        private static IReadOnlyList<MilestoneRow> Parse(string rows, out List<string> errors) => QuestStampMilestones.Parse("[" + rows + "]", out errors);

        // ---- parse

        [TestMethod]
        public void Parse_AcceptsACrateOnlyRow_WithAnEmptyOrMissingLabel()
        {
            var rows = Parse("{\"threshold\": 250, \"label\": \"\", " + Crate + "}, {\"threshold\": 500, \"pack\": {\"wcid\": 1000319}}", out var errors);

            Assert.IsNotNull(rows, string.Join("; ", errors));
            Assert.AreEqual(new MilestoneCrate("medium", "stamp_crate_medium", 1000317), rows[0].Crate);
            Assert.AreEqual("", rows[0].Label);
            Assert.AreEqual(new MilestonePack(1000319), rows[1].Pack);
            Assert.IsNull(rows[1].Crate);
        }

        [TestMethod]
        [DataRow("{\"tier\": \"huge\", \"profile\": \"p\", \"wcid\": 5}")]
        [DataRow("{\"tier\": \"low\", \"profile\": \"\", \"wcid\": 5}")]
        [DataRow("{\"tier\": \"low\", \"profile\": \"  \", \"wcid\": 5}")]
        [DataRow("{\"tier\": \"low\", \"wcid\": 5}")]
        [DataRow("{\"tier\": \"low\", \"profile\": \"p\", \"wcid\": 0}")]
        [DataRow("{\"tier\": \"low\", \"profile\": \"p\"}")]
        [DataRow("{\"profile\": \"p\", \"wcid\": 5}")]
        [DataRow("\"low\"")]
        public void Parse_RejectsTheWholeFile_OnABadCrate(string crate)
        {
            var rows = Parse("{\"threshold\": 100, " + Effect + ", \"label\": \"A\"}, {\"threshold\": 250, \"crate\": " + crate + "}", out var errors);

            Assert.IsNull(rows);
            Assert.IsTrue(errors.Any(e => e.Contains("crate")), string.Join("; ", errors));
        }

        [TestMethod]
        public void Parse_RejectsABadPack_AndARowThatGrantsNothing()
        {
            Assert.IsNull(Parse("{\"threshold\": 100, \"pack\": {\"wcid\": 0}}", out _));
            Assert.IsNull(Parse("{\"threshold\": 100, \"pack\": {}}", out _));
            Assert.IsNull(Parse("{\"threshold\": 100, \"label\": \"x\"}", out _));
            Assert.IsNull(Parse("{\"threshold\": 100, \"label\": \"x\", \"crate\": null, \"pack\": null}", out _));
        }

        [TestMethod]
        public void Parse_RequiresALabel_WhenTheRowHasEffectsOrAGem()
        {
            Assert.IsNull(Parse("{\"threshold\": 100, \"label\": \"\", " + Effect + "}", out var errors));
            Assert.IsTrue(errors.Any(e => e.Contains("label")));
            Assert.IsNull(Parse("{\"threshold\": 100, " + Effect + "}", out _));
            Assert.IsNull(Parse("{\"threshold\": 100, \"gem\": {\"claimQuest\": \"Q\", \"wcid\": 5}}", out _));
            Assert.IsNull(Parse("{\"threshold\": 100, \"label\": 7, " + Crate + "}", out _));

            // an effect row that also carries a crate still needs its label
            Assert.IsNull(Parse("{\"threshold\": 100, " + Effect + ", " + Crate + "}", out _));
            Assert.IsNotNull(Parse("{\"threshold\": 100, \"label\": \"Mule +100\", " + Effect + ", " + Crate + "}", out _));
        }

        [TestMethod]
        public void Parse_AcceptsEveryTier()
        {
            foreach (var tier in new[] { "low", "medium", "high" })
                Assert.IsNotNull(Parse("{\"threshold\": 1, \"crate\": {\"tier\": \"" + tier + "\", \"profile\": \"p\", \"wcid\": 1}}", out var errors), string.Join("; ", errors));
        }

        // ---- keys

        [TestMethod]
        public void RewardKeys_AreBuiltOnlyHere()
        {
            Assert.AreEqual("QuestStampCrate250", QuestStampRewardKeys.Crate(250));
            Assert.AreEqual("QuestStampPack5000", QuestStampRewardKeys.Pack(5000));
            // "QuestStampCrate" is 15 characters and a uint has at most 10 digits: 25 at most, far under the 64-character ledger column
            Assert.IsTrue(QuestStampRewardKeys.Crate(uint.MaxValue).Length <= 25);
            Assert.IsTrue(QuestStampRewardKeys.Pack(uint.MaxValue).Length <= 25);
            Assert.IsTrue(QuestStamps.ExcludedPrefixes.Any(p => QuestStampRewardKeys.Crate(250).StartsWith(p, StringComparison.Ordinal)),
                "the ledger keys must stay inside an excluded stamp prefix");
        }

        // ---- text

        private static MilestoneRow Row(uint t, string label, MilestoneCrate crate = null, MilestonePack pack = null, MilestoneGem gem = null, double mule = 0)
            => new MilestoneRow(t, mule > 0 ? new[] { new MilestoneEffect(QuestStampMilestones.KindMule, mule) } : Array.Empty<MilestoneEffect>(), gem, label, crate, pack);

        private static MilestoneCrate C(string tier) => new MilestoneCrate(tier, "p", 1);

        private static readonly IReadOnlyList<MilestoneRow> Ladder = new[]
        {
            Row(250, "", C("low")),
            Row(500, "", C("high")),
            Row(1000, "Mule capacity +100", C("medium"), new MilestonePack(9), mule: 100),
            Row(1250, "", pack: new MilestonePack(9)),
            Row(1500, "Portal gem: X", gem: new MilestoneGem("Q", 5)),
        };

        [TestMethod]
        public void DisplayLabel_JoinsLabelAndGeneratedParts()
        {
            Assert.AreEqual("Low reward crate", QuestStampMilestones.DisplayLabel(Ladder[0]));
            Assert.AreEqual("High reward crate", QuestStampMilestones.DisplayLabel(Ladder[1]));
            Assert.AreEqual("Mule capacity +100, Medium reward crate, Drift Pack", QuestStampMilestones.DisplayLabel(Ladder[2]));
            Assert.AreEqual("Drift Pack", QuestStampMilestones.DisplayLabel(Ladder[3]));
            Assert.AreEqual("Portal gem: X", QuestStampMilestones.DisplayLabel(Ladder[4]));
        }

        [TestMethod]
        public void CrossingLine_NamesTheCrateAndWhereToClaimIt()
        {
            Assert.AreEqual("Quest stamp milestone 250 reached: Low reward crate. Claim it at Deed-Counter Watari Jun.", QuestStampMilestones.CrossingLine(Ladder[0]));
            Assert.AreEqual("Quest stamp milestone 1,250 reached: Drift Pack. Claim it at Deed-Counter Watari Jun.", QuestStampMilestones.CrossingLine(Ladder[3]));
            Assert.AreEqual("Quest stamp milestone 1,500 reached: Portal gem: X. Claim it at Deed-Counter Watari Jun.", QuestStampMilestones.CrossingLine(Ladder[4]));
            Assert.AreEqual("Quest stamp milestone 100 reached: Mule +100.", QuestStampMilestones.CrossingLine(Row(100, "Mule +100", mule: 100)));
        }

        [TestMethod]
        public void CrossingLine_ClaimsClosed_DropsTheClaimClause_ForACrateOrPackOnlyRung_ButNotForAGem()
        {
            // crate-only, pack-only and crate+pack+effect rungs: no pointer to the Deed-Counter while the claim is closed
            Assert.AreEqual("Quest stamp milestone 250 reached: Low reward crate.", QuestStampMilestones.CrossingLine(Ladder[0], claimsOpen: false));
            Assert.AreEqual("Quest stamp milestone 1,250 reached: Drift Pack.", QuestStampMilestones.CrossingLine(Ladder[3], claimsOpen: false));
            Assert.AreEqual("Quest stamp milestone 1,000 reached: Mule capacity +100, Medium reward crate, Drift Pack.", QuestStampMilestones.CrossingLine(Ladder[2], claimsOpen: false));

            // a gem is a different NPC path and keeps its clause
            Assert.AreEqual("Quest stamp milestone 1,500 reached: Portal gem: X. Claim it at Deed-Counter Watari Jun.", QuestStampMilestones.CrossingLine(Ladder[4], claimsOpen: false));

            // open (control) and the default are unchanged
            Assert.AreEqual("Quest stamp milestone 250 reached: Low reward crate. Claim it at Deed-Counter Watari Jun.", QuestStampMilestones.CrossingLine(Ladder[0], claimsOpen: true));
            Assert.AreEqual(QuestStampMilestones.CrossingLine(Ladder[0], claimsOpen: true), QuestStampMilestones.CrossingLine(Ladder[0]));
        }

        [TestMethod]
        public void LadderLines_UseTheDisplayLabel()
        {
            var lines = QuestStampMilestones.LadderLines(Ladder, 600);

            Assert.AreEqual(1, lines.Count);
            Assert.AreEqual("[x] 250 Low reward crate; [x] 500 High reward crate; [ ] 1,000 Mule capacity +100, Medium reward crate, Drift Pack; [ ] 1,250 Drift Pack; [ ] 1,500 Portal gem: X", lines[0]);
        }

        private static List<string> Summary(long highWater, Func<string, bool> accountClaimed, long account = 5000)
            => QuestStampMilestones.SummaryLines(Ladder, true, 10, account, highWater, _ => false, accountClaimed);

        [TestMethod]
        public void Summary_CountsWaitingFromTheHighWaterMark_NotTheLiveTotal()
        {
            // high-water 1250 reaches crates 250/500/1000 and packs 1000/1250; the live account total (100) is below all of them
            var lines = Summary(1250, _ => false, account: 100);
            var received = lines.Single(l => l.StartsWith("Received:"));

            StringAssert.Contains(received, "0 reward crates (3 waiting at Deed-Counter Watari Jun)");
            StringAssert.Contains(received, "0 Drift Packs (2 waiting)");
        }

        [TestMethod]
        public void Summary_SubtractsAccountClaimedKeys()
        {
            var claimed = new HashSet<string> { QuestStampRewardKeys.Crate(250), QuestStampRewardKeys.Crate(500), QuestStampRewardKeys.Pack(1000), QuestStampRewardKeys.Crate(1500) };
            var received = Summary(1250, claimed.Contains).Single(l => l.StartsWith("Received:"));

            StringAssert.Contains(received, "2 reward crates (1 waiting at Deed-Counter Watari Jun)");
            StringAssert.Contains(received, "1 Drift Pack (1 waiting)");
        }

        [TestMethod]
        public void Summary_OmitsZeroParts_AndSingularizesOne()
        {
            var all = new HashSet<string> { QuestStampRewardKeys.Crate(250) };
            var received = Summary(250, all.Contains).Single(l => l.StartsWith("Received:"));
            Assert.AreEqual("Received: 1 reward crate.", received);

            // nothing reached: no Received line at all, and no crate or pack words
            Assert.IsFalse(Summary(100, _ => false).Any(l => l.StartsWith("Received:")));
        }

        [TestMethod]
        public void Summary_NextLineUsesTheDisplayLabel()
        {
            var next = Summary(600, _ => false).Single(l => l.StartsWith("Next at"));
            Assert.AreEqual("Next at 1,000 (400 to go): Mule capacity +100, Medium reward crate, Drift Pack.", next);
        }

        [TestMethod]
        public void CommandLines_ForwardsTheAccountClaimedSource()
        {
            var lines = QuestStampMilestones.CommandLines(Ladder, true, null, 10, 5000, 250, _ => false, k => k == QuestStampRewardKeys.Crate(250));
            StringAssert.Contains(string.Join("\n", lines), "Received: 1 reward crate.");
        }

        // ---- wire

        [TestMethod]
        public void BuildView_SetsTheCrateAndPackFlags_AndKeepsTheJsonLabel()
        {
            var claimed = new HashSet<string> { QuestStampRewardKeys.Crate(500), QuestStampRewardKeys.Pack(1000) };
            var view = QuestStampMilestones.BuildView(Ladder, true, 1, 1, 1100, _ => false, claimed.Contains);

            Assert.AreEqual(QuestStampRowFlags.Reached | QuestStampRowFlags.CrateTierLow, view.Rows[0].Flags);
            Assert.AreEqual("", view.Rows[0].Label);
            Assert.AreEqual(QuestStampRowFlags.Reached | QuestStampRowFlags.CrateTierHigh | QuestStampRowFlags.CrateClaimed, view.Rows[1].Flags);
            Assert.AreEqual(QuestStampRowFlags.Reached | QuestStampRowFlags.CrateTierMedium | QuestStampRowFlags.Pack | QuestStampRowFlags.PackClaimed, view.Rows[2].Flags);
            Assert.AreEqual("Mule capacity +100", view.Rows[2].Label);
            Assert.AreEqual(QuestStampRowFlags.Pack, view.Rows[3].Flags);
        }

        // ---- the claim closed (claimsOpen false): nothing is advertised as waiting, claimed stays

        [TestMethod]
        public void Summary_ClaimsClosed_OmitsTheWaitingParts_AndKeepsTheClaimedCounts()
        {
            var claimed = new HashSet<string> { QuestStampRewardKeys.Crate(250), QuestStampRewardKeys.Pack(1000) };

            // open (control): the waiting parts are there
            var open = QuestStampMilestones.SummaryLines(Ladder, true, 10, 5000, 1250, _ => false, claimed.Contains, claimsOpen: true).Single(l => l.StartsWith("Received:"));
            StringAssert.Contains(open, "waiting at Deed-Counter Watari Jun");
            StringAssert.Contains(open, "(1 waiting)");

            var closed = QuestStampMilestones.SummaryLines(Ladder, true, 10, 5000, 1250, _ => false, claimed.Contains, claimsOpen: false).Single(l => l.StartsWith("Received:"));
            Assert.AreEqual("Received: 1 reward crate, 1 Drift Pack, Mule +100.", closed);
            Assert.IsFalse(closed.Contains("waiting"));
        }

        [TestMethod]
        public void Summary_ClaimsClosed_WithNothingClaimed_SaysNothingAboutCratesOrPacks()
        {
            var lines = QuestStampMilestones.SummaryLines(Ladder, true, 10, 5000, 1250, _ => false, _ => false, claimsOpen: false);

            Assert.IsFalse(lines.Any(l => l.Contains("crate") && l.StartsWith("Received:")), string.Join(" | ", lines));
            Assert.IsFalse(string.Join(" ", lines).Contains("waiting"), string.Join(" | ", lines));
        }

        [TestMethod]
        public void CommandLines_ForwardsClaimsOpen()
        {
            var lines = QuestStampMilestones.CommandLines(Ladder, true, null, 10, 5000, 250, _ => false, _ => false, claimsOpen: false);
            Assert.IsFalse(string.Join(" ", lines).Contains("waiting"), string.Join(" | ", lines));
        }

        [TestMethod]
        public void Summary_ClaimsClosed_LeavesTheGemWaitingAlone()
        {
            // the gem is a different NPC path (the Deed-Counter's gem dialogue), not this claim
            var lines = QuestStampMilestones.SummaryLines(Ladder, true, 10, 5000, 1500, _ => false, _ => false, claimsOpen: false);
            StringAssert.Contains(string.Join(" ", lines), "0 portal gems (1 waiting at Deed-Counter Watari Jun)");
        }

        [TestMethod]
        public void BuildView_ClaimsClosed_SendsNoClaimableState_ForReachedUnclaimedRewards()
        {
            // high-water 1100: 250/500 are crate-only rungs, 1000 is mule + crate + pack, 1250 (pack only) and 1500 (gem) are not reached
            var claimed = new HashSet<string> { QuestStampRewardKeys.Crate(500) };
            var view = QuestStampMilestones.BuildView(Ladder, true, 1, 1, 1100, _ => false, claimed.Contains, claimsOpen: false);

            // 250: crate-only, reached, unclaimed -> nothing left to show, omitted
            Assert.IsFalse(view.Rows.Any(r => r.Threshold == 250));

            // 500: claimed -> keeps its tier bit and the Claimed bit
            Assert.AreEqual(QuestStampRowFlags.Reached | QuestStampRowFlags.CrateTierHigh | QuestStampRowFlags.CrateClaimed, view.Rows.Single(r => r.Threshold == 500).Flags);

            // 1000: reached, crate and pack unclaimed -> the effect label stays, the crate and pack bits are withheld
            var r1000 = view.Rows.Single(r => r.Threshold == 1000);
            Assert.AreEqual(QuestStampRowFlags.Reached, r1000.Flags);
            Assert.AreEqual("Mule capacity +100", r1000.Label);

            // 1250: not reached -> future information, unchanged
            Assert.AreEqual(QuestStampRowFlags.Pack, view.Rows.Single(r => r.Threshold == 1250).Flags);

            // the whole view still encodes (a Claimed bit is never sent without its base)
            Assert.IsNotNull(QuestTrackerWire.EncodeStamps(1_700_000_000, view, 2));

            foreach (var row in view.Rows)
            {
                Assert.IsFalse(row.Flags.HasFlag(QuestStampRowFlags.CrateClaimed) && row.Flags.CrateTier() == QuestStampCrateTier.None, "CrateClaimed without a tier on " + row.Threshold);
                Assert.IsFalse(row.Flags.HasFlag(QuestStampRowFlags.PackClaimed) && !row.Flags.HasFlag(QuestStampRowFlags.Pack), "PackClaimed without Pack on " + row.Threshold);
            }
        }

        [TestMethod]
        public void BuildView_ClaimsOpen_IsTheUnchangedDefault()
        {
            var claimed = new HashSet<string> { QuestStampRewardKeys.Crate(500) };
            var withDefault = QuestStampMilestones.BuildView(Ladder, true, 1, 1, 1100, _ => false, claimed.Contains);
            var explicitOpen = QuestStampMilestones.BuildView(Ladder, true, 1, 1, 1100, _ => false, claimed.Contains, claimsOpen: true);

            CollectionAssert.AreEqual(withDefault.Rows.ToList(), explicitOpen.Rows.ToList());
            Assert.AreEqual(Ladder.Count, withDefault.Rows.Count);
            Assert.AreEqual(QuestStampRowFlags.Reached | QuestStampRowFlags.CrateTierLow, withDefault.Rows[0].Flags);
        }

        [TestMethod]
        public void TierBitsAre_1Low_2Medium_3High_InBits3And4()
        {
            Assert.AreEqual(0x08, (int)QuestStampRowFlags.CrateTierLow);
            Assert.AreEqual(0x10, (int)QuestStampRowFlags.CrateTierMedium);
            Assert.AreEqual(0x18, (int)QuestStampRowFlags.CrateTierHigh);
            Assert.AreEqual(0x20, (int)QuestStampRowFlags.CrateClaimed);
            Assert.AreEqual(0x40, (int)QuestStampRowFlags.Pack);
            Assert.AreEqual(0x80, (int)QuestStampRowFlags.PackClaimed);
        }

        [TestMethod]
        public void CrateTier_ReadsTheTwoBitValue_NotIndependentFlags()
        {
            Assert.AreEqual(QuestStampCrateTier.None, (QuestStampRowFlags.Reached | QuestStampRowFlags.Pack).CrateTier());
            Assert.AreEqual(QuestStampCrateTier.Low, QuestStampRowFlags.CrateTierLow.CrateTier());
            Assert.AreEqual(QuestStampCrateTier.Medium, (QuestStampRowFlags.CrateTierMedium | QuestStampRowFlags.CrateClaimed).CrateTier());
            Assert.AreEqual(QuestStampCrateTier.High, (QuestStampRowFlags.Reached | QuestStampRowFlags.CrateTierHigh | QuestStampRowFlags.PackClaimed).CrateTier());

            // the trap the helper exists for
            Assert.IsTrue(QuestStampRowFlags.CrateTierHigh.HasFlag(QuestStampRowFlags.CrateTierLow));
        }

        [TestMethod]
        public void Wire_RoundTripsEveryNewBit_AndRejectsClaimedWithoutBase()
        {
            const uint now = 1_700_000_000;

            byte FlagByteOf(QuestStampRowFlags f)
            {
                var bytes = QuestTrackerWire.EncodeStamps(now, new QuestStampsView(0, 0, 0, true, new[] { new QuestStampRowView(7, f, "x") }), 2);
                // header 12 + 13 head + u16 entry length, then threshold (4) and the flag byte
                return bytes[12 + 13 + 2 + 4];
            }

            foreach (var f in new[]
            {
                QuestStampRowFlags.CrateTierLow, QuestStampRowFlags.CrateTierMedium, QuestStampRowFlags.CrateTierHigh,
                QuestStampRowFlags.CrateTierLow | QuestStampRowFlags.CrateClaimed, QuestStampRowFlags.Pack,
                QuestStampRowFlags.Pack | QuestStampRowFlags.PackClaimed, (QuestStampRowFlags)0xFF,
            })
                Assert.AreEqual((byte)f, FlagByteOf(f), f.ToString());

            Assert.ThrowsExactly<ArgumentException>(() => FlagByteOf(QuestStampRowFlags.CrateClaimed));
            Assert.ThrowsExactly<ArgumentException>(() => FlagByteOf(QuestStampRowFlags.PackClaimed));
            Assert.ThrowsExactly<ArgumentException>(() => FlagByteOf(QuestStampRowFlags.Pack | QuestStampRowFlags.CrateClaimed));
        }
    }
}
