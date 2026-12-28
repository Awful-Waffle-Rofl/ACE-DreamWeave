using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Common.Extensions;
using ACE.Entity.Enum;
using ACE.Server.Command.Handlers;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// /mule withdraw salvage &lt;material&gt; &lt;count|all&gt; [from &lt;owner&gt;]
    /// (Docs/MuleVendor/2026-11-28-bulk-salvage-withdraw.md, step 6): moves FULL salvage bags of one material from a
    /// vault straight into the pack, with no mule summoned.
    ///
    /// GATES, in order, each reusing an existing rule and its existing text:
    /// 1. <see cref="TrySummonMuleCore"/>: the shared vault-command cooldown and the owner-name lookup;
    /// 2. <see cref="MuleSummonHandler.TrySummonerState"/> and trading, the summon's player-state gate;
    /// 3. <see cref="MuleSummonHandler.TryGate"/>: the summon's location rule plus at least deposit access;
    /// 4. withdraw access, with PersonalVendor.TryAuthorizeWithdraw's two messages (TryWithdraw re-checks it per line);
    /// 5. the store ready.
    ///
    /// SELECTION AND CLAMPS. The store picks the full-bag lines of every weenie of the material
    /// (<see cref="AccountVaultStore.TryGetFullSalvageLines"/>), lowest workmanship first. The pure
    /// <see cref="MuleSalvageWithdrawPlanner.Plan"/> then clamps the take to the unlisted part of each line (a market
    /// listing is never closed, for owners and grantees alike), to free pack slots and to burden, so nothing is ever
    /// dropped. Burden is counted bag by bag in the order the bags are taken
    /// (<see cref="MuleSalvageWithdrawPlanner.MeasureFit"/>), because lines can differ in it.
    ///
    /// DELIVERY is one <see cref="VaultPackDelivery.WithdrawAllToPack"/> per line, which re-clamps to the unlisted amount
    /// inside the same queue work item as the withdraw and sends anything the pack refuses back to its row. The loop
    /// stops at the first line that does not deliver in full. Exactly one summary line is sent.
    /// </summary>
    partial class Player
    {
        public void HandleActionMuleWithdrawSalvage(MaterialType material, int? count, string owner)
        {
            if (!TrySummonMuleCore(owner ?? "", DateTime.UtcNow, ResolveVaultCharacter, out var storeAccountId, out var ownerName, out var failReason))
            {
                SendTransientError(failReason);
                return;
            }

            if (!MuleSummonHandler.TrySummonerState(this, out failReason))
            {
                SendTransientError(failReason);
                return;
            }

            if (IsTrading)
            {
                SendTransientError("You are too busy.");
                return;
            }

            var actor = VaultActor.From(this);
            var store = AccountVaultManager.GetStore(storeAccountId);

            if (!MuleSummonHandler.TryGate(actor, Location, store, out failReason))
            {
                SendTransientError(failReason ?? AccountVaultStore.UnavailableMessage);
                return;
            }

            if (!store.TryGetAccess(actor, out var access, out failReason))
            {
                SendTransientError(failReason ?? AccountVaultStore.UnavailableMessage);
                return;
            }

            if (access != VaultAccess.DepositWithdraw)
            {
                SendTransientError(access == VaultAccess.None
                    ? "You do not have permission to use this vault."
                    : "You do not have permission to withdraw from this vault.");
                return;
            }

            if (!store.TryCheckReady(out failReason))
            {
                SendTransientError(failReason ?? AccountVaultStore.UnavailableMessage);
                return;
            }

            var materialName = SalvageMaterialNames.DisplayName(material);

            if (!SalvageMaterialNames.TryGetBagWcid(material, out _))
            {
                SendMuleSalvageLine(MuleCommandParser.UnknownSalvageMaterialMessage(materialName));
                return;
            }

            if (!store.TryGetFullSalvageLines(material, out var lines, out failReason))
            {
                SendTransientError(failReason ?? AccountVaultStore.UnavailableMessage);
                return;
            }

            var own = storeAccountId == (Account?.AccountId ?? 0);

            if (lines.Count == 0)
            {
                SendMuleSalvageLine(MuleSalvageWithdrawPlanner.NothingToTakeMessage(own, ownerName, materialName));
                return;
            }

            if (lines.Any(l => l.Free < 0))
            {
                SendTransientError(AccountVaultStore.UnavailableMessage);
                return;
            }

            var lineShapes = lines.Select(l => (l.Count, l.Free)).ToList();

            var wanted = MuleSalvageWithdrawPlanner.Wanted(lineShapes, count);

            MuleSalvageWithdrawPlanner.MeasureFit(lines.Select(l => (l.Count, l.Free, l.Burden)).ToList(), wanted,
                GetFreeInventorySlots(), GetAvailableBurden(), out var slotFit, out var burdenFit);

            var plan = MuleSalvageWithdrawPlanner.Plan(lineShapes, slotFit, burdenFit, count);

            if (plan.Total == 0 && plan.Clamp != SalvageTakeClamp.None)
            {
                SendMuleSalvageLine(MuleSalvageWithdrawPlanner.NoRoomMessage(plan.Clamp));
                return;
            }

            var run = new SalvageWithdrawRun();

            for (var i = 0; i < lines.Count; i++)
            {
                var take = plan.Takes[i];

                if (take <= 0)
                    continue;

                var line = lines[i];

                var result = VaultPackDelivery.WithdrawAllToPack(store, line.Entry, take, line.Entry.Kind == VaultEntryKind.Ledger, this, store.SalvageUnlistedAmount);

                run.Delivered += result.Delivered.Count;

                // A listing that appeared after selection: the on-queue clamp took less than planned, and the difference
                // stays in the vault as listed. Not a stop.
                if (result.Status == VaultPackBatchStatus.Refused && result.ClampedToNothing)
                {
                    run.NewlyListed += take;
                    continue;
                }

                if (result.Requested > 0 && result.Requested < take)
                    run.NewlyListed += take - result.Requested;

                if (result.Status == VaultPackBatchStatus.AllDelivered)
                    continue;

                switch (result.Status)
                {
                    case VaultPackBatchStatus.Returned:
                        run.Stop = SalvageWithdrawStop.PackRefused;
                        break;

                    case VaultPackBatchStatus.Refused:
                        run.Stop = SalvageWithdrawStop.VaultRefused;
                        run.Refusal = result.GuardUnavailable || result.StoreUnavailable
                            ? AccountVaultStore.UnavailableMessage
                            : result.FailReason ?? AccountVaultStore.UnavailableMessage;
                        break;

                    default:
                        run.Stop = SalvageWithdrawStop.VaultError;
                        LogSalvageWithdrawError(storeAccountId, line, take, result);
                        break;
                }

                break;
            }

            if (run.Delivered > 0)
                RefreshOpenMulePanel(storeAccountId);

            if (run.Stop == SalvageWithdrawStop.VaultRefused && run.Delivered == 0)
            {
                SendTransientError(run.Refusal);
                return;
            }

            SendMuleSalvageLine(MuleSalvageWithdrawPlanner.SummaryMessage(own, ownerName, materialName, count, plan, run));
        }

        /// <summary>
        /// Refreshes the caller's OWN summoned mule for this store when its panel is open, so the counts it shows match the
        /// vault. Any other open window catches up through its ordinary staleness check on its next action.
        /// </summary>
        private void RefreshOpenMulePanel(uint storeAccountId)
        {
            var vendor = CurrentSummonedVendor;

            if (vendor == null || vendor.IsDestroyed || LastOpenedContainerId != vendor.Guid)
                return;

            if (vendor.Store == null || vendor.Store.AccountId != storeAccountId)
                return;

            RefreshMuleVendorView(vendor, out _);
        }

        private void SendMuleSalvageLine(string message)
        {
            Session.Network.EnqueueSend(new GameMessageSystemChat(message, ChatMessageType.System));
        }

        private void LogSalvageWithdrawError(uint storeAccountId, VaultSalvageLine line, int take, VaultPackBatchResult result)
        {
            var returns = string.Join(", ", result.Returns.Select(r => $"0x{r.Item?.Guid.Full:X8}={r.Outcome}{(r.Thrown != null ? " (" + r.Thrown.GetFullMessage() + ")" : "")}"));

            log.Error($"[VAULT] {Name} (0x{Guid.Full:X8}): /mule withdraw salvage on account {storeAccountId}, wcid {line.Entry.Wcid}, line {line.SortKey}: status {result.Status} after asking for {take} ({result.Requested} after the clamp); "
                + $"delivered {result.Delivered.Count}; returns [{returns}]"
                + (result.WithdrawException != null ? $"; withdraw threw: {result.WithdrawException.GetFullMessage()}" : "")
                + (result.DeliverException != null ? $"; pack delivery of 0x{result.DeliverThrewItem?.Guid.Full:X8} threw (state unknown, not returned): {result.DeliverException.GetFullMessage()}" : "")
                + ". Reconcile against account_vault_log.");
        }
    }

    /// <summary>Why the take was cut below what the player asked for and the unlisted vault could supply.</summary>
    internal enum SalvageTakeClamp
    {
        None,
        PackSlots,
        Burden,
    }

    /// <summary>The planner's answer: how many bags to take from each line, and why it is not more.</summary>
    internal sealed class SalvageTakePlan
    {
        /// <summary>Bags to take from each line, index for index with the planner's input.</summary>
        public IReadOnlyList<int> Takes { get; internal set; }

        /// <summary>The sum of <see cref="Takes"/>.</summary>
        public int Total { get; internal set; }

        /// <summary>Full bags on every line, listed or not.</summary>
        public int Held { get; internal set; }

        /// <summary>Full bags that can be taken without closing a listing.</summary>
        public int Unlisted { get; internal set; }

        /// <summary><see cref="Held"/> minus <see cref="Unlisted"/>.</summary>
        public int Listed => Held - Unlisted;

        /// <summary>min(requested, Unlisted): what the player would get with unlimited room.</summary>
        public int Wanted { get; internal set; }

        public SalvageTakeClamp Clamp { get; internal set; }
    }

    internal enum SalvageWithdrawStop
    {
        /// <summary>Every planned line delivered in full.</summary>
        None,

        /// <summary>The pack refused an object the capacity check expected to fit; it went back to the vault.</summary>
        PackRefused,

        /// <summary>The vault refused a line cleanly; nothing on that line moved.</summary>
        VaultRefused,

        /// <summary>A throw or a refused return: the vault's state needs checking.</summary>
        VaultError,
    }

    /// <summary>What the delivery loop actually did. Mutable, filled in by the loop.</summary>
    internal sealed class SalvageWithdrawRun
    {
        public int Delivered;

        /// <summary>Bags the planner meant to take that a listing created after selection kept in the vault.</summary>
        public int NewlyListed;

        public SalvageWithdrawStop Stop;

        public string Refusal;
    }

    /// <summary>
    /// The pure half of /mule withdraw salvage: the take planner and every player-facing line, with no Player and no
    /// store, so tests can pin both. The text is the design's, verbatim (all ASCII, each line under 255 characters).
    /// </summary>
    internal static class MuleSalvageWithdrawPlanner
    {
        /// <summary>min(requested, unlisted): requested null means "all". A negative Free counts as nothing.</summary>
        public static int Wanted(IReadOnlyList<(int Count, int Free)> lines, int? requested)
        {
            var unlisted = Unlisted(lines);

            return requested == null ? unlisted : Math.Min(Math.Max(requested.Value, 0), unlisted);
        }

        private static int Unlisted(IReadOnlyList<(int Count, int Free)> lines)
        {
            long sum = 0;

            foreach (var (lineCount, free) in lines)
                sum += Math.Clamp(free, 0, Math.Max(lineCount, 0));

            return (int)Math.Min(sum, int.MaxValue);
        }

        /// <summary>
        /// How many of the first <paramref name="upTo"/> bags fit by free slots and by burden. "First" is the order
        /// <see cref="Plan"/> takes them: line by line, each line's unlisted bags. One bag costs one slot and its own
        /// line's burden, so a heavier weenie later in the order is counted at its own weight.
        /// </summary>
        public static void MeasureFit(IReadOnlyList<(int Count, int Free, int Burden)> lines, int upTo, int freeSlots, int availableBurden,
            out int slotFit, out int burdenFit)
        {
            upTo = Math.Max(upTo, 0);
            slotFit = Math.Min(upTo, Math.Max(freeSlots, 0));
            burdenFit = upTo;

            long left = availableBurden;
            var bags = 0;

            foreach (var (lineCount, free, burden) in lines)
            {
                var onLine = Math.Min(Math.Clamp(free, 0, Math.Max(lineCount, 0)), upTo - bags);

                if (onLine <= 0)
                    continue;

                var fit = burden > 0 ? Math.Max(left / burden, 0) : (left >= 0 ? onLine : 0);

                if (fit < onLine)
                {
                    burdenFit = bags + (int)fit;
                    return;
                }

                left -= (long)onLine * burden;
                bags += onLine;
            }
        }

        /// <summary>
        /// Fills the take line by line, in the given order (the store's: lowest workmanship first), never above a line's
        /// <c>Free</c> amount, and never above min(<paramref name="slotFit"/>, <paramref name="burdenFit"/>) in total.
        /// </summary>
        public static SalvageTakePlan Plan(IReadOnlyList<(int Count, int Free)> lines, int slotFit, int burdenFit, int? requested)
        {
            long held = 0;

            foreach (var (lineCount, _) in lines)
                held += Math.Max(lineCount, 0);

            var unlisted = Unlisted(lines);
            var wanted = Wanted(lines, requested);
            var capacity = Math.Max(Math.Min(slotFit, burdenFit), 0);
            var total = Math.Min(wanted, capacity);

            var clamp = SalvageTakeClamp.None;

            if (total < wanted)
                clamp = slotFit <= burdenFit ? SalvageTakeClamp.PackSlots : SalvageTakeClamp.Burden;

            var takes = new int[lines.Count];
            var left = total;

            for (var i = 0; i < lines.Count && left > 0; i++)
            {
                var free = Math.Clamp(lines[i].Free, 0, Math.Max(lines[i].Count, 0));
                var take = Math.Min(free, left);

                takes[i] = take;
                left -= take;
            }

            return new SalvageTakePlan
            {
                Takes = takes,
                Total = total,
                Held = (int)Math.Min(held, int.MaxValue),
                Unlisted = unlisted,
                Wanted = wanted,
                Clamp = clamp,
            };
        }

        public static string NothingToTakeMessage(bool own, string ownerName, string material) =>
            $"{(own ? "Your" : ownerName + "'s")} vault holds no full bags of {material} salvage.";

        public static string NoRoomMessage(SalvageTakeClamp clamp) =>
            clamp == SalvageTakeClamp.Burden
                ? "You cannot carry any more salvage bags."
                : "Your pack has no room for more salvage bags.";

        public static string VaultErrorMessage(int delivered) =>
            $"A vault error interrupted the withdrawal after {delivered} bags. Please contact staff - this may need manual correction.";

        public static string RefusedPartwayMessage(int delivered, int planned, string material, string reason) =>
            $"Withdrew {delivered} of {planned} full bags of {material} salvage, then the vault refused: {reason}";

        /// <summary>The one summary line for a run that got past selection.</summary>
        public static string SummaryMessage(bool own, string ownerName, string material, int? requested, SalvageTakePlan plan, SalvageWithdrawRun run)
        {
            var k = run.Delivered;

            if (run.Stop == SalvageWithdrawStop.VaultError)
                return VaultErrorMessage(k);

            if (run.Stop == SalvageWithdrawStop.VaultRefused)
                return RefusedPartwayMessage(k, plan.Total, material, run.Refusal ?? AccountVaultStore.UnavailableMessage);

            var text = $"Withdrew {k} full bag{(k == 1 ? "" : "s")} of {material} salvage from {(own ? "your vault" : ownerName + "'s vault")}.";

            var unlistedLeft = plan.Unlisted - run.NewlyListed - k;

            if ((plan.Clamp != SalvageTakeClamp.None || run.Stop == SalvageWithdrawStop.PackRefused) && unlistedLeft > 0)
                text += $" Your pack is full; {unlistedLeft} more remain in the vault.";

            var listed = plan.Listed + run.NewlyListed;

            if (listed > 0 && (requested == null || requested.Value > plan.Unlisted - run.NewlyListed))
                text += $" {listed} more are listed on the market and stay in the vault.";

            if (requested != null && requested.Value > plan.Held)
                text += $" The vault held only {plan.Held}.";

            return text;
        }
    }
}
