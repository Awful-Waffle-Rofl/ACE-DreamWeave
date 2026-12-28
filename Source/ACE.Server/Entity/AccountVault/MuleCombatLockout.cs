using System;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// The no-resummon-while-fighting rule (owner ruling 2026-12-18): a player cannot summon a combat mule, by /mule, a Beast Effigy or a
    /// replacement, until <c>mule_resummon_combat_lockout_seconds</c> after their mule last dealt or took damage. The stamp is on the OWNER, not
    /// the mule, so dismissing the mule mid-fight and summoning again is refused too. Pure over its arguments so the whole rule is testable
    /// without a Player or a clock.
    /// </summary>
    internal static class MuleCombatLockout
    {
        /// <summary>
        /// Seconds still locked, or 0 when free. <paramref name="lastCombatUnix"/> is the unix time (seconds) of the mule's last combat, 0 for
        /// never; <paramref name="lockoutSeconds"/> is the setting, where 0 or less turns the lockout off.
        /// </summary>
        internal static double SecondsLeft(double lastCombatUnix, double nowUnix, long lockoutSeconds)
        {
            if (lockoutSeconds <= 0 || lastCombatUnix <= 0.0)
                return 0.0;

            var left = lastCombatUnix + lockoutSeconds - nowUnix;

            return left > 0.0 ? left : 0.0;
        }
    }
}
