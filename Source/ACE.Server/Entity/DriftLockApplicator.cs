using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity.Actions;
using ACE.Server.EquipmentMods;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WeaponMods;
using ACE.Server.WorldObjects;

namespace ACE.Server.Entity
{
    /// <summary>
    /// The Drift Lock (docs/superpowers/specs/2026-12-06-skeleton-vault-drift-lock-design.md). Used on a weapon, armor piece or aspected
    /// jewelry in the player's pack, it permanently locks the item's strongest modifier (a tie is split at random) and is consumed.
    /// Keyed on the PROPERTY a Gem carries (PropertyBool.DriftLockItem), never on a wcid. The flow mirrors
    /// <see cref="JewelryAspectApplicator"/> minus the imbue risk: no skill gate and no destroy roll.
    /// </summary>
    public static class DriftLockApplicator
    {
        public const string RefusalWrongType = "The Drift Lock can only be used on weapons, armor and aspected jewelry.";
        public const string RefusalNotInPack = "The item must be in your pack, not worn.";

        public static string RefusalAlreadyLocked(WorldObject target) => $"Your {target.Name} already holds a Drift Lock.";
        public static string RefusalSealed(WorldObject target) => $"Your {target.Name} cannot be altered.";
        public static string RefusalNothingToLock(WorldObject target) => $"Your {target.Name} has no modifiers to lock.";

        /// <summary>Target-state check: null when the target can take a lock, else the refusal line. Order: type, already locked, sealed weapon, nothing to lock.</summary>
        public static string Verify(WorldObject target)
        {
            var isWeapon = WeaponClassifier.Classify(target) != WeaponClass.None;

            if (!JewelryAspectMath.IsAspectablePiece(target) && !isWeapon && !EquipmentModManager.IsEligibleTarget(target))
                return RefusalWrongType;

            if (DriftLock.HasLock(target))
                return RefusalAlreadyLocked(target);

            var candidates = DriftLock.Candidates(target);

            if (candidates.Count == 0)
            {
                if ((isWeapon && DriftLock.WeaponSealed(target)) || (!isWeapon && EquipmentModManager.IsEligibleTarget(target) && DriftLock.ArmorSealed(target)))
                    return RefusalSealed(target);

                return RefusalNothingToLock(target);
            }

            return null;
        }

        /// <summary>Picks the mod to lock: the top score, ties split by <paramref name="next"/>. Null when there is nothing to lock.</summary>
        public static DriftLockCandidate? Choose(WorldObject target, Func<int, int> next) =>
            DriftLock.Pick(DriftLock.Candidates(target), next);

        /// <summary>Writes the lock. Callers verify first; this does not re-check.</summary>
        public static void ApplyTo(WorldObject target, DriftLockCandidate candidate) => DriftLock.Write(target, candidate);

        public static string GetConfirmationText(WorldObject target, IReadOnlyList<DriftLockCandidate> topTied)
        {
            var mod = topTied.Count == 1
                ? topTied[0].DisplayName
                : "one of: " + string.Join(", ", topTied.Select(c => c.DisplayName));

            return $"Use the Drift Lock on your {target.Name}? It will permanently lock {mod}. This cannot be undone.";
        }

        public static string GetSuccessText(WorldObject target, DriftLockCandidate c)
        {
            return c.Family == DriftLockFamily.JewelryAspect
                ? $"The Drift Lock seals the {c.DisplayName} aspect on your {target.Name}."
                : $"The Drift Lock seals {c.DisplayName} on your {target.Name}.";
        }

        /// <summary>Player-level checks shared by the first pass and the confirmed re-entry.</summary>
        private static WeenieError VerifyUseRequirements(Player player, WorldObject source, WorldObject target)
        {
            if (source == null || target == null)
                return WeenieError.YouDoNotPassCraftingRequirements;

            if (source == target)
            {
                player.SendTransientError($"You can't use the {source.Name} on itself.");
                return WeenieError.YouDoNotPassCraftingRequirements;
            }

            if (GreenJadeManager.InTradeWindow(player, source, target))
                return WeenieError.TradeItemBeingTraded;

            if (!DriftLock.IsDriftLockItem(source))
                return WeenieError.YouDoNotPassCraftingRequirements;

            if (!GreenJadeManager.InMyInventory(player, source))
                return WeenieError.YouDoNotPassCraftingRequirements;

            if (TinkerLock.IsRefused(source, target))
            {
                player.SendTransientError(TinkerLock.RefusalMessage(source, target));
                return WeenieError.YouDoNotPassCraftingRequirements;
            }

            // the target must be in the pack and not worn
            if (GreenJadeManager.TargetInventoryRefusal(player, target) != null)
            {
                player.SendTransientError(RefusalNotInPack);
                return WeenieError.YouDoNotPassCraftingRequirements;
            }

            var refusal = Verify(target);
            if (refusal != null)
            {
                player.SendTransientError(refusal);
                return WeenieError.YouDoNotPassCraftingRequirements;
            }

            return WeenieError.None;
        }

        public static void UseObjectOnTarget(Player player, WorldObject source, WorldObject target, bool confirmed = false)
        {
            // Mule (WaffleACE): a mule cannot craft or tinker; the gem reaches here from Gem.cs, not RecipeManager
            if (player.MuleBlocked(MuleAction.Craft))
            {
                player.SendUseDoneEvent();
                return;
            }

            if (player.IsBusy)
            {
                player.SendUseDoneEvent(WeenieError.YoureTooBusy);
                return;
            }

            var allowCraftInCombat = PropertyManager.GetBool("allow_combat_mode_crafting").Item;

            if (!allowCraftInCombat && player.CombatMode != CombatMode.NonCombat)
            {
                player.SendUseDoneEvent(WeenieError.YouMustBeInPeaceModeToTrade);
                return;
            }

            var useError = VerifyUseRequirements(player, source, target);
            if (useError != WeenieError.None)
            {
                player.SendUseDoneEvent(useError);
                return;
            }

            if (!confirmed)
            {
                var topTied = DriftLock.TopTied(DriftLock.Candidates(target));

                if (!player.ConfirmationManager.EnqueueSend(new Confirmation_DriftLock(player.Guid, source.Guid, target.Guid), GetConfirmationText(target, topTied)))
                {
                    player.SendUseDoneEvent(WeenieError.ConfirmationInProgress);
                    return;
                }

                player.SendUseDoneEvent();
                return;
            }

            var motionCommand = MotionCommand.ClapHands;

            var actionChain = new ActionChain();
            var nextUseTime = 0.0f;

            player.IsBusy = true;

            if (allowCraftInCombat && player.CombatMode != CombatMode.NonCombat)
            {
                var stanceTime = player.SetCombatMode(CombatMode.NonCombat);
                actionChain.AddDelaySeconds(stanceTime);

                nextUseTime += stanceTime;
            }

            var currentStance = player.CurrentMotionState.Stance;
            var clapTime = Physics.Animation.MotionTable.GetAnimationLength(player.MotionTableId, currentStance, motionCommand);

            actionChain.AddAction(player, () => player.SendMotionAsCommands(motionCommand, currentStance));
            actionChain.AddDelaySeconds(clapTime);

            nextUseTime += clapTime;

            actionChain.AddAction(player, () =>
            {
                // re-verify: the player had a dialog and an animation's worth of time to equip or destroy either item
                if (player.MuleBlocked(MuleAction.Craft))
                {
                    player.SendUseDoneEvent();
                    return;
                }

                var reverifyError = VerifyUseRequirements(player, source, target);
                if (reverifyError != WeenieError.None)
                {
                    player.SendUseDoneEvent(reverifyError);
                    return;
                }

                Apply(player, source, target);
            });

            actionChain.AddAction(player, () => player.IsBusy = false);

            actionChain.EnqueueChain();

            player.NextUseTime = DateTime.UtcNow.AddSeconds(nextUseTime);
        }

        private static void Apply(Player player, WorldObject source, WorldObject target)
        {
            var choice = Choose(target, GreenJadeManager.DefaultNext);

            if (choice == null)
            {
                player.SendUseDoneEvent(WeenieError.YouDoNotPassCraftingRequirements);
                return;
            }

            // PRICE FIRST, THEN MUTATE: a Drift Lock that could not be taken must not leave a free lock behind
            if (!player.TryConsumeFromInventoryWithNetworking(source, 1))
            {
                player.SendUseDoneEvent(WeenieError.CraftGeneralErrorNoUiMsg);
                return;
            }

            ApplyTo(target, choice.Value);

            target.ChangesDetected = true;
            target.SaveBiotaToDatabase();

            PrismaticDriftStone.UpdateObj(player, target);

            player.Session.Network.EnqueueSend(new GameMessageSystemChat(GetSuccessText(target, choice.Value), ChatMessageType.Craft));

            player.SendUseDoneEvent();
        }
    }
}
