using System;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>The player-facing sentences of the fighting mule, in one place so the commands, the lifecycle and the tests cannot drift apart.</summary>
    internal static class MuleCombatText
    {
        internal const string CannotFightHere = "Your mule cannot fight here.";

        /// <summary>A bare /mule opened the vault only because houses are near (MuleSummonRouting.OpenedOnlyBecauseOfHousing).</summary>
        internal const string VaultOpenedNearHousing = "You are near housing, so your mule opened its vault here. Away from houses it will fight beside you.";

        internal const string ReturnsToVault = "Your mule returns to your vault.";

        internal const string NoMuleSummoned = "You have no mule summoned.";

        internal const string DeadSummoner = "You cannot summon your mule while dead.";

        internal const string CouldNotSummon = "Couldn't summon your mule.";

        /// <summary>The refusal for a vault that is not the summoner's own (design rule 5), naming the vault's owner.</summary>
        internal static string OnlyOwnMule(string ownerName) =>
            $"Only your own mule can fight. Summon {ownerName}'s mule in a peaceful area.";

        /// <summary>The refusal while the resummon block runs, in whole seconds (rounded up, never below 1).</summary>
        internal static string StillRecovering(double secondsLeft) =>
            $"Your mule is still recovering. Try again in {Math.Max(1, (int)Math.Ceiling(secondsLeft))} seconds.";

        /// <summary>The refusal while the mule fought recently (<see cref="MuleCombatLockout"/>), in whole seconds (rounded up, never below 1).</summary>
        internal static string InCombat(double secondsLeft)
        {
            var seconds = Math.Max(1, (int)Math.Ceiling(secondsLeft));

            return $"Your mule is in combat. You can summon it again {seconds} {(seconds == 1 ? "second" : "seconds")} after the fight ends.";
        }

        /// <summary>What the winner's owner is told when a duel payout is withheld by the pair cooldown, in whole minutes (rounded up, never below 1).</summary>
        internal static string DuelRewardWithheld(double minutesLeft) =>
            $"Your mule beat this opponent recently; no duel reward for {Math.Max(1, (int)Math.Ceiling(minutesLeft))} more minutes.";

        /// <summary>What the owner is told when the mule gains a level.</summary>
        internal static string LevelUp(int level) => $"Your mule has reached level {level}.";

        /// <summary>The mule's name, "&lt;owner&gt;'s Mule", or null when the owner's name is unknown (the weenie's own name stands).</summary>
        internal static string MuleName(string ownerName) =>
            string.IsNullOrWhiteSpace(ownerName) ? null : $"{ownerName.Trim()}'s Mule";

        /// <summary>
        /// What the owner is told when the mule ends for <paramref name="reason"/>: a peaceful area takes it back to the vault, a refused
        /// area says it cannot fight. Every other end is silent here (a dismissal and a vendor summon say their own line).
        /// </summary>
        internal static string EndMessage(string reason)
        {
            switch (reason)
            {
                case "peaceful":
                    return ReturnsToVault;

                case "refusedarea":
                    return CannotFightHere;

                default:
                    return null;
            }
        }
    }
}
