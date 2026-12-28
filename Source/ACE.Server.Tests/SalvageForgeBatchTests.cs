using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Tests.ThreadDungeons;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Batch Hammer forging (Entity/SalvageForgeBatch.cs, Docs/MuleVendor/2026-11-28-bulk-salvage-withdraw.md Part B):
    /// the pure planner, the per-Hammer loop over a scripted <see cref="SalvageForgeBatch.IForgeSteps"/>, the bag order
    /// and target pick, and every player-facing line. No Player can be built in this harness, so the live steps are
    /// covered by review and the in-game check; the wiring that hands them their inputs is pinned by source below.
    /// Reads no PropertyManager key (the pure BagsRequired overload is the only band this class touches).
    /// </summary>
    [TestClass]
    public class SalvageForgeBatchTests
    {
        // ---------------- MaxHammers / PromptCount ----------------

        [DataTestMethod]
        [DataRow(90, 7, 100L, 5, 12)]   // bags bind: 90 / 7 = 12
        [DataRow(90, 7, 14L, 5, 2)]     // notes bind: 14 / 5 = 2
        [DataRow(14, 7, 10L, 5, 2)]     // both exact
        [DataRow(13, 7, 100L, 5, 1)]    // a partial Hammer's worth of bags is not a Hammer
        [DataRow(6, 7, 100L, 5, 0)]     // too few bags for one
        [DataRow(90, 7, 4L, 5, 0)]      // too few notes for one
        [DataRow(0, 7, 100L, 5, 0)]
        [DataRow(90, 0, 100L, 5, 0)]    // malformed bags-per-Hammer refuses rather than divides
        [DataRow(90, 7, 100L, 0, 0)]    // malformed cost refuses rather than divides
        [DataRow(90, 7, -5L, 5, 0)]
        [DataRow(int.MaxValue, 7, long.MaxValue, 5, int.MaxValue / 7)]
        public void MaxHammers_IsTheSmallerOfWhatTheBagsAndTheNotesCover(int bags, int per, long notes, int cost, int expected)
        {
            Assert.AreEqual(expected, SalvageForgeBatch.MaxHammers(bags, per, notes, cost));
        }

        [DataTestMethod]
        [DataRow(12, null, 12)]   // "all" (and the give path) is everything
        [DataRow(12, 1, 1)]       // a bare /forge asks for one
        [DataRow(12, 5, 5)]
        [DataRow(3, 20, 3)]       // a request above what the player can pay for is capped
        [DataRow(0, null, 0)]
        [DataRow(0, 4, 0)]
        [DataRow(12, 0, 1)]       // a non-positive request is never zero Hammers from a valid plan
        public void PromptCount_CapsTheRequestAtWhatThePlayerCanPayFor(int max, int? requested, int expected)
        {
            Assert.AreEqual(expected, SalvageForgeBatch.PromptCount(max, requested));
        }

        // ---------------- RunLoop ----------------

        /// <summary>A scripted step set: each list says what the Nth call answers (true/null = proceed). Past its end a list proceeds.</summary>
        private sealed class ScriptedSteps : SalvageForgeBatch.IForgeSteps
        {
            public List<string> CheckScript = new List<string>();
            public List<bool> ChargeScript = new List<bool>();
            public List<SalvageForgeStepOutcome> ForgeScript = new List<SalvageForgeStepOutcome>();

            public int Checks, ChargeCalls, ChargesTaken, Forges;
            public readonly List<string> Order = new List<string>();

            public string CheckBeforeCharge()
            {
                Order.Add("check");
                var i = Checks++;
                return i < CheckScript.Count ? CheckScript[i] : null;
            }

            public bool TryCharge()
            {
                Order.Add("charge");
                var i = ChargeCalls++;
                var ok = i >= ChargeScript.Count || ChargeScript[i];

                if (ok)
                    ChargesTaken++;

                return ok;
            }

            public SalvageForgeStepOutcome ForgeOne()
            {
                Order.Add("forge");
                var i = Forges++;
                return i < ForgeScript.Count ? ForgeScript[i] : new SalvageForgeStepOutcome(true, false, null);
            }
        }

        private static SalvageForgeStepOutcome Ok(bool overflowed = false) => new SalvageForgeStepOutcome(true, overflowed, null);

        private static SalvageForgeStepOutcome Fail(string message) => new SalvageForgeStepOutcome(false, false, message);

        [TestMethod]
        public void AllSucceed_MakesExactlyTheCount_CheckThenChargeThenForgeEachTime()
        {
            var steps = new ScriptedSteps();

            var result = SalvageForgeBatch.RunLoop(3, steps);

            Assert.AreEqual(3, result.Count);
            Assert.AreEqual(3, result.Made);
            Assert.AreEqual(3, result.Charges);
            Assert.IsNull(result.StopReason);
            CollectionAssert.AreEqual(
                new[] { "check", "charge", "forge", "check", "charge", "forge", "check", "charge", "forge" },
                steps.Order);
        }

        [TestMethod]
        public void TheCountIsNeverExceeded_EvenWhenEveryStepWouldGoOn()
        {
            var steps = new ScriptedSteps();

            var result = SalvageForgeBatch.RunLoop(5, steps);

            Assert.AreEqual(5, steps.Checks);
            Assert.AreEqual(5, steps.ChargeCalls);
            Assert.AreEqual(5, steps.Forges);
            Assert.AreEqual(5, result.Made);
        }

        [TestMethod]
        public void ZeroOrNegativeCount_DoesNothing()
        {
            foreach (var count in new[] { 0, -1 })
            {
                var steps = new ScriptedSteps();
                var result = SalvageForgeBatch.RunLoop(count, steps);

                Assert.AreEqual(0, steps.Order.Count);
                Assert.AreEqual(0, result.Made);
                Assert.AreEqual(0, result.Charges);
                Assert.IsNull(result.StopReason);
            }
        }

        [TestMethod]
        public void ChargeFails_StopsAtOnce_WithNothingChargedOrForgedForThatHammer()
        {
            var steps = new ScriptedSteps { ChargeScript = { true, false } };

            var result = SalvageForgeBatch.RunLoop(5, steps);

            Assert.AreEqual(1, result.Made);
            Assert.AreEqual(1, result.Charges);
            Assert.AreEqual(1, steps.ChargesTaken);
            Assert.AreEqual(1, steps.Forges, "no forge runs after a failed charge");
            Assert.AreEqual(2, steps.Checks, "and no further Hammer is checked");
            Assert.AreEqual(SalvageForgeBatch.OutOfNotesReason, result.StopReason);
        }

        [TestMethod]
        public void ForgeFails_StopsAtOnce_AfterItsOneCharge()
        {
            var steps = new ScriptedSteps { ForgeScript = { Ok(), Fail("contact staff line") } };

            var result = SalvageForgeBatch.RunLoop(5, steps);

            Assert.AreEqual(1, result.Made);
            Assert.AreEqual(2, result.Charges, "the failed forge was charged for: Made + 1");
            Assert.AreEqual(2, steps.ChargesTaken);
            Assert.AreEqual(2, steps.Checks, "no third Hammer is even checked");
            Assert.AreEqual(2, steps.ChargeCalls);
            Assert.AreEqual("contact staff line", result.StopReason);
        }

        [TestMethod]
        public void CheckRefuses_StopsBeforeCharging()
        {
            var steps = new ScriptedSteps { CheckScript = { null, null, SalvageForgeBatch.NoRoomReason } };

            var result = SalvageForgeBatch.RunLoop(5, steps);

            Assert.AreEqual(2, result.Made);
            Assert.AreEqual(2, result.Charges);
            Assert.AreEqual(2, steps.ChargeCalls, "the refused Hammer never reaches the charge");
            Assert.AreEqual(2, steps.Forges);
            Assert.AreEqual(SalvageForgeBatch.NoRoomReason, result.StopReason);
        }

        [TestMethod]
        public void CheckRefusesTheFirst_ChargesNothing()
        {
            var steps = new ScriptedSteps { CheckScript = { SalvageForgeBatch.NoRoomReason } };

            var result = SalvageForgeBatch.RunLoop(3, steps);

            Assert.AreEqual(0, result.Made);
            Assert.AreEqual(0, steps.ChargeCalls);
            Assert.AreEqual(0, steps.Forges);
        }

        [TestMethod]
        public void Overflowed_IsCountedAmongTheMade()
        {
            var steps = new ScriptedSteps { ForgeScript = { Ok(), Ok(overflowed: true), Ok(overflowed: true) } };

            var result = SalvageForgeBatch.RunLoop(3, steps);

            Assert.AreEqual(3, result.Made);
            Assert.AreEqual(2, result.Overflowed);
            Assert.IsNull(result.StopReason);
        }

        /// <summary>
        /// The invariant over every single-failure position: charges == attempts, i.e. Made plus one only when a forge
        /// failed after its charge, and the loop's own Charges count agrees with what the steps actually took.
        /// </summary>
        [DataTestMethod]
        [DataRow("check", 0)]
        [DataRow("check", 3)]
        [DataRow("charge", 0)]
        [DataRow("charge", 2)]
        [DataRow("forge", 0)]
        [DataRow("forge", 4)]
        [DataRow("none", -1)]
        public void ChargesEqualAttempts_AtEveryFailurePosition(string failing, int at)
        {
            var steps = new ScriptedSteps();

            for (var i = 0; i < 6; i++)
            {
                steps.CheckScript.Add(failing == "check" && i == at ? "blocked" : null);
                steps.ChargeScript.Add(!(failing == "charge" && i == at));
                steps.ForgeScript.Add(failing == "forge" && i == at ? Fail("broke") : Ok());
            }

            var result = SalvageForgeBatch.RunLoop(6, steps);

            var expectedMade = failing == "none" ? 6 : at;
            var forgeFailed = failing == "forge" ? 1 : 0;

            Assert.AreEqual(expectedMade, result.Made);
            Assert.AreEqual(expectedMade + forgeFailed, result.Charges);
            Assert.AreEqual(steps.ChargesTaken, result.Charges, "Charges is what the steps really took");
            Assert.AreEqual(result.Charges, steps.Forges, "every charge is followed by exactly one forge attempt");
            Assert.AreEqual(failing == "none", result.StopReason == null);
        }

        // ---------------- bag order and target ----------------

        [TestMethod]
        public void Order_IsLowestWorkmanshipFirst_TiesByGuid_NoWorkmanshipLast()
        {
            var bags = new List<(uint guid, float? work)>
            {
                (50, 5.5f),
                (40, 3.0f),
                (10, null),
                (30, 3.0f),
                (20, 10.0f),
                (5, 1.25f),
            };

            var ordered = SalvageForge.OrderLowestWorkmanshipFirst(bags, b => b.work, b => b.guid);

            CollectionAssert.AreEqual(new uint[] { 5, 30, 40, 50, 20, 10 }, ordered.Select(b => b.guid).ToArray());
        }

        private sealed class Bag
        {
            public uint Guid;
        }

        [TestMethod]
        public void PickTarget_PrefersTheHandedBag_ElseTheFirst()
        {
            var ordered = new List<Bag> { new Bag { Guid = 3 }, new Bag { Guid = 1 }, new Bag { Guid = 2 } };

            Assert.AreEqual(1u, SalvageForgeBatch.PickTarget(ordered, b => b.Guid, 1).Guid, "the handed bag, wherever it sorts");
            Assert.AreEqual(3u, SalvageForgeBatch.PickTarget(ordered, b => b.Guid, 99).Guid, "a handed bag already spent falls back to the lowest");
            Assert.AreEqual(3u, SalvageForgeBatch.PickTarget(ordered, b => b.Guid, null).Guid, "/forge starts from the lowest");
            Assert.IsNull(SalvageForgeBatch.PickTarget(new List<Bag>(), b => b.Guid, 1));
        }

        // ---------------- player-facing text ----------------

        [TestMethod]
        public void Prompt_All_HasNoLeadingSentence()
        {
            Assert.AreEqual(
                "Forge 12 Tiger Eye Hammers? This takes 84 full bags of Tiger Eye salvage from your pack (7 per Hammer at Armor Tinkering 912) and 60 Trade Notes (250,000).",
                SalvageForgeBatch.BuildPrompt(12, null, "Tiger Eye", 7, "Armor Tinkering", 912));
        }

        [TestMethod]
        public void Prompt_CutDownRequest_LeadsWithWhatTheyCanAfford()
        {
            Assert.AreEqual(
                "You have enough for 2 of the 5 you asked for. Forge 2 Green Jade Hammers? This takes 20 full bags of Green Jade salvage from your pack (10 per Hammer at Magic Item Tinkering 310) and 10 Trade Notes (250,000).",
                SalvageForgeBatch.BuildPrompt(2, 5, "Green Jade", 10, "Magic Item Tinkering", 310));
        }

        [TestMethod]
        public void Prompt_One_IsSingular()
        {
            Assert.AreEqual(
                "Forge 1 Amethyst Hammer? This takes 8 full bags of Amethyst salvage from your pack (8 per Hammer at Weapon Tinkering 750) and 5 Trade Notes (250,000).",
                SalvageForgeBatch.BuildPrompt(1, 1, "Amethyst", 8, "Weapon Tinkering", 750));
        }

        [TestMethod]
        public void Summary_Success()
        {
            var result = new SalvageForgeBatchResult { Count = 3, Made = 3, Charges = 3 };

            Assert.AreEqual(
                "You forge 3 Tiger Eye Hammers from 21 full bags of Tiger Eye salvage for 15 Trade Notes.",
                SalvageForgeBatch.Summarize(result, "Tiger Eye", 7));
        }

        [TestMethod]
        public void Summary_SuccessWithOverflow_IsStillOneLine()
        {
            var one = new SalvageForgeBatchResult { Count = 1, Made = 1, Charges = 1, Overflowed = 1 };

            Assert.AreEqual(
                "You forge 1 Obsidian Hammer from 9 full bags of Obsidian salvage for 5 Trade Notes. Your pack was full, so 1 Obsidian Hammer went to your vault.",
                SalvageForgeBatch.Summarize(one, "Obsidian", 9));
        }

        [TestMethod]
        public void Summary_Stopped()
        {
            var result = new SalvageForgeBatchResult { Count = 5, Made = 2, Charges = 2, StopReason = SalvageForgeBatch.OutOfNotesReason };

            Assert.AreEqual("Forging stopped after 2 of 5 Hammers: you ran out of Trade Notes.", SalvageForgeBatch.Summarize(result, "Tiger Eye", 7));

            result.StopReason = SalvageForgeBatch.NoRoomReason;
            result.Overflowed = 2;

            Assert.AreEqual(
                "Forging stopped after 2 of 5 Hammers: there is no room in your pack or vault for another Hammer. Your pack was full, so 2 Tiger Eye Hammers went to your vault.",
                SalvageForgeBatch.Summarize(result, "Tiger Eye", 7));
        }

        [TestMethod]
        public void Refusals_AreTheDesignText()
        {
            Assert.AreEqual("You need 5 Trade Notes (250,000) per Hammer, in your pack or as 1,250,000 banked pyreals.", SalvageForgeBatch.NotEnoughNotesMessage);
            Assert.AreEqual(
                "There is no Hammer for White Sapphire salvage. Hammers exist for tiger eye, obsidian, tourmaline, amethyst, serpentine, green jade, steel, iron, granite, brass, mahogany, green garnet and velvet.",
                SalvageForgeBatch.NoHammerMessage(MaterialType.WhiteSapphire));
            Assert.AreEqual("you ran out of Trade Notes.", SalvageForgeBatch.OutOfNotesReason);
            Assert.AreEqual("there is no room in your pack or vault for another Hammer.", SalvageForgeBatch.NoRoomReason);
        }

        /// <summary>The station's own too-few-bags line, verbatim (it now comes from this one helper for both paths).</summary>
        [TestMethod]
        public void TooFewBags_IsTheStationsExistingLine()
        {
            Assert.AreEqual(
                "You need 7 full bags of Tiger Eye salvage to forge a hammer with your Armor Tinkering of 905; you have 3.",
                SalvageForgeBatch.TooFewBagsMessage("Tiger Eye", 7, "Armor Tinkering", 905, 3));
        }

        /// <summary>Every line at its longest plausible size stays under the client's 255-character chat limit.</summary>
        [TestMethod]
        public void EveryLine_IsUnder255Characters_AndAscii()
        {
            var longReason = "Your salvage was spent, but the Green Jade Hammer failed to appear. Contact staff.";
            var silent = SalvageForgeBatch.SilentFailureMessage("Green Jade");

            var lines = new List<string>
            {
                SalvageForgeBatch.BuildPrompt(99999, 999999, "Green Jade", 10, "Magic Item Tinkering", 9999),
                SalvageForgeBatch.Summarize(new SalvageForgeBatchResult { Count = 99999, Made = 99999, Overflowed = 99999 }, "Green Jade", 10),
                SalvageForgeBatch.Summarize(new SalvageForgeBatchResult { Count = 99999, Made = 99998, Overflowed = 99998, StopReason = longReason }, "Green Jade", 10),
                SalvageForgeBatch.Summarize(new SalvageForgeBatchResult { Count = 99999, Made = 99998, Overflowed = 99998, StopReason = silent }, "Green Jade", 10),
                SalvageForgeBatch.Summarize(new SalvageForgeBatchResult { Count = 99999, Made = 99998, Overflowed = 99998, StopReason = SalvageForgeBatch.NoRoomReason }, "Green Jade", 10),
                SalvageForgeBatch.NotEnoughNotesMessage,
                SalvageForgeBatch.TooFewBagsMessage("Green Jade", 10, "Magic Item Tinkering", 9999, 99999),
            };

            foreach (var material in Enum.GetValues(typeof(MaterialType)).Cast<MaterialType>())
                lines.Add(SalvageForgeBatch.NoHammerMessage(material));

            foreach (var line in lines)
            {
                Assert.IsTrue(line.Length < 255, $"{line.Length} chars: {line}");
                Assert.IsTrue(line.All(c => c >= 0x20 && c < 0x7F), $"non-ASCII or control character in: {line}");
            }
        }

        // ---------------- wiring pins (the consumers) ----------------

        private const string StationPath = "Source/ACE.Server/RefireStations/SalvageForgeStation.cs";
        private const string BatchPath = "Source/ACE.Server/Entity/SalvageForgeBatch.cs";
        private const string ForgePath = "Source/ACE.Server/Entity/SalvageForge.cs";

        /// <summary>
        /// The give path hands the shared loop the bag it was given, as the first target, with no count (forge all it
        /// can) - and no longer charges through RefireStationCommon.HandleGive, whose confirm would charge 5 notes for
        /// a whole batch.
        /// </summary>
        [TestMethod]
        public void Station_GiveGoesThroughTheBatch_WithTheHandedBagFirst()
        {
            var source = PooledLootSourceText.Read(StationPath);
            var give = PooledLootSourceText.MethodBody(source, "public static void HandleGive(Player player, WorldObject forge, WorldObject item)");

            StringAssert.Contains(give, "SalvageForgeBatch.RequestBatch(player, item.MaterialType.Value, requested: null, targetBagGuid: item.Guid.Full)");
            StringAssert.Contains(give, "TinkerLock.IsRefusedByStation(item)");
            StringAssert.Contains(give, "VerifyEligible(player, item, out var refusal)");
            Assert.IsFalse(source.Contains("RefireStationCommon.HandleGive"), "the station must not charge through the single-forge template any more");
            Assert.IsFalse(source.Contains("costNotes: ForgeCostNotes"), "no single-forge charge left in the station");
        }

        /// <summary>Both the batch's room check and TryForgeHammer's own selection read the one bag order.</summary>
        [TestMethod]
        public void BagSelection_ReadsTheSharedOrder_InBothPlaces()
        {
            var forge = PooledLootSourceText.Read(ForgePath);
            var tryForge = PooledLootSourceText.MethodBody(forge, "Func<WorldObject, HammerOverflowResult> overflow, out string message, out bool overflowed)");

            StringAssert.Contains(tryForge, "OrderForForge(FindFullBags(player, info.Material))");
            Assert.IsFalse(tryForge.Contains("OrderBy(wo => wo.Guid.Full)"), "the old guid-only order is gone");

            var batch = PooledLootSourceText.Read(BatchPath);
            var check = PooledLootSourceText.MethodBody(batch, "public string CheckBeforeCharge()");

            StringAssert.Contains(check, "SalvageForge.OrderForForge(SalvageForge.FindFullBags(player, info.Material))");
            StringAssert.Contains(check, "PickTarget(bags, b => b.Guid.Full, targetBagGuid)");
        }

        /// <summary>The live steps charge the station's price and forge through the overflow-aware TryForgeHammer.</summary>
        [TestMethod]
        public void LiveSteps_ChargeFiveAndForgeWithTheVaultOverflow()
        {
            var batch = PooledLootSourceText.Read(BatchPath);

            StringAssert.Contains(PooledLootSourceText.ExpressionBody(batch, "public bool TryCharge()"), "RefireStationCommon.TryCharge(player, CostNotesPerHammer)");
            Assert.AreEqual(5, SalvageForgeBatch.CostNotesPerHammer);

            var forgeOne = PooledLootSourceText.MethodBody(batch, "public SalvageForgeStepOutcome ForgeOne()");

            StringAssert.Contains(forgeOne, "overflow: hammer => DepositOverflow(player, hammer)");

            var confirm = PooledLootSourceText.MethodBody(batch, "private static void Confirm(Player player, SalvageForge.MaterialInfo info, int promptedCount, int promptedBagsPerHammer, uint? targetBagGuid)");

            StringAssert.Contains(confirm, "Math.Min(plan.Max, promptedCount)");
            StringAssert.Contains(confirm, "RunLoop(count, steps)");
        }

        /// <summary>
        /// Review fix 2: the confirm refuses, forging nothing, when the bags per Hammer rose since the prompt, and the
        /// prompt's own value is what reaches it. Review fix 3: the confirm-time busy check runs first.
        /// </summary>
        [TestMethod]
        public void Confirm_RefusesWhenBagsPerHammerRose_AndWhenBusy_BeforeAnyForging()
        {
            var batch = PooledLootSourceText.Read(BatchPath);
            var confirm = PooledLootSourceText.MethodBody(batch, "private static void Confirm(Player player, SalvageForge.MaterialInfo info, int promptedCount, int promptedBagsPerHammer, uint? targetBagGuid)");

            var busy = confirm.IndexOf("if (player.IsBusy)", StringComparison.Ordinal);
            var skill = confirm.IndexOf("if (plan.BagsPerHammer > promptedBagsPerHammer)", StringComparison.Ordinal);
            var loop = confirm.IndexOf("RunLoop(count, steps)", StringComparison.Ordinal);

            Assert.IsTrue(busy >= 0 && skill > busy && loop > skill, $"busy={busy} skill={skill} loop={loop}: both refusals must precede the loop");
            StringAssert.Contains(confirm.Substring(skill, loop - skill), "SendCraftMessage(player, SkillChangedMessage);\n                return;");
            StringAssert.Contains(confirm.Substring(busy, skill - busy), "SendCraftMessage(player, TooBusyMessage);\n                return;");

            var request = PooledLootSourceText.MethodBody(batch, "public static void RequestBatch(Player player, MaterialType material, int? requested, uint? targetBagGuid)");

            StringAssert.Contains(request, "Confirm(player, info, count, plan.BagsPerHammer, targetBagGuid)");

            Assert.AreEqual("Your tinkering skill changed since you were asked. Ask the forge again.", SalvageForgeBatch.SkillChangedMessage);
            Assert.AreEqual("You are too busy for that right now.", SalvageForgeBatch.TooBusyMessage);
        }

        /// <summary>Review fix 3: the one shared bag list skips a bag in an open trade window, and TryForgeHammer refuses a traded target before consuming.</summary>
        [TestMethod]
        public void FindFullBags_SkipsBagsInATradeWindow_AndTryForgeHammerChecksItsTarget()
        {
            var forge = PooledLootSourceText.Read(ForgePath);
            var find = PooledLootSourceText.MethodBody(forge, "public static List<WorldObject> FindFullBags(Player player, MaterialType material)");

            StringAssert.Contains(find, "!(trading && wo.IsBeingTradedOrContainsItemBeingTraded(player.ItemsInTradeWindow))");

            var tryForge = PooledLootSourceText.MethodBody(forge, "Func<WorldObject, HammerOverflowResult> overflow, out string message, out bool overflowed)");
            var guard = tryForge.IndexOf("if (!bags.Any(wo => wo.Guid == targetBag.Guid))", StringComparison.Ordinal);
            var consume = tryForge.IndexOf("TryConsumeFromInventoryWithNetworking(bag)", StringComparison.Ordinal);

            Assert.IsTrue(guard > 0 && consume > guard, $"guard={guard} consume={consume}: the target check must precede any consumption");
        }
    }
}
