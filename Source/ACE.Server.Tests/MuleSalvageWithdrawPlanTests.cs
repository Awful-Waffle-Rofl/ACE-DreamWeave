using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// /mule withdraw salvage, the pure planner and its player-facing text (MuleSalvageWithdrawPlanner, design step 6).
    /// The Player wrapper cannot be built in this harness; it is covered by review and the in-game check.
    /// </summary>
    [TestClass]
    public class MuleSalvageWithdrawPlanTests
    {
        private const int Lots = 10000;

        private static List<(int Count, int Free)> Lines(params (int Count, int Free)[] lines) => lines.ToList();

        // ------------------------------------------------------------------ planner

        [TestMethod]
        public void All_WithRoom_TakesEveryUnlistedBag_InLineOrder()
        {
            var plan = MuleSalvageWithdrawPlanner.Plan(Lines((3, 3), (4, 4)), Lots, Lots, null);

            CollectionAssert.AreEqual(new[] { 3, 4 }, plan.Takes.ToArray());
            Assert.AreEqual(7, plan.Total);
            Assert.AreEqual(SalvageTakeClamp.None, plan.Clamp);
        }

        /// <summary>The lines arrive lowest workmanship first, so a partial take fills the first line before the next.</summary>
        [TestMethod]
        public void Count_FillsTheFirstLineFirst()
        {
            var plan = MuleSalvageWithdrawPlanner.Plan(Lines((3, 3), (4, 4), (2, 2)), Lots, Lots, 5);

            CollectionAssert.AreEqual(new[] { 3, 2, 0 }, plan.Takes.ToArray());
            Assert.AreEqual(5, plan.Total);
        }

        [TestMethod]
        public void PackSlots_ClampTheTake()
        {
            var plan = MuleSalvageWithdrawPlanner.Plan(Lines((10, 10)), 4, 9, null);

            Assert.AreEqual(4, plan.Total);
            Assert.AreEqual(SalvageTakeClamp.PackSlots, plan.Clamp);
        }

        [TestMethod]
        public void Burden_ClampsTheTake()
        {
            var plan = MuleSalvageWithdrawPlanner.Plan(Lines((10, 10)), 9, 3, null);

            Assert.AreEqual(3, plan.Total);
            Assert.AreEqual(SalvageTakeClamp.Burden, plan.Clamp);
        }

        [TestMethod]
        public void ListedBags_AreSkipped_EvenWithRoom()
        {
            var plan = MuleSalvageWithdrawPlanner.Plan(Lines((5, 2), (3, 0), (4, 4)), Lots, Lots, null);

            CollectionAssert.AreEqual(new[] { 2, 0, 4 }, plan.Takes.ToArray());
            Assert.AreEqual(6, plan.Total);
            Assert.AreEqual(12, plan.Held);
            Assert.AreEqual(6, plan.Unlisted);
            Assert.AreEqual(6, plan.Listed);
            Assert.AreEqual(SalvageTakeClamp.None, plan.Clamp);
        }

        [TestMethod]
        public void RequestAboveTheVault_TakesWhatIsThere_WithNoClamp()
        {
            var plan = MuleSalvageWithdrawPlanner.Plan(Lines((3, 3)), Lots, Lots, 50);

            Assert.AreEqual(3, plan.Total);
            Assert.AreEqual(3, plan.Wanted);
            Assert.AreEqual(SalvageTakeClamp.None, plan.Clamp, "the vault running out is not a pack clamp");
        }

        [TestMethod]
        public void ZeroCapacity_TakesNothing_AndNamesTheLimit()
        {
            var slots = MuleSalvageWithdrawPlanner.Plan(Lines((3, 3)), 0, Lots, null);
            Assert.AreEqual(0, slots.Total);
            Assert.AreEqual(SalvageTakeClamp.PackSlots, slots.Clamp);

            var burden = MuleSalvageWithdrawPlanner.Plan(Lines((3, 3)), Lots, 0, null);
            Assert.AreEqual(0, burden.Total);
            Assert.AreEqual(SalvageTakeClamp.Burden, burden.Clamp);
        }

        [TestMethod]
        public void EverythingListed_TakesNothing_WithNoClamp()
        {
            var plan = MuleSalvageWithdrawPlanner.Plan(Lines((3, 0)), Lots, Lots, null);

            Assert.AreEqual(0, plan.Total);
            Assert.AreEqual(SalvageTakeClamp.None, plan.Clamp, "no room was needed, so it is not a pack clamp");
        }

        [TestMethod]
        public void Wanted_IsMinOfRequestAndUnlisted()
        {
            Assert.AreEqual(5, MuleSalvageWithdrawPlanner.Wanted(Lines((5, 3), (4, 2)), null));
            Assert.AreEqual(4, MuleSalvageWithdrawPlanner.Wanted(Lines((5, 3), (4, 2)), 4));
            Assert.AreEqual(5, MuleSalvageWithdrawPlanner.Wanted(Lines((5, 3), (4, 2)), 40));
        }

        // ------------------------------------------------------------------ text, verbatim from the design

        private static SalvageTakePlan Plan(int held, int free, int slotFit, int? requested) =>
            MuleSalvageWithdrawPlanner.Plan(Lines((held, free)), slotFit, Lots, requested);

        private static SalvageWithdrawRun Run(int delivered, SalvageWithdrawStop stop = SalvageWithdrawStop.None, string refusal = null) =>
            new SalvageWithdrawRun { Delivered = delivered, Stop = stop, Refusal = refusal };

        [TestMethod]
        public void Summary_Plain_OwnVault()
        {
            Assert.AreEqual("Withdrew 7 full bags of Tiger Eye salvage from your vault.",
                MuleSalvageWithdrawPlanner.SummaryMessage(true, "Me", "Tiger Eye", null, Plan(7, 7, Lots, null), Run(7)));

            Assert.AreEqual("Withdrew 1 full bag of Tiger Eye salvage from your vault.",
                MuleSalvageWithdrawPlanner.SummaryMessage(true, "Me", "Tiger Eye", 1, Plan(7, 7, Lots, 1), Run(1)));
        }

        [TestMethod]
        public void Summary_OwnersVault_PackFull()
        {
            Assert.AreEqual("Withdrew 4 full bags of Green Jade salvage from Bob's vault. Your pack is full; 6 more remain in the vault.",
                MuleSalvageWithdrawPlanner.SummaryMessage(false, "Bob", "Green Jade", null, Plan(10, 10, 4, null), Run(4)));
        }

        [TestMethod]
        public void Summary_Listed_AndHeldOnly()
        {
            Assert.AreEqual("Withdrew 3 full bags of Amethyst salvage from your vault. 2 more are listed on the market and stay in the vault. The vault held only 5.",
                MuleSalvageWithdrawPlanner.SummaryMessage(true, "Me", "Amethyst", 9, Plan(5, 3, Lots, 9), Run(3)));
        }

        /// <summary>A request the unlisted bags cover in full does not mention the listing.</summary>
        [TestMethod]
        public void Summary_Listed_NotMentioned_WhenTheRequestFit()
        {
            Assert.AreEqual("Withdrew 2 full bags of Amethyst salvage from your vault.",
                MuleSalvageWithdrawPlanner.SummaryMessage(true, "Me", "Amethyst", 2, Plan(5, 3, Lots, 2), Run(2)));
        }

        [TestMethod]
        public void Summary_PackRefusedMidway_ReadsAsPackFull()
        {
            Assert.AreEqual("Withdrew 2 full bags of Tiger Eye salvage from your vault. Your pack is full; 3 more remain in the vault.",
                MuleSalvageWithdrawPlanner.SummaryMessage(true, "Me", "Tiger Eye", null, Plan(5, 5, Lots, null), Run(2, SalvageWithdrawStop.PackRefused)));
        }

        [TestMethod]
        public void Summary_RefusedPartway_AndVaultError()
        {
            Assert.AreEqual("Withdrew 3 of 8 full bags of Tiger Eye salvage, then the vault refused: Your vault is unavailable, try again in a moment.",
                MuleSalvageWithdrawPlanner.SummaryMessage(true, "Me", "Tiger Eye", null, Plan(8, 8, Lots, null),
                    Run(3, SalvageWithdrawStop.VaultRefused, "Your vault is unavailable, try again in a moment.")));

            Assert.AreEqual("A vault error interrupted the withdrawal after 3 bags. Please contact staff - this may need manual correction.",
                MuleSalvageWithdrawPlanner.SummaryMessage(true, "Me", "Tiger Eye", null, Plan(8, 8, Lots, null), Run(3, SalvageWithdrawStop.VaultError)));
        }

        [TestMethod]
        public void OtherLines_AreVerbatim()
        {
            Assert.AreEqual("Your vault holds no full bags of Tiger Eye salvage.", MuleSalvageWithdrawPlanner.NothingToTakeMessage(true, "Me", "Tiger Eye"));
            Assert.AreEqual("Bob's vault holds no full bags of White Sapphire salvage.", MuleSalvageWithdrawPlanner.NothingToTakeMessage(false, "Bob", "White Sapphire"));
            Assert.AreEqual("Your pack has no room for more salvage bags.", MuleSalvageWithdrawPlanner.NoRoomMessage(SalvageTakeClamp.PackSlots));
            Assert.AreEqual("You cannot carry any more salvage bags.", MuleSalvageWithdrawPlanner.NoRoomMessage(SalvageTakeClamp.Burden));
        }

        /// <summary>Every line at its longest plausible size: a 32-character owner, the longest material, every suffix.</summary>
        [TestMethod]
        public void EveryLine_IsAscii_AndUnder255()
        {
            var owner = new string('W', 32);
            const string material = "White Sapphire";
            var reason = new string('r', 110);

            var plan = MuleSalvageWithdrawPlanner.Plan(Lines((99999, 50000)), 4, Lots, 999999);

            var lines = new[]
            {
                MuleSalvageWithdrawPlanner.SummaryMessage(false, owner, material, 999999, plan, Run(4)),
                MuleSalvageWithdrawPlanner.SummaryMessage(false, owner, material, null, plan, Run(4, SalvageWithdrawStop.PackRefused)),
                MuleSalvageWithdrawPlanner.SummaryMessage(false, owner, material, null, plan, Run(4, SalvageWithdrawStop.VaultRefused, reason)),
                MuleSalvageWithdrawPlanner.VaultErrorMessage(99999),
                MuleSalvageWithdrawPlanner.NothingToTakeMessage(false, owner, material),
                MuleSalvageWithdrawPlanner.NoRoomMessage(SalvageTakeClamp.PackSlots),
                MuleSalvageWithdrawPlanner.NoRoomMessage(SalvageTakeClamp.Burden),
            };

            StringAssert.Contains(lines[0], "Your pack is full;");
            StringAssert.Contains(lines[0], "more are listed on the market");
            StringAssert.Contains(lines[0], "The vault held only");

            foreach (var line in lines)
            {
                Assert.IsTrue(line.Length < 255, $"{line.Length} chars: {line}");
                Assert.IsTrue(line.All(c => c >= 0x20 && c < 0x7F), $"non-ASCII in: {line}");
            }
        }
    }
}
