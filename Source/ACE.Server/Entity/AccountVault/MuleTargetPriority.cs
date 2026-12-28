using System;

using ACE.Server.WorldObjects;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// What a fighting mule fights first (owner ruling): another player's mule outranks any monster. Pure, so the rule is testable
    /// without a landblock; FightingMule gathers the inputs.
    /// </summary>
    internal static class MuleTargetPriority
    {
        /// <summary>
        /// The creature the mule should fight next. A hostile mule in duel range (<paramref name="nearestHostileMule"/>, already proven
        /// hostile and in range by FightingMuleRegistry.NearestHostile) always wins, over a monster the mule is already fighting and over
        /// whatever <paramref name="baseNext"/> (the ordinary combat-pet pick) would choose; <paramref name="baseNext"/> is not even asked.
        /// With no hostile mule it is exactly <paramref name="baseNext"/>. <paramref name="current"/> only breaks a tie in favour of the
        /// mule already being fought (it is returned as-is rather than swapped for an equal).
        /// </summary>
        internal static Creature Decide(Creature current, FightingMule nearestHostileMule, Func<Creature> baseNext)
        {
            if (nearestHostileMule != null)
                return ReferenceEquals(current, nearestHostileMule) ? current : nearestHostileMule;

            return baseNext?.Invoke();
        }

        /// <summary>
        /// Whether a hostile mule may take the mule's target THIS tick. Never while it is already fighting a mule (no swapping between
        /// duel targets), and never while a swing or cast is playing: the mule finishes what it started against its monster, the same
        /// "after the animation" rule the owner-assist switch follows (PetAssistTargeting.Decide), so a swing is never cut off.
        /// </summary>
        internal static bool MayPreempt(bool hostileMuleAvailable, bool currentIsMule, bool attackAnimating) =>
            hostileMuleAvailable && !currentIsMule && !attackAnimating;
    }
}
