using System;

using ACE.Server.Managers;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// Fighting Mules: the mule XP multiplier (mule_xp_multiplier, owner ruling 2026-12-18: mules gain XP at 5x the normal rate).
    /// Applied ONCE to every mule XP award, at the single point the award is computed (<c>Creature.PayMuleSlices</c>), so monster kills
    /// and duel payouts are scaled alike and nothing downstream (EarnMuleXp, MuleLevelStore.AddXp) scales again. A player's own XP never
    /// passes through here.
    /// </summary>
    internal static class MuleXpRate
    {
        internal const string Key = "mule_xp_multiplier";

        /// <summary>The shipped default, also the value used for an unreadable (NaN) setting.</summary>
        internal const double DefaultMultiplier = 5.0;

        /// <summary>The largest multiplier honoured, so a mistyped value cannot overflow an award.</summary>
        internal const double MaxMultiplier = 100.0;

        /// <summary>The configured multiplier clamped to [0, <see cref="MaxMultiplier"/>]. 0 means mules earn no XP.</summary>
        internal static double Multiplier()
        {
            var value = PropertyManager.GetDouble(Key, DefaultMultiplier).Item;

            if (double.IsNaN(value))
                return DefaultMultiplier;

            return Math.Min(MaxMultiplier, Math.Max(0.0, value));
        }

        /// <summary>The award for a raw damage-share XP amount: scaled, then rounded once.</summary>
        internal static long Scale(double rawXp) => (long)Math.Round(rawXp * Multiplier());
    }
}
