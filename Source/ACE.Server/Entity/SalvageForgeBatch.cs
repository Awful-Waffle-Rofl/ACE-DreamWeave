using System;
using System.Collections.Generic;
using System.Linq;

using log4net;

using ACE.Entity.Enum;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.RefireStations;
using ACE.Server.WorldObjects;

namespace ACE.Server.Entity
{
    /// <summary>What one pass of <see cref="SalvageForgeBatch.RunLoop"/> did. Data only; wording is <see cref="SalvageForgeBatch.Summarize"/>'s.</summary>
    internal sealed class SalvageForgeBatchResult
    {
        /// <summary>How many Hammers the loop was asked for (the prompted count, capped by the confirm-time plan).</summary>
        public int Count { get; set; }

        /// <summary>Hammers forged, in the pack or the vault.</summary>
        public int Made { get; set; }

        /// <summary>Of <see cref="Made"/>, how many went to the vault because the pack refused them.</summary>
        public int Overflowed { get; set; }

        /// <summary>How many times the per-Hammer charge succeeded. Always Made, or Made + 1 when a forge failed after its charge.</summary>
        public int Charges { get; set; }

        /// <summary>Null when every Hammer was made; otherwise the reason the loop stopped, as player-facing text.</summary>
        public string StopReason { get; set; }
    }

    /// <summary>One forge attempt as <see cref="SalvageForgeBatch.IForgeSteps.ForgeOne"/> reports it.</summary>
    internal readonly struct SalvageForgeStepOutcome
    {
        public SalvageForgeStepOutcome(bool forged, bool overflowed, string failMessage)
        {
            Forged = forged;
            Overflowed = overflowed;
            FailMessage = failMessage;
        }

        public bool Forged { get; }

        public bool Overflowed { get; }

        /// <summary>The player-facing reason when <see cref="Forged"/> is false.</summary>
        public string FailMessage { get; }
    }

    /// <summary>
    /// Batch Hammer forging (Docs/MuleVendor/2026-11-28-bulk-salvage-withdraw.md, Part B): one confirmation forges
    /// up to N Hammers of one material from full salvage bags in the player's pack. Shared by /forge
    /// (Player.HandleActionForge) and the Salvage Forge NPC's give path (SalvageForgeStation.HandleGive), so the two
    /// cannot drift on price, bag order or failure handling.
    ///
    /// PRICE AND BAGS ARE UNCHANGED. Each Hammer costs <see cref="CostNotesPerHammer"/> Trade Notes and
    /// <see cref="SalvageForge.BagsRequired(int)"/> full bags at the player's current skill, exactly what one give
    /// to the Salvage Forge has always cost. The bags are spent by the SHARED SalvageForge.TryForgeHammer, lowest
    /// workmanship first (owner ruling 2026-11-28).
    ///
    /// CHARGE PER HAMMER, INSIDE THE LOOP (design option B1). There is no up-front charge and no refund path: the
    /// loop charges, then forges, then moves on, and stops at the first failure of either. Notes charged therefore
    /// equal Hammers attempted - Made, plus at most one forge that failed after its charge, which is the same
    /// per-Hammer risk a single give has always carried. <see cref="RunLoop"/> is the whole rule and is driven over
    /// <see cref="IForgeSteps"/> so a test needs no Player.
    ///
    /// PACK FIRST, THEN THE PLAYER'S OWN VAULT. Before charging for a Hammer the loop asks whether the pack would take
    /// it once that Hammer's bags are gone (ItemsToReceive, crediting the outgoing bags). If not, the player's own
    /// vault must be ready and have room, or the loop stops BEFORE charging. A Hammer the pack then refuses goes to
    /// the vault through <see cref="VaultPackDeposit.DepositAndDispose"/>, the same deposit contract /facet uses.
    /// Overflow is close to unreachable - each Hammer frees seven or more bag slots and their burden - so this is
    /// defence, not a feature anyone is expected to see.
    ///
    /// The loop runs to completion inside one confirmation callback on the world thread, so the bag count can only
    /// change through the loop's own consumption. A PvP template's Yes is refused centrally by ConfirmationManager.
    /// </summary>
    public static class SalvageForgeBatch
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>Trade Notes per Hammer: the Salvage Forge's own price, never a second copy of it.</summary>
        public const int CostNotesPerHammer = SalvageForgeStation.ForgeCostNotes;

        // "(250,000)" is the Trade Note item's own display name, a literal, as in every RefireStation's text.
        internal static readonly string NotEnoughNotesMessage =
            $"You need {CostNotesPerHammer} Trade Notes (250,000) per Hammer, in your pack or as {SalvageForgeStation.ForgeCostPyreals:N0} banked pyreals.";

        internal const string OutOfNotesReason = "you ran out of Trade Notes.";

        internal const string NoRoomReason = "there is no room in your pack or vault for another Hammer.";

        internal const string TooBusyMessage = "You are too busy for that right now.";

        internal const string SkillChangedMessage = "Your tinkering skill changed since you were asked. Ask the forge again.";

        internal const string ForgeableList = "tiger eye, obsidian, tourmaline, amethyst, serpentine, green jade, steel, iron, granite, brass, mahogany, green garnet and velvet";

        /// <summary>The refusal for a material that parses but has no Hammer.</summary>
        internal static string NoHammerMessage(MaterialType material) =>
            $"There is no Hammer for {SalvageMaterialNames.DisplayName(material)} salvage. Hammers exist for {ForgeableList}.";

        /// <summary>The Salvage Forge's existing too-few-bags line, verbatim (SalvageForgeStation.VerifyEligible uses this too).</summary>
        internal static string TooFewBagsMessage(string materialName, int required, string skillName, uint skill, int have) =>
            $"You need {required} full bags of {materialName} salvage to forge a hammer with your {skillName} of {skill}; you have {have}.";

        /// <summary>The Salvage Forge's existing fallback for a forge that failed without a message of its own.</summary>
        internal static string SilentFailureMessage(string materialName) =>
            $"Something went wrong forging the {materialName} Hammer. Contact staff if any salvage was lost - your Trade Notes were already spent.";

        // ---------------- pure planning and text ----------------

        /// <summary>
        /// How many Hammers the bags and the notes both cover. Zero when either input cannot pay for one, including a
        /// non-positive bags-per-Hammer or note cost (malformed input, refused rather than divided by).
        /// </summary>
        public static int MaxHammers(int fullBags, int bagsPerHammer, long notesAvailable, int costNotes)
        {
            if (fullBags <= 0 || bagsPerHammer <= 0 || notesAvailable <= 0 || costNotes <= 0)
                return 0;

            var byBags = fullBags / bagsPerHammer;
            var byNotes = notesAvailable / costNotes;

            return (int)Math.Min(byBags, byNotes);
        }

        /// <summary>The count to prompt for: everything for "all" (null), else the request capped at what the player can pay for.</summary>
        public static int PromptCount(int maxHammers, int? requested)
        {
            if (maxHammers <= 0)
                return 0;

            return requested.HasValue ? Math.Min(maxHammers, Math.Max(1, requested.Value)) : maxHammers;
        }

        /// <summary>The one confirmation prompt. The leading sentence appears only when a numbered request was cut down.</summary>
        internal static string BuildPrompt(int count, int? requested, string materialName, int bagsPerHammer, string skillName, uint skill)
        {
            var prefix = requested.HasValue && count < requested.Value
                ? $"You have enough for {count} of the {requested.Value} you asked for. "
                : "";

            return $"{prefix}Forge {count} {materialName} Hammer{(count == 1 ? "" : "s")}? This takes {count * bagsPerHammer} full bags of {materialName} salvage " +
                   $"from your pack ({bagsPerHammer} per Hammer at {skillName} {skill}) and {count * CostNotesPerHammer} Trade Notes (250,000).";
        }

        /// <summary>The one summary line a batch sends, whatever happened.</summary>
        internal static string Summarize(SalvageForgeBatchResult result, string materialName, int bagsPerHammer)
        {
            var overflow = result.Overflowed > 0
                ? $" Your pack was full, so {result.Overflowed} {materialName} Hammer{(result.Overflowed == 1 ? "" : "s")} went to your vault."
                : "";

            if (result.StopReason != null)
                return $"Forging stopped after {result.Made} of {result.Count} Hammers: {result.StopReason}{overflow}";

            return $"You forge {result.Made} {materialName} Hammer{(result.Made == 1 ? "" : "s")} from {result.Made * bagsPerHammer} full bags of {materialName} salvage " +
                   $"for {result.Made * CostNotesPerHammer} Trade Notes.{overflow}";
        }

        /// <summary>
        /// The bag a Hammer starts from: the preferred one (the bag handed to the Salvage Forge) while it is still among
        /// <paramref name="ordered"/>, else the first, which is the lowest-workmanship bag. Null for an empty list.
        /// </summary>
        internal static T PickTarget<T>(IReadOnlyList<T> ordered, Func<T, uint> guid, uint? preferred) where T : class
        {
            if (ordered == null || ordered.Count == 0)
                return null;

            if (preferred.HasValue)
            {
                var match = ordered.FirstOrDefault(b => guid(b) == preferred.Value);

                if (match != null)
                    return match;
            }

            return ordered[0];
        }

        // ---------------- the loop ----------------

        /// <summary>The three Player-bound steps of one Hammer, so <see cref="RunLoop"/> is testable without a Player.</summary>
        internal interface IForgeSteps
        {
            /// <summary>Null when the next Hammer may be charged for; otherwise the player-facing reason it may not. Never charges.</summary>
            string CheckBeforeCharge();

            /// <summary>Charges one Hammer's notes. False charges nothing.</summary>
            bool TryCharge();

            /// <summary>Forges one Hammer from bags already confirmed by <see cref="CheckBeforeCharge"/>.</summary>
            SalvageForgeStepOutcome ForgeOne();
        }

        /// <summary>
        /// Up to <paramref name="count"/> Hammers: per Hammer, the pre-charge check, the charge, then the forge, stopping at
        /// the FIRST failure of any of the three. A check that refuses stops with nothing charged for that Hammer; a
        /// charge that fails stops with nothing spent for it; a forge that fails stops after its charge, which is the
        /// one charge that does not become a Hammer.
        /// </summary>
        internal static SalvageForgeBatchResult RunLoop(int count, IForgeSteps steps)
        {
            var result = new SalvageForgeBatchResult { Count = Math.Max(0, count) };

            for (var i = 0; i < result.Count; i++)
            {
                var blocked = steps.CheckBeforeCharge();

                if (blocked != null)
                {
                    result.StopReason = blocked;
                    break;
                }

                if (!steps.TryCharge())
                {
                    result.StopReason = OutOfNotesReason;
                    break;
                }

                result.Charges++;

                var outcome = steps.ForgeOne();

                if (!outcome.Forged)
                {
                    result.StopReason = outcome.FailMessage;
                    break;
                }

                result.Made++;

                if (outcome.Overflowed)
                    result.Overflowed++;
            }

            return result;
        }

        // ---------------- live entry (needs a Player) ----------------

        /// <summary>What the player can forge right now. Read at prompt time and again on confirmation.</summary>
        private sealed class Plan
        {
            public int BagsPerHammer;
            public uint Skill;
            public int FullBags;
            public long Notes;
            public int Max;
        }

        private static Plan Read(Player player, SalvageForge.MaterialInfo info)
        {
            var skill = player.GetCreatureSkill(info.Skill).Current;
            var per = SalvageForge.BagsRequired((int)skill);
            var bags = SalvageForge.CountFullBags(player, info.Material);
            var notes = player.GetNumInventoryItemsOfWCID(Player.MmdWcid) + player.GetBankedAlternateCurrency(Player.MmdWcid);

            return new Plan
            {
                BagsPerHammer = per,
                Skill = skill,
                FullBags = bags,
                Notes = notes,
                Max = MaxHammers(bags, per, notes, CostNotesPerHammer),
            };
        }

        /// <summary>Null when at least one Hammer can be forged; otherwise the refusal, bags before notes.</summary>
        private static string Refusal(Plan plan, SalvageForge.MaterialInfo info)
        {
            if (plan.FullBags < plan.BagsPerHammer)
                return TooFewBagsMessage(info.DisplayName, plan.BagsPerHammer, SalvageForge.SkillName(info.Skill), plan.Skill, plan.FullBags);

            if (plan.Max <= 0)
                return NotEnoughNotesMessage;

            return null;
        }

        /// <summary>
        /// Asks one confirmation to forge up to <paramref name="requested"/> Hammers (null: as many as possible) of
        /// <paramref name="material"/>. <paramref name="targetBagGuid"/> is the bag handed to the Salvage Forge, spent
        /// first while it is still in the pack; null (/forge) starts from the lowest-workmanship eligible bag.
        /// </summary>
        public static void RequestBatch(Player player, MaterialType material, int? requested, uint? targetBagGuid)
        {
            if (player == null)
                return;

            if (!SalvageForge.MaterialTable.TryGetValue(material, out var info))
            {
                RefireStationCommon.SendCraftMessage(player, NoHammerMessage(material));
                return;
            }

            var plan = Read(player, info);
            var refusal = Refusal(plan, info);

            if (refusal != null)
            {
                RefireStationCommon.SendCraftMessage(player, refusal);
                return;
            }

            var count = PromptCount(plan.Max, requested);
            var prompt = BuildPrompt(count, requested, info.DisplayName, plan.BagsPerHammer, SalvageForge.SkillName(info.Skill), plan.Skill);

            if (!player.ConfirmationManager.EnqueueSend(new Confirmation_Custom(player.Guid, () => Confirm(player, info, count, plan.BagsPerHammer, targetBagGuid)), prompt))
                player.SendWeenieError(WeenieError.ConfirmationInProgress);
        }

        private static void Confirm(Player player, SalvageForge.MaterialInfo info, int promptedCount, int promptedBagsPerHammer, uint? targetBagGuid)
        {
            // The old give path's confirm-time busy check, kept for both entry points.
            if (player.IsBusy)
            {
                RefireStationCommon.SendCraftMessage(player, TooBusyMessage);
                return;
            }

            // The dialog gave the player time to move, spend or drop bags and notes, so everything is read again and the
            // count can only shrink from what they agreed to.
            var plan = Read(player, info);
            var refusal = Refusal(plan, info);

            if (refusal != null)
            {
                RefireStationCommon.SendCraftMessage(player, refusal);
                return;
            }

            // Nor may the bags per Hammer grow: a skill that dropped during the dialog would otherwise spend more bags than
            // the prompt stated. A skill that rose only makes each Hammer cheaper, which the player can only welcome.
            if (plan.BagsPerHammer > promptedBagsPerHammer)
            {
                RefireStationCommon.SendCraftMessage(player, SkillChangedMessage);
                return;
            }

            var count = Math.Min(plan.Max, promptedCount);
            var steps = new PlayerForgeSteps(player, info, plan.BagsPerHammer, targetBagGuid);
            var result = RunLoop(count, steps);

            if (result.Charges != result.Made)
                log.Warn($"[FORGE] {player.Name} (0x{player.Guid.Full:X8}): {info.DisplayName} batch charged {result.Charges} Hammers and made {result.Made}: {result.StopReason}");

            RefireStationCommon.SendCraftMessage(player, Summarize(result, info.DisplayName, plan.BagsPerHammer));
        }

        /// <summary>The production <see cref="IForgeSteps"/>, over a live Player.</summary>
        private sealed class PlayerForgeSteps : IForgeSteps
        {
            private readonly Player player;
            private readonly SalvageForge.MaterialInfo info;
            private readonly int bagsPerHammer;
            private uint? targetBagGuid;
            private WorldObject nextTarget;

            public PlayerForgeSteps(Player player, SalvageForge.MaterialInfo info, int bagsPerHammer, uint? targetBagGuid)
            {
                this.player = player;
                this.info = info;
                this.bagsPerHammer = bagsPerHammer;
                this.targetBagGuid = targetBagGuid;
            }

            public string CheckBeforeCharge()
            {
                nextTarget = null;

                var bags = SalvageForge.OrderForForge(SalvageForge.FindFullBags(player, info.Material));

                if (bags.Count < bagsPerHammer)
                {
                    var skill = player.GetCreatureSkill(info.Skill).Current;
                    return TooFewBagsMessage(info.DisplayName, bagsPerHammer, SalvageForge.SkillName(info.Skill), skill, bags.Count);
                }

                var target = PickTarget(bags, b => b.Guid.Full, targetBagGuid);

                // The same selection TryForgeHammer makes: the target, then the lowest-workmanship others.
                var outgoing = new List<WorldObject> { target };
                outgoing.AddRange(bags.Where(b => b.Guid != target.Guid).Take(bagsPerHammer - 1));

                var receive = new ItemsToReceive(player);

                foreach (var bag in outgoing)
                    receive.CreditOutgoing(bag, bag.StackSize ?? 1);

                receive.Add(info.HammerWcid, 1);

                if (receive.PlayerExceedsLimits && !OwnVaultHasRoom(player))
                    return NoRoomReason;

                nextTarget = target;
                return null;
            }

            public bool TryCharge() => RefireStationCommon.TryCharge(player, CostNotesPerHammer);

            public SalvageForgeStepOutcome ForgeOne()
            {
                if (nextTarget == null)
                    return new SalvageForgeStepOutcome(false, false, SilentFailureMessage(info.DisplayName));

                var forged = SalvageForge.TryForgeHammer(player, nextTarget, info, bagsPerHammer, afterBagsConsumed: null,
                                                         overflow: hammer => DepositOverflow(player, hammer), out var message, out var overflowed);

                // The handed-over bag is spent on the first Hammer; later Hammers start from the lowest-workmanship bag.
                targetBagGuid = null;
                nextTarget = null;

                return forged
                    ? new SalvageForgeStepOutcome(true, overflowed, null)
                    : new SalvageForgeStepOutcome(false, false, message ?? SilentFailureMessage(info.DisplayName));
            }
        }

        // ---------------- vault overflow ----------------

        private static bool OwnVaultHasRoom(Player player)
        {
            var store = AccountVaultManager.GetStore(player.Account?.AccountId ?? 0);

            return store != null && store.TryCheckReady(out _) && store.HasRoomFor(1);
        }

        private static SalvageForge.HammerOverflowResult DepositOverflow(Player player, WorldObject hammer)
        {
            var accountId = player.Account?.AccountId ?? 0;
            var store = AccountVaultManager.GetStore(accountId);

            if (store == null || !store.TryCheckReady(out _))
                return SalvageForge.HammerOverflowResult.NotTaken;

            var result = DepositOverflowCore(store, () => AccountVaultManager.GetStore(accountId), hammer, VaultActor.From(player));

            if (result == SalvageForge.HammerOverflowResult.Deposited)
                log.Info($"[FORGE] {player.Name} (0x{player.Guid.Full:X8}): pack full, forged {hammer.Name} 0x{hammer.Guid.Full:X8} deposited to account {accountId}'s vault.");

            return result;
        }

        /// <summary>
        /// Deposits a freshly forged Hammer the pack refused into the vault, through
        /// <see cref="VaultPackDeposit.DepositAndDispose"/>. The Hammer was never in the pack and never saved, so the
        /// detach is a no-op that always succeeds, there are no detach saves to flush, and the hand-back answers
        /// false: TryForgeHammer, not the deposit helper, decides what happens to a Hammer the vault did not take.
        ///
        /// Deposited means the vault owns it. A provable refusal (HandBackFailed with Commit None, which is how a refused
        /// item reads when the hand-back declines) is NotTaken, so the caller may destroy it. Every other status - HandBackFailed with
        /// any other commit, Withheld after a throw, or a Hammer somehow still parented - is Unknown, and the caller must not destroy it.
        /// </summary>
        internal static SalvageForge.HammerOverflowResult DepositOverflowCore(AccountVaultStore store, Func<AccountVaultStore> refetchStore, WorldObject hammer, VaultActor actor)
        {
            var result = VaultPackDeposit.DepositAndDispose(store, refetchStore, new[] { hammer }, actor,
                detach: _ => true,
                flushDetachSaves: null,
                handBack: _ => false);

            var item = result.Items.Count > 0 ? result.Items[0] : null;

            switch (item?.Status)
            {
                case VaultPackDepositStatus.Deposited:
                    return SalvageForge.HammerOverflowResult.Deposited;

                // A refusal is only PROVABLE when the commit is None: a credit that failed partway hands the item back
                // with Commit Unknown, and the vault may already hold it then.
                case VaultPackDepositStatus.HandBackFailed when item.Commit == VaultDepositCommit.None:
                case VaultPackDepositStatus.NotDetached:
                    return SalvageForge.HammerOverflowResult.NotTaken;

                default:
                    if (item != null)
                        log.Error($"[FORGE] vault overflow of 0x{hammer?.Guid.Full ?? 0:X8} ({hammer?.Name}) for account {actor.AccountId} ended {item.Status} (commit {item.Commit}): {item.FailReason} {result.Thrown}");

                    return SalvageForge.HammerOverflowResult.Unknown;
            }
        }
    }
}
