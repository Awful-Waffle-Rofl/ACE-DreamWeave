using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Tests.ThreadDungeons;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Source pins for Player.HandleActionMuleWithdrawSalvage. The handler needs a live Player, which this harness
    /// cannot build, so the parts a plausible edit could silently drop are pinned against the comment-stripped source:
    /// the listing clamp handed to every withdraw, the withdraw-access gate, and the order of the gates.
    /// </summary>
    [TestClass]
    public class MuleWithdrawSalvageWiringTests
    {
        private const string HandlerPath = "Source/ACE.Server/WorldObjects/Player_Mule_WithdrawSalvage.cs";

        private static string Body() =>
            PooledLootSourceText.MethodBody(PooledLootSourceText.Read(HandlerPath),
                "public void HandleActionMuleWithdrawSalvage(MaterialType material, int? count, string owner)");

        /// <summary>
        /// The owner's ruling (listed salvage stays in the vault) holds only if every per-line withdraw is clamped on
        /// the queue by the store's own SalvageUnlistedAmount. Without the argument an owner's withdraw would auto-close
        /// the listing.
        /// </summary>
        [TestMethod]
        public void EveryLineWithdraw_PassesTheStoresUnlistedClamp()
        {
            var body = Body();

            StringAssert.Contains(body, "VaultPackDelivery.WithdrawAllToPack(store, line.Entry, take, line.Entry.Kind == VaultEntryKind.Ledger, this, store.SalvageUnlistedAmount)");
            Assert.AreEqual(1, Count(body, "VaultPackDelivery.WithdrawAllToPack("), "exactly one withdraw call site");
        }

        /// <summary>
        /// Capacity is counted from the selected lines' own burdens against the player's real free slots and burden, and
        /// the plan is built from that answer. The counting itself is tested in VaultSalvageLineSelectTests.
        /// </summary>
        [TestMethod]
        public void Capacity_IsMeasuredFromTheSelectedLines_AndHandedToThePlan()
        {
            var body = Body();

            StringAssert.Matches(body, new System.Text.RegularExpressions.Regex(
                @"MuleSalvageWithdrawPlanner\.MeasureFit\(lines\.Select\(l => \(l\.Count, l\.Free, l\.Burden\)\)\.ToList\(\), wanted,\s*GetFreeInventorySlots\(\), GetAvailableBurden\(\), out var slotFit, out var burdenFit\);"));
            StringAssert.Contains(body, "MuleSalvageWithdrawPlanner.Plan(lineShapes, slotFit, burdenFit, count)");
        }

        [TestMethod]
        public void DepositOnlyAccess_IsRefused()
        {
            var body = Body();

            StringAssert.Contains(body, "if (access != VaultAccess.DepositWithdraw)");
            StringAssert.Contains(body, "\"You do not have permission to withdraw from this vault.\"");
            StringAssert.Contains(body, "\"You do not have permission to use this vault.\"");
        }

        [TestMethod]
        public void Gates_RunInTheSummonOrder_BeforeAnythingIsSelected()
        {
            var body = Body();

            var steps = new[]
            {
                "TrySummonMuleCore(",
                "MuleSummonHandler.TrySummonerState(",
                "if (IsTrading)",
                "MuleSummonHandler.TryGate(",
                "if (access != VaultAccess.DepositWithdraw)",
                "store.TryCheckReady(",
                "store.TryGetFullSalvageLines(",
                "VaultPackDelivery.WithdrawAllToPack(",
            };

            var previous = -1;

            foreach (var step in steps)
            {
                var at = body.IndexOf(step, System.StringComparison.Ordinal);

                Assert.IsTrue(at >= 0, $"missing: {step}");
                Assert.IsTrue(at > previous, $"{step} is out of order");

                previous = at;
            }
        }

        private static int Count(string text, string needle)
        {
            var n = 0;

            for (var i = text.IndexOf(needle, System.StringComparison.Ordinal); i >= 0; i = text.IndexOf(needle, i + needle.Length, System.StringComparison.Ordinal))
                n++;

            return n;
        }
    }
}
