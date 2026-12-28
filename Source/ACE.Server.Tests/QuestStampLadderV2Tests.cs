using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Entity;
using ACE.Server.Managers;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The shipped ladder (Content/quest-stamps/milestones.json): a reward every 100 stamps, a five-step effect cycle,
    /// fixed totals at 5,000, and the retroactive behaviour (effects follow the high-water mark, so a ladder swap grants
    /// every new rung at or below the mark without announcing any of them).
    /// </summary>
    [TestClass]
    public class QuestStampLadderV2Tests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private static IReadOnlyList<MilestoneRow> Shipped()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "Content", "quest-stamps", "milestones.json");

                if (File.Exists(candidate))
                {
                    var rows = QuestStampMilestones.Parse(File.ReadAllText(candidate), out var errors);
                    Assert.IsNotNull(rows, string.Join("; ", errors));
                    return rows;
                }

                dir = dir.Parent;
            }

            Assert.Fail("Content/quest-stamps/milestones.json not found");
            return null;
        }

        [TestMethod]
        public void Ladder_Has60Rows_AndEveryHundredCarriesOneEffectInTheCycleOrder()
        {
            var rows = Shipped();
            Assert.AreEqual(60, rows.Count);

            var expected = new[]
            {
                (QuestStampMilestones.KindMarket, 5.0, "Market listings +5"),
                (QuestStampMilestones.KindMule, 100.0, "Mule capacity +100"),
                (QuestStampMilestones.KindMarket, 5.0, "Market listings +5"),
                (QuestStampMilestones.KindBuffDuration, 0.05, "Buff duration +5%"),
                (QuestStampMilestones.KindPickupCap, 0.10, "Pickup speed cap +0.10"),
            };

            for (uint t = 100; t <= 5000; t += 100)
            {
                var row = rows.Single(r => r.Threshold == t);
                var (kind, amount, label) = expected[(int)(t / 100 - 1) % 5];

                Assert.AreEqual(1, row.Effects.Count, $"rung {t}");
                Assert.AreEqual(kind, row.Effects[0].Kind, $"rung {t}");
                Assert.AreEqual(amount, row.Effects[0].Amount, 1e-9, $"rung {t}");
                StringAssert.EndsWith(row.Label, label, $"rung {t}");
            }

            // gems: unchanged tiers; 100/500/1000 also carry their cycle effect, 250/750 are gem-only
            CollectionAssert.AreEqual(new[] { 100u, 250u, 500u, 750u, 1000u }, rows.Where(r => r.Gem != null).Select(r => r.Threshold).ToList());
            CollectionAssert.AreEqual(new[] { 250u, 750u }, rows.Where(r => r.Gem != null && r.Effects.Count == 0).Select(r => r.Threshold).ToList());
            Assert.AreEqual(55, rows.Count(r => r.Gem == null));
            Assert.AreEqual("Portal gem: Marketplace, Market listings +5", rows.Single(r => r.Threshold == 100).Label);
            Assert.AreEqual("Portal gem: Town Network", rows.Single(r => r.Threshold == 250).Label);
            Assert.AreEqual("Portal gem: Drift, Pickup speed cap +0.10", rows.Single(r => r.Threshold == 500).Label);
            Assert.AreEqual("Portal gem: Mines", rows.Single(r => r.Threshold == 750).Label);
            Assert.AreEqual("Portal gem: Plateau, Pickup speed cap +0.10", rows.Single(r => r.Threshold == 1000).Label);
            Assert.AreEqual(1000311u, rows.Single(r => r.Threshold == 100).Gem.Wcid);
            Assert.AreEqual("QuestStampTier5", rows.Single(r => r.Threshold == 1000).Gem.ClaimQuest);
        }

        [TestMethod]
        public void EveryLabelFitsTheWire()
        {
            foreach (var r in Shipped())
                Assert.IsTrue(Encoding.UTF8.GetByteCount(r.Label) <= 64, r.Label);

            Assert.IsTrue(Shipped().Count <= 64);
        }

        [TestMethod]
        public void TotalsAt5000_AreExact()
        {
            var t = QuestStampMilestones.TotalsAt(Shipped(), 5000);

            Assert.AreEqual(1000, t.Mule);
            Assert.AreEqual(100, t.Market);
            Assert.AreEqual(0.50, t.BuffDuration);
            Assert.AreEqual(1.00, t.PickupCap);
        }

        [TestMethod]
        public void Quests_At1312_AndAt5000()
        {
            var rows = Shipped();
            var none = new HashSet<string>();

            var at1312 = QuestStampMilestones.CommandLines(rows, true, null, 1312, 1312, 1312, none.Contains);
            Assert.AreEqual("Received: 0 portal gems (5 waiting at Deed-Counter Watari Jun), 0 reward crates (5 waiting at Deed-Counter Watari Jun), 0 Drift Packs (1 waiting), Mule +300, Market listings +30, Buff duration +10%, Pickup speed cap +0.20.", at1312[1]);
            Assert.AreEqual("Next at 1,400 (88 to go): Buff duration +5%.", at1312[2]);

            var at5000 = QuestStampMilestones.CommandLines(rows, true, null, 5000, 5000, 5000, none.Contains);
            Assert.AreEqual("Received: 0 portal gems (5 waiting at Deed-Counter Watari Jun), 0 reward crates (20 waiting at Deed-Counter Watari Jun), 0 Drift Packs (5 waiting), Mule +1,000, Market listings +100, Buff duration +50%, Pickup speed cap +1.00.", at5000[1]);
            Assert.AreEqual("All milestones reached.", at5000[2]);

            foreach (var l in at1312.Concat(at5000))
                Assert.IsTrue(l.Length < 255, l);

            foreach (var hw in new long[] { 1312, 5000 })
            {
                var ladder = QuestStampMilestones.CommandLines(rows, true, "ladder", 0, hw, hw, none.Contains);
                Assert.IsTrue(ladder.Count <= 12, $"{ladder.Count} lines");

                foreach (var l in ladder)
                    Assert.IsTrue(l.Length < 255, $"{l.Length}: {l}");

                Assert.AreEqual(60, string.Join("; ", ladder).Split("; ").Length);
            }
        }

        [TestMethod]
        public void LadderSwap_GrantsEveryRungBelowTheMark_WithoutAnnouncing()
        {
            // the previous ladder, reduced to its rungs at or below 1,312 that carried an effect
            var old = new List<MilestoneRow>
            {
                new MilestoneRow(400, new[] { new MilestoneEffect(QuestStampMilestones.KindMule, 100) }, null, "Mule capacity +100"),
                new MilestoneRow(600, new[] { new MilestoneEffect(QuestStampMilestones.KindMarket, 5) }, null, "Market listings +5"),
                new MilestoneRow(900, new[] { new MilestoneEffect(QuestStampMilestones.KindBuffDuration, 0.05) }, null, "Buff duration +5%"),
                new MilestoneRow(1250, new[] { new MilestoneEffect(QuestStampMilestones.KindMule, 100) }, null, "Mule capacity +100"),
            };
            var shipped = Shipped();

            Assert.AreEqual(new MilestoneTotals(200, 5, 0.05, 0), QuestStampMilestones.TotalsAt(old, 1312));
            Assert.AreEqual(new MilestoneTotals(300, 30, 0.10, 0.20), QuestStampMilestones.TotalsAt(shipped, 1312));

            // login (silent raise) with the stored mark already at 1312: nothing crossed, no chat
            var plan = QuestStampMilestones.PlanRaise(shipped, new long[] { 1312 }, 1312, 1312, true, silent: true);
            Assert.AreEqual(0, plan.Crossed.Count);
            Assert.IsFalse(plan.SendChat);
            Assert.AreEqual(1312L, plan.NewStored);

            // the swap itself goes through SetRows and the live lookup (capacity refresh on reload is wired by SetRows' callers)
            var prior = QuestStampMilestones.Rows;

            try
            {
                QuestStampMilestones.SetRows(old);
                Assert.AreEqual(200, QuestStampMilestones.TotalsAt(1312).Mule);
                QuestStampMilestones.SetRows(shipped);
                Assert.AreEqual(300, QuestStampMilestones.TotalsAt(1312).Mule);
            }
            finally
            {
                QuestStampMilestones.SetRows(prior);
            }
        }
    }
}
